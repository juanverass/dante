using System.Net;
using System.Runtime.CompilerServices;
using System.Security.Claims;
using System.Text.Json;
using Dante.Application.Execucoes;
using Dante.Domain.Execucoes;
using Dante.Infrastructure.AcessoWeb;
using Dante.Infrastructure.Identidades;
using Dante.WebApi.AcessoWeb;
using Dante.WebApi.EventosWeb;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging.Abstractions;

namespace Dante.Tests;

// #418 (AD-138): eventos em tempo real da web por SSE. Leitor único do banco por processo (o leitor da Application da
// AD-135, sobre um ledger em memória), retomada por Last-Event-ID sem perder nem repetir, só eventos do dono (inclusive com
// filtro forjado), filtro por projeto e demanda, histórico limitado com "recarregar" para cursor antigo, limite de conexões
// por sessão, sessão revogada fecha o fluxo e recusa sem banco ou sem dono web. Nenhum teste abre rede.
public sealed class EventosWebTests : IDisposable
{
    private const string Https = "https://localhost/";
    private const string Caminho = "/api/web/v1/eventos";
    private static readonly DateTimeOffset Agora = new(2026, 12, 19, 12, 0, 0, TimeSpan.Zero);
    private static readonly TimeSpan Prazo = TimeSpan.FromSeconds(10);

    private readonly string raiz = Directory.CreateTempSubdirectory("dante-eventos-web-").FullName;
    private readonly List<IDisposable> descartaveis = [];
    private readonly LedgerEmMemoria ledger = new();

    private string Diretorio => Path.Combine(raiz, "estado");

    private static readonly OpcoesDosEventosWeb Rapidas = new()
    {
        Intervalo = TimeSpan.FromMilliseconds(20),
        Batimento = TimeSpan.FromMilliseconds(300),
        ConferenciaDaSessao = TimeSpan.FromMilliseconds(100),
        PrazoDeEscrita = TimeSpan.FromSeconds(5)
    };

    public void Dispose()
    {
        foreach (var descartavel in Enumerable.Reverse(descartaveis)) descartavel.Dispose();
        Directory.Delete(raiz, recursive: true);
    }

    // ---- retomada ----

    [Fact]
    public async Task DerrubarERefazerAConexaoNaoPerdeNemRepeteEvento()
    {
        var host = Host();
        var sessao = Sessao();
        var minha = ledger.Execucao(1, "web", 1, "@dante");

        using (var primeira = await AbrirAsync(host, sessao))
        {
            var vivo = await primeira.EsperarAsync("vivo");
            Assert.Equal("0", vivo.Id);
            for (var i = 1; i <= 3; i++) ledger.Evento(i, minha);
            Assert.Equal(["1", "2", "3"], await primeira.EventosAsync(3));
        }

        // Fora do ar enquanto chegam mais (inclusive um de outro dono, que só avança o cursor).
        ledger.Evento(4, minha);
        ledger.Evento(5, ledger.Execucao(2, "telegram", 99, "@dante"));
        ledger.Evento(6, minha);

        using var segunda = await AbrirAsync(host, sessao, ultimo: "3");
        Assert.Equal(["4", "6"], await segunda.EventosAsync(2));
        ledger.Evento(7, minha);
        Assert.Equal(["7"], await segunda.EventosAsync(1));

        // O sinal de vida carrega o cursor como id: reconectar com ele não relê nada.
        var vivoDepois = await segunda.EsperarAsync("vivo");
        Assert.Equal("7", vivoDepois.Id);
        segunda.Dispose();
        using var terceira = await AbrirAsync(host, sessao, ultimo: vivoDepois.Id);
        var primeiro = await terceira.ProximoAsync();
        Assert.Equal(("vivo", "7"), (primeiro.Evento, primeiro.Id));
    }

    [Fact]
    public async Task CursorAntigoDemaisOuDeOutroLedgerRecebeRecarregar()
    {
        var host = Host(opcoes: Rapidas with { CapacidadeDoHistorico = 2 });
        var sessao = Sessao();
        var minha = ledger.Execucao(1, "web", 1, "@dante");
        using (var conexao = await AbrirAsync(host, sessao))
        {
            await conexao.EsperarAsync("vivo");
            // Um por vez: a conexão acompanha, mesmo com o histórico de 2.
            for (var i = 1; i <= 5; i++)
            {
                ledger.Evento(i, minha);
                Assert.Equal([i.ToString(System.Globalization.CultureInfo.InvariantCulture)], await conexao.EventosAsync(1));
            }
        }

        // O histórico guarda só 4 e 5: quem parou no 1 não pode retomar sem lacuna.
        using var antiga = await AbrirAsync(host, sessao, ultimo: "1");
        Assert.Equal("recarregar", (await antiga.ProximoAsync()).Evento);
        Assert.True(await antiga.FechouAsync());

        // Exatamente no limite do histórico ainda retoma.
        using var limite = await AbrirAsync(host, sessao, ultimo: "3");
        Assert.Equal(["4", "5"], await limite.EventosAsync(2));
        limite.Dispose();

        // Adiante do que este processo já leu: não é deste ledger.
        using var futura = await AbrirAsync(host, sessao, ultimo: "999");
        Assert.Equal("recarregar", (await futura.ProximoAsync()).Evento);
    }

    // ---- dono e filtro ----

    [Fact]
    public async Task EventoDeOutroDonoNuncaEEnviadoInclusiveComFiltroForjado()
    {
        // O dono da web tem a identidade do Telegram ligada; a execução de outro dono está no mesmo projeto e demanda.
        var host = Host(dono: DonoDaWeb.DaConfiguracao(Configuracao(new()
        {
            ["Identidades:Donos:principal:0"] = "web:1", ["Identidades:Donos:principal:1"] = "telegram:10",
            ["Identidades:Donos:outro:0"] = "telegram:20"
        })));
        var sessao = Sessao();
        var minha = ledger.Execucao(1, "telegram", 10, "@dante", issue: 418);
        var alheia = ledger.Execucao(2, "telegram", 20, "@dante", issue: 418);
        var outroProjeto = ledger.Execucao(3, "web", 1, "@outro", issue: 7);

        using var filtrada = await AbrirAsync(host, sessao, "?projeto=%40DANTE&demanda=418");
        using var todas = await AbrirAsync(host, sessao);
        await filtrada.EsperarAsync("vivo");
        await todas.EsperarAsync("vivo");
        ledger.Evento(1, alheia);
        ledger.Evento(2, minha);
        ledger.Evento(3, outroProjeto);
        ledger.Evento(4, alheia);
        ledger.Evento(5, minha);

        var quadros = await filtrada.QuadrosDeEventoAsync(2);
        Assert.Equal(["2", "5"], quadros.Select(q => q.Id));
        var json = JsonDocument.Parse(quadros[0].Dados).RootElement;
        Assert.Equal(("J000001", "@dante", 418), (json.GetProperty("execucao").GetString(), json.GetProperty("projeto").GetString(),
            json.GetProperty("demanda").GetInt32()));
        Assert.Equal("ExecucaoTransitou", json.GetProperty("tipo").GetString());
        Assert.Equal(["2", "3", "5"], await todas.EventosAsync(3));
        Assert.DoesNotContain(new[] { filtrada, todas }.SelectMany(c => c.Recebidos),
            q => q.Dados.Contains("J000002", StringComparison.Ordinal));

        // Parâmetro que tentasse escolher o dono, ou filtro fora da forma, é recusado em vez de ignorado.
        foreach (var consulta in new[]
                 {
                     "?dono=telegram:20", "?canal=telegram&usuario=20", "?projeto=../x", "?projeto=a&projeto=b", "?demanda=0",
                     "?demanda=-1", "?demanda=abc", "?demanda=418&demanda=419"
                 })
            Assert.Equal(HttpStatusCode.BadRequest, (await Requisitar(host, sessao, consulta)).StatusCode);
        foreach (var ultimo in new[] { "abc", "-1", "1.5", "+3" })
            Assert.Equal(HttpStatusCode.BadRequest, (await Requisitar(host, sessao, "", ultimo)).StatusCode);
    }

    // O projeto vem no formato real do alias (@ e o nome, como o cadastro de repositórios grava); projeto e demanda estreitam
    // cada um sozinho, e juntos.
    [Fact]
    public async Task FiltroPorProjetoEDemandaUsaOAliasRealECadaUmEstreitaSozinho()
    {
        var host = Host();
        var sessao = Sessao();
        var dante418 = ledger.Execucao(1, "web", 1, "@dante", issue: 418);
        var dante7 = ledger.Execucao(2, "web", 1, "@dante", issue: 7);
        var outro418 = ledger.Execucao(3, "web", 1, "@outro", issue: 418);
        var danteSemDemanda = ledger.Execucao(4, "web", 1, "@dante");
        var semProjeto = ledger.Execucao(5, "web", 1, null);

        var esperados = new (string Consulta, string?[] Ids)[]
        {
            ("?projeto=%40dante", ["1", "2", "4"]),
            ("?projeto=%40DANTE", ["1", "2", "4"]),
            ("?projeto=dante", ["1", "2", "4"]),
            ("?projeto=%40outro", ["3"]),
            ("?demanda=418", ["1", "3"]),
            ("?demanda=7", ["2"]),
            ("?projeto=%40dante&demanda=418", ["1"]),
            ("?demanda=418&projeto=%40outro", ["3"]),
            ("", ["1", "2", "3", "4", "5"])
        };
        var conexoes = new List<ConexaoSse>();
        foreach (var (consulta, _) in esperados)
        {
            var conexao = await AbrirAsync(host, sessao, consulta);
            await conexao.EsperarAsync("vivo");
            conexoes.Add(conexao);
            // O limite de 3 por sessão: cada consulta numa sessão própria depois da terceira.
            if (conexoes.Count % 3 == 0) sessao = Sessao();
        }
        ledger.Evento(1, dante418);
        ledger.Evento(2, dante7);
        ledger.Evento(3, outro418);
        ledger.Evento(4, danteSemDemanda);
        ledger.Evento(5, semProjeto);

        for (var i = 0; i < esperados.Length; i++)
        {
            Assert.Equal(esperados[i].Ids, await conexoes[i].EventosAsync(esperados[i].Ids.Length));
            // Nada além: o sinal de vida seguinte já está no fim do ledger.
            var seguinte = await conexoes[i].ProximoAsync();
            Assert.Equal(("vivo", "5"), (seguinte.Evento, seguinte.Id));
        }

        foreach (var consulta in new[]
                 {
                     "?projeto=%40", "?projeto=%401dante", "?projeto=%40da-nte", "?projeto=%40da.nte", "?projeto=%40%40dante",
                     "?projeto=", "?projeto=" + new string('a', 101)
                 })
            Assert.Equal(HttpStatusCode.BadRequest, (await Requisitar(host, sessao, consulta)).StatusCode);
    }

    // A forma vale para o valor inteiro, até o último caractere: quebra de linha ou NUL no fim, no começo ou no meio, que o $
    // do .NET ou a conversão de números tolerariam, recusa a conexão (400) em vez de abrir o fluxo com outro filtro.
    [Fact]
    public async Task FiltroEUltimoComCaractereDeControleOuSobraNoFimSaoRecusados()
    {
        var host = Host();
        var sessao = Sessao();
        foreach (var consulta in new[]
                 {
                     "?projeto=%40dante%0A", "?projeto=dante%0A", "?projeto=%40dante%0D%0A", "?projeto=%40dante%0D",
                     "?projeto=%40dante%00", "?projeto=%0A%40dante", "?projeto=%40dan%0Ate", "?projeto=%40dante%20",
                     "?demanda=418%00", "?demanda=418%0A", "?demanda=%00418", "?demanda=41%008", "?demanda=418%20",
                     "?demanda=%20418", "?demanda=2147483648", "?demanda=99999999999999999999", "?demanda=%D9%A4%D9%A1%D9%A8",
                     "?projeto=%40dante&demanda=418%00", "?projeto=%40dante%0A&demanda=418"
                 })
            Assert.Equal(HttpStatusCode.BadRequest, (await Requisitar(host, sessao, consulta)).StatusCode);
        foreach (var ultimo in new[] { "1\0", "\01", "1\01", "99999999999999999999", "\u0664" })
            Assert.Equal(HttpStatusCode.BadRequest, (await Requisitar(host, sessao, "", ultimo)).StatusCode);

        // Os mesmos valores, sem a sobra, continuam aceitos.
        foreach (var consulta in new[] { "?projeto=%40dante", "?demanda=418", "?demanda=2147483647" })
        {
            using var conexao = await AbrirAsync(host, sessao, consulta);
            await conexao.EsperarAsync("vivo");
        }
    }

    // ---- leitor único e memória ----

    [Fact]
    public async Task UmUnicoLeitorDoBancoAtendeTodasAsConexoes()
    {
        var contador = new LeitorContado();
        var host = Host(leitor: contador);
        var (a, b) = (Sessao(), Sessao());
        var minha = ledger.Execucao(1, "web", 1, "@dante");

        var conexoes = new[] { await AbrirAsync(host, a), await AbrirAsync(host, a), await AbrirAsync(host, b) };
        foreach (var conexao in conexoes) await conexao.EsperarAsync("vivo");
        for (var i = 1; i <= 4; i++) ledger.Evento(i, minha);
        foreach (var conexao in conexoes) Assert.Equal(["1", "2", "3", "4"], await conexao.EventosAsync(4));
        foreach (var conexao in conexoes) conexao.Dispose();

        Assert.Equal(1, contador.Inicios);
        Assert.Equal(1, contador.MaximoSimultaneo);
    }

    // Nenhuma conexão tem fila própria: quem não consome fica para trás no histórico compartilhado, que nunca passa da
    // capacidade, e ao voltar recebe "recarregar" em vez de uma lacuna.
    [Fact]
    public async Task ClienteLentoNaoAcumulaMemoriaEReceberRecarregarAoFicarParaTras()
    {
        var opcoes = Rapidas with { CapacidadeDoHistorico = 8 };
        await using var distribuidor = Distribuidor(opcoes);
        Assert.True(distribuidor.Reservar("s1"));
        var partida = await distribuidor.IniciarAsync(CancellationToken.None).WaitAsync(Prazo);
        var lento = distribuidor.Ler(partida, 0, 1);
        var minha = ledger.Execucao(1, "web", 1, "@dante");
        for (var i = 1; i <= 500; i++) ledger.Evento(i, minha);
        await Esperar(() => distribuidor.Cursor == 500);

        Assert.Equal(8, distribuidor.EventosGuardados);
        Assert.True(lento.Avanco.IsCompleted);
        Assert.Equal(SituacaoDaLeituraWeb.Recarregar, distribuidor.Ler(partida, lento.Cursor, 64).Situacao);
        var emDia = distribuidor.Ler(partida, 492, 64);
        Assert.Equal(SituacaoDaLeituraWeb.Ok, emDia.Situacao);
        Assert.Equal(Enumerable.Range(493, 8).Select(i => (long)i), emDia.Eventos.Select(e => e.Sequencia));
    }

    // Sem conexões o leitor para, mesmo no meio de uma sequência de lotes cheios, e a próxima conexão retoma do cursor
    // guardado, sem lacuna.
    [Fact]
    public async Task LeitorParaSemConexoesMesmoComLotesCheiosERetomaDoCursor()
    {
        var leitor = new LeitorContado { Atraso = TimeSpan.FromMilliseconds(10) };
        await using var distribuidor = Distribuidor(Rapidas, leitor);
        Assert.True(distribuidor.Reservar("s1"));
        await distribuidor.IniciarAsync(CancellationToken.None).WaitAsync(Prazo);
        var minha = ledger.Execucao(1, "web", 1, "@dante");
        const int Total = 5000;
        for (var i = 1; i <= Total; i++) ledger.Evento(i, minha);
        await Esperar(() => distribuidor.Cursor > 0);

        distribuidor.Liberar("s1");
        await Esperar(() => !distribuidor.Lendo);
        var parado = distribuidor.Cursor;
        var leituras = Volatile.Read(ref leitor.Leituras);
        Assert.True(parado < Total, $"O leitor não parou entre lotes cheios (cursor {parado}).");
        await Task.Delay(200);
        Assert.Equal(leituras, Volatile.Read(ref leitor.Leituras));
        Assert.Equal(parado, distribuidor.Cursor);

        Assert.True(distribuidor.Reservar("s2"));
        var partida = await distribuidor.IniciarAsync(CancellationToken.None).WaitAsync(Prazo);
        await Esperar(() => distribuidor.Cursor == Total);
        Assert.Equal(1, leitor.Inicios);
        var guardados = distribuidor.Ler(partida, Total - Rapidas.CapacidadeDoHistorico, Rapidas.CapacidadeDoHistorico);
        Assert.Equal(SituacaoDaLeituraWeb.Ok, guardados.Situacao);
        Assert.Equal(Enumerable.Range(Total - Rapidas.CapacidadeDoHistorico + 1, Rapidas.CapacidadeDoHistorico).Select(i => (long)i),
            guardados.Eventos.Select(e => e.Sequencia));
    }

    // A falha do banco fica presa à partida do leitor: uma conexão nova que dá outra partida (antes de a antiga acordar)
    // não apaga a falha para as conexões da partida anterior.
    [Fact]
    public async Task FalhaDoLeitorNaoEApagadaPorUmaPartidaNova()
    {
        var leitor = new LeitorContado();
        await using var distribuidor = Distribuidor(Rapidas, leitor);
        Assert.True(distribuidor.Reservar("antiga"));
        var antiga = await distribuidor.IniciarAsync(CancellationToken.None).WaitAsync(Prazo);
        var cursor = distribuidor.Cursor;
        Assert.Equal(SituacaoDaLeituraWeb.Ok, distribuidor.Ler(antiga, cursor, 64).Situacao);

        leitor.Falhar = true;
        await Esperar(() => !distribuidor.Lendo);
        leitor.Falhar = false;
        Assert.True(distribuidor.Reservar("nova"));
        var nova = await distribuidor.IniciarAsync(CancellationToken.None).WaitAsync(Prazo);

        Assert.NotSame(antiga, nova);
        Assert.Equal(SituacaoDaLeituraWeb.Indisponivel, distribuidor.Ler(antiga, cursor, 64).Situacao);
        Assert.Equal(SituacaoDaLeituraWeb.Ok, distribuidor.Ler(nova, cursor, 64).Situacao);
    }

    // O socket que não consome os quadros não segura a conexão: a escrita tem prazo, e a conexão cai.
    [Fact]
    public async Task EscritaQueNaoAndaDerrubaAConexaoNoPrazo()
    {
        var opcoes = Rapidas with { PrazoDeEscrita = TimeSpan.FromMilliseconds(200) };
        await using var distribuidor = Distribuidor(opcoes);
        var cofre = Cofre();
        var sessao = cofre.Trocar(cofre.EmitirCodigo())!.Sessao.Id;
        var abortada = new TaskCompletionSource();
        var contexto = new DefaultHttpContext();
        contexto.Response.Body = new FluxoParado();
        contexto.Features.Set<Microsoft.AspNetCore.Http.Features.IHttpRequestLifetimeFeature>(new Abortavel(abortada));

        await TransmissaoDeEventosWeb.TransmitirAsync(contexto, sessao, distribuidor, cofre, opcoes, NullLogger.Instance,
            CancellationToken.None).WaitAsync(Prazo);
        Assert.True(abortada.Task.IsCompleted);
        // A vaga da sessão foi devolvida.
        for (var i = 0; i < opcoes.ConexoesPorSessao; i++) Assert.True(distribuidor.Reservar(sessao));
    }

    // ---- sessão ----

    [Fact]
    public async Task RevogarASessaoFechaOFluxoEmSegundos()
    {
        var host = Host();
        var cofre = Cofre();
        var emitida = cofre.Trocar(cofre.EmitirCodigo())!;
        using var conexao = await AbrirAsync(host, emitida.Token);
        await conexao.EsperarAsync("vivo");

        var inicio = DateTime.UtcNow;
        Assert.True(cofre.Revogar(emitida.Sessao.Id));
        Assert.Equal("sessao-encerrada", (await conexao.EsperarQualquerAsync("sessao-encerrada")).Evento);
        Assert.True(await conexao.FechouAsync());
        Assert.True(DateTime.UtcNow - inicio < TimeSpan.FromSeconds(5));
        Assert.Equal(HttpStatusCode.Unauthorized, (await Requisitar(host, emitida.Token, "")).StatusCode);
    }

    // A conferência da sessão não espera o laço: com escritas lentas e lotes cheios seguidos, revogar ainda fecha em
    // segundos, sem nenhum quadro de evento começar a sair depois disso.
    [Fact]
    public async Task RevogarSobCargaComEscritasLentasFechaEmSegundos()
    {
        var opcoes = Rapidas with { TamanhoDoLote = 4, PrazoDeEscrita = TimeSpan.FromSeconds(5) };
        await using var distribuidor = Distribuidor(opcoes);
        Assert.True(distribuidor.Reservar("carga"));
        await distribuidor.IniciarAsync(CancellationToken.None).WaitAsync(Prazo);
        var minha = ledger.Execucao(1, "web", 1, "@dante");
        for (var i = 1; i <= 1000; i++) ledger.Evento(i, minha);
        await Esperar(() => distribuidor.Cursor == 1000);

        var cofre = Cofre();
        var sessao = cofre.Trocar(cofre.EmitirCodigo())!.Sessao.Id;
        var fluxo = new FluxoLento(TimeSpan.FromMilliseconds(300));
        var abortada = new TaskCompletionSource();
        var contexto = new DefaultHttpContext();
        contexto.Response.Body = fluxo;
        contexto.Request.Headers[TransmissaoDeEventosWeb.CabecalhoDoUltimo] = "0";
        contexto.Features.Set<Microsoft.AspNetCore.Http.Features.IHttpRequestLifetimeFeature>(new Abortavel(abortada));
        var transmissao = TransmissaoDeEventosWeb.TransmitirAsync(contexto, sessao, distribuidor, cofre, opcoes,
            NullLogger.Instance, CancellationToken.None);
        await Esperar(() => fluxo.Escritas >= 3);

        Assert.True(cofre.Revogar(sessao));
        var revogadaEm = Environment.TickCount64;
        await transmissao.WaitAsync(Prazo);
        Assert.True(Environment.TickCount64 - revogadaEm < 2000, "O fluxo não fechou em segundos.");
        // 250 escritas de 300 ms levariam 75 s: o fluxo foi cortado bem antes, abortado no meio de uma escrita ou com o
        // quadro final.
        Assert.True(fluxo.Escritas < 20, $"{fluxo.Escritas} escritas.");
        Assert.True(abortada.Task.IsCompleted || fluxo.Texto.Contains("event: sessao-encerrada", StringComparison.Ordinal));
        for (var i = 0; i < opcoes.ConexoesPorSessao; i++) Assert.True(distribuidor.Reservar(sessao));
    }

    // Revogar enquanto a conexão ainda espera a primeira leitura do banco também encerra: o fluxo nem abre (401).
    [Fact]
    public async Task RevogarDuranteAEsperaInicialEncerra()
    {
        var leitor = new LeitorContado { Liberacao = new TaskCompletionSource() };
        await using var distribuidor = Distribuidor(Rapidas, leitor);
        var cofre = Cofre();
        var sessao = cofre.Trocar(cofre.EmitirCodigo())!.Sessao.Id;
        var servicos = new ServiceCollection().AddLogging().BuildServiceProvider();
        descartaveis.Add(servicos);
        var contexto = new DefaultHttpContext { RequestServices = servicos };
        contexto.Response.Body = new MemoryStream();
        var transmissao = TransmissaoDeEventosWeb.TransmitirAsync(contexto, sessao, distribuidor, cofre, Rapidas,
            NullLogger.Instance, CancellationToken.None);
        await Esperar(() => leitor.Inicios == 1);
        await Task.Delay(Rapidas.ConferenciaDaSessao * 3);
        Assert.False(transmissao.IsCompleted);

        Assert.True(cofre.Revogar(sessao));
        var revogadaEm = Environment.TickCount64;
        await transmissao.WaitAsync(Prazo);
        Assert.True(Environment.TickCount64 - revogadaEm < 2000);
        Assert.Equal(StatusCodes.Status401Unauthorized, contexto.Response.StatusCode);
        leitor.Liberacao.SetResult();
    }

    [Fact]
    public async Task ConexoesAcimaDoLimiteDaSessaoSaoRecusadas()
    {
        var host = Host(opcoes: Rapidas with { ConexoesPorSessao = 2 });
        var (sessao, outra) = (Sessao(), Sessao());
        var primeira = await AbrirAsync(host, sessao);
        using var segunda = await AbrirAsync(host, sessao);
        Assert.Equal(HttpStatusCode.TooManyRequests, (await Requisitar(host, sessao, "")).StatusCode);
        // O limite é por sessão.
        using var deOutra = await AbrirAsync(host, outra);

        primeira.Dispose();
        await Esperar(async () => (await Requisitar(host, sessao, "")).StatusCode == HttpStatusCode.OK);
    }

    [Fact]
    public async Task SemSessaoE401EDesligadoNaoExpoe()
    {
        var host = Host();
        Assert.Equal(HttpStatusCode.Unauthorized, (await Requisitar(host, null, "")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await Requisitar(host, "dweb_" + new string('A', 43), "")).StatusCode);

        using var desligado = new WebApplicationFactory<Dante.WebApi.Program>();
        using var cliente = desligado.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri(Https) });
        Assert.Equal(HttpStatusCode.NotFound, (await cliente.GetAsync(Caminho)).StatusCode);
        Assert.Null(desligado.Services.GetService<DistribuidorDeEventosWeb>());
    }

    // ---- recusas ----

    [Fact]
    public async Task SemBancoRecusaSemAlternativaEConexaoAbertaFecha()
    {
        var leitor = new LeitorContado();
        var host = Host(leitor: leitor);
        var sessao = Sessao();
        using var aberta = await AbrirAsync(host, sessao);
        await aberta.EsperarAsync("vivo");

        leitor.Falhar = true;
        Assert.Equal("indisponivel", (await aberta.EsperarQualquerAsync("indisponivel")).Evento);
        Assert.True(await aberta.FechouAsync());
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await Requisitar(host, sessao, "")).StatusCode);

        // O banco volta: a conexão nova retoma do mesmo cursor, sem perder o que foi gravado no meio-tempo.
        var minha = ledger.Execucao(1, "web", 1, "@dante");
        ledger.Evento(1, minha);
        leitor.Falhar = false;
        using var depois = await AbrirAsync(host, sessao, ultimo: "0");
        Assert.Equal(["1"], await depois.EventosAsync(1));
    }

    [Fact]
    public async Task SemIdentidadeWebNoHostRecusaCom503()
    {
        var host = Host(new() { ["Identidades:Donos:principal"] = "telegram:10" }, semDonoWeb: true);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await Requisitar(host, Sessao(), "")).StatusCode);
    }

    [Theory]
    [InlineData("web:1", "web:2")]
    [InlineData("web:1", "web:1")]
    [InlineData("web:0", null)]
    public void IdentidadeWebAmbiguaOuInvalidaImpedeAPartida(string primeira, string? segunda)
    {
        // Valor único por dono: o UseSetting do host de teste preenche as chaves intermediárias de uma lista com "".
        var extra = new Dictionary<string, string?> { ["Identidades:Donos:principal"] = primeira };
        if (segunda is not null) extra["Identidades:Donos:segundo"] = segunda;
        var erro = Record.Exception(() => Host(extra, semDonoWeb: true).CreateClient());
        Assert.NotNull(erro);
        Assert.DoesNotContain(raiz, erro.ToString());
    }

    // ---- leitor da Application ----

    [Fact]
    public async Task EventoLevaProjetoEDemandaDaExecucaoRaiz()
    {
        var minha = ledger.Execucao(1, "web", 1, "@dante", issue: 418);
        var semRepositorio = ledger.Execucao(2, "web", 1, null);
        ledger.Evento(1, minha);
        ledger.Evento(2, semRepositorio);
        var dono = new ProprietarioDaExecucao("web", 1);

        var lote = await ledger.Leitor().LerAsync(dono, new CursorDeEventos(0));
        Assert.Equal([("@dante", (int?)418), (null, null)], lote.Eventos.Select(e => (e.Projeto, e.Demanda)));
        // Sem o repositório das Issues da esteira (composição antiga), a demanda fica vazia e nada falha.
        var semIssues = new EventosAoVivoAppService(ledger, ledger, ledger);
        Assert.All((await semIssues.LerAsync(dono, new CursorDeEventos(0))).Eventos, e => Assert.Null(e.Demanda));
    }

    // A delegada herda a demanda da raiz: a Issue está vinculada só à raiz, e o evento da filha sai com ela (e passa no
    // filtro por demanda).
    [Fact]
    public async Task ExecucaoDelegadaHerdaADemandaDaRaiz()
    {
        var raizDaArvore = ledger.Execucao(1, "web", 1, "@dante", issue: 418);
        var filha = ledger.Delegada(raizDaArvore, 2);
        var irma = ledger.Delegada(raizDaArvore, 3);
        var avulsa = ledger.Execucao(4, "web", 1, "@dante");
        Assert.NotEqual(filha.Id, filha.IdExecucaoRaiz);
        ledger.Evento(1, filha);
        ledger.Evento(2, irma);
        ledger.Evento(3, avulsa);

        var lote = await ledger.Leitor().LerAsync(new ProprietarioDaExecucao("web", 1), new CursorDeEventos(0));
        Assert.Equal([("E2", "@dante", (int?)418), ("E3", "@dante", 418), ("J000004", "@dante", null)],
            lote.Eventos.Select(e => (e.Execucao, e.Projeto, e.Demanda)));

        var host = Host();
        using var conexao = await AbrirAsync(host, Sessao(), "?demanda=418", ultimo: null);
        await conexao.EsperarAsync("vivo");
        var minha = ledger.Delegada(raizDaArvore, 5);
        ledger.Evento(4, avulsa);
        ledger.Evento(5, minha);
        Assert.Equal(["5"], await conexao.EventosAsync(1));
    }

    [Fact]
    public void WorkerEWebApiLeemOVinculoPelaMesmaRegra()
    {
        Assert.Equal(Dante.Worker.Execucoes.LedgerChannel.Telegram, LeituraDasIdentidades.CanalTelegram);
        Assert.Equal("cli-local", LeituraDasIdentidades.CanalCliLocal);
        Assert.Equal(Dante.Worker.Execucoes.ConfiguracaoDeIdentidades.CanalWeb, LeituraDasIdentidades.CanalWeb);
        var configuracao = Configuracao(new()
        {
            ["Identidades:Donos:principal:0"] = "telegram:10", ["Identidades:Donos:principal:1"] = "web:1"
        });
        var dono = DonoDaWeb.DaConfiguracao(configuracao).Proprietario!;
        Assert.Equal("principal", dono.IdentidadeCanonica);
        Assert.True(dono.EDono("telegram", 10));
        Assert.Equal(dono, Dante.Worker.Execucoes.ConfiguracaoDeIdentidades.Ler(configuracao).Resolver("web", 1));
    }

    // ---- apoio ----

    private static IConfiguration Configuracao(Dictionary<string, string?> valores) =>
        new ConfigurationBuilder().AddInMemoryCollection(valores).Build();

    private CofreDoAcessoWeb Cofre() => new(new ParametrosDoAcessoWeb(Diretorio, TimeSpan.FromMinutes(5), 5,
        TimeSpan.FromMinutes(720), TimeSpan.FromHours(168), 10), TimeProvider.System);

    private string Sessao()
    {
        var cofre = Cofre();
        return cofre.Trocar(cofre.EmitirCodigo())!.Token;
    }

    private DistribuidorDeEventosWeb Distribuidor(OpcoesDosEventosWeb opcoes, LeitorContado? leitor = null)
    {
        var services = new ServiceCollection();
        if (leitor is not null) leitor.Interno = ledger.Leitor;
        services.AddScoped<IEventosAoVivoAppService>(_ => leitor is null ? ledger.Leitor() : leitor);
        var provedor = services.BuildServiceProvider();
        descartaveis.Add(provedor);
        return new DistribuidorDeEventosWeb(provedor.GetRequiredService<IServiceScopeFactory>(),
            new DonoDaWeb(new ProprietarioDaExecucao("web", 1)), opcoes, NullLogger<DistribuidorDeEventosWeb>.Instance);
    }

    private WebApplicationFactory<Dante.WebApi.Program> Host(Dictionary<string, string?>? extra = null,
        OpcoesDosEventosWeb? opcoes = null, LeitorContado? leitor = null, bool semDonoWeb = false, DonoDaWeb? dono = null)
    {
        var valores = new Dictionary<string, string?>
        {
            ["AcessoWeb:Habilitado"] = "true",
            ["AcessoWeb:Diretorio"] = Diretorio,
            ["AcessoWeb:TentativasNaoAutenticadasPorMinuto"] = "60"
        };
        if (!semDonoWeb && extra is null && dono is null) valores["Identidades:Donos:principal"] = "web:1";
        foreach (var (chave, valor) in extra ?? []) valores[chave] = valor;
        if (leitor is not null) leitor.Interno = ledger.Leitor;
        var factory = new WebApplicationFactory<Dante.WebApi.Program>().WithWebHostBuilder(builder =>
        {
            foreach (var (chave, valor) in valores) builder.UseSetting(chave, valor);
            builder.ConfigureTestServices(services =>
            {
                services.AddDataProtection().UseEphemeralDataProtectionProvider();
                services.Replace(ServiceDescriptor.Singleton(opcoes ?? Rapidas));
                if (dono is not null) services.Replace(ServiceDescriptor.Singleton(dono));
                services.Replace(ServiceDescriptor.Scoped<IEventosAoVivoAppService>(_ =>
                    leitor is null ? ledger.Leitor() : leitor));
            });
        });
        descartaveis.Add(factory);
        return factory;
    }

    private async Task<HttpResponseMessage> Requisitar(WebApplicationFactory<Dante.WebApi.Program> host, string? sessao,
        string consulta, string? ultimo = null)
    {
        var cliente = host.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri(Https), HandleCookies = false });
        descartaveis.Add(cliente);
        using var requisicao = new HttpRequestMessage(HttpMethod.Get, Caminho + consulta);
        if (sessao is not null) requisicao.Headers.Add("Cookie", $"{ConfiguracaoDoAcessoWeb.CookieDaSessao}={sessao}");
        if (ultimo is not null) requisicao.Headers.TryAddWithoutValidation(TransmissaoDeEventosWeb.CabecalhoDoUltimo, ultimo);
        using var prazo = new CancellationTokenSource(Prazo);
        var resposta = await cliente.SendAsync(requisicao, HttpCompletionOption.ResponseHeadersRead, prazo.Token);
        descartaveis.Add(resposta);
        return resposta;
    }

    private async Task<ConexaoSse> AbrirAsync(WebApplicationFactory<Dante.WebApi.Program> host, string sessao,
        string consulta = "", string? ultimo = null)
    {
        var resposta = await Requisitar(host, sessao, consulta, ultimo);
        Assert.Equal(HttpStatusCode.OK, resposta.StatusCode);
        Assert.Equal("text/event-stream", resposta.Content.Headers.ContentType!.MediaType);
        Assert.True(resposta.Headers.CacheControl!.NoStore);
        var conexao = new ConexaoSse(resposta, await resposta.Content.ReadAsStreamAsync());
        descartaveis.Add(conexao);
        return conexao;
    }

    private static async Task Esperar(Func<bool> condicao) => await Esperar(() => Task.FromResult(condicao()));

    private static async Task Esperar(Func<Task<bool>> condicao)
    {
        var limite = DateTime.UtcNow + Prazo;
        while (!await condicao())
        {
            Assert.True(DateTime.UtcNow < limite, "Condição não atingida no prazo.");
            await Task.Delay(20);
        }
    }

    private sealed record QuadroSse(string? Id, string Evento, string Dados);

    // Leitor mínimo de text/event-stream: blocos separados por linha vazia; bloco só com retry é pulado.
    private sealed class ConexaoSse(HttpResponseMessage resposta, Stream fluxo) : IDisposable
    {
        private readonly StreamReader leitor = new(fluxo);
        public List<QuadroSse> Recebidos { get; } = [];

        public async Task<QuadroSse> ProximoAsync()
        {
            using var prazo = new CancellationTokenSource(Prazo);
            while (true)
            {
                string? id = null, evento = null, dados = null;
                while (true)
                {
                    var linha = await leitor.ReadLineAsync(prazo.Token) ?? throw new EndOfStreamException();
                    if (linha.Length == 0) break;
                    var (campo, valor) = linha.IndexOf(':') is var i and >= 0 ? (linha[..i], linha[(i + 1)..].TrimStart()) : (linha, "");
                    if (campo == "id") id = valor;
                    else if (campo == "event") evento = valor;
                    else if (campo == "data") dados = valor;
                }
                if (evento is null) continue;
                var quadro = new QuadroSse(id, evento, dados ?? "");
                Recebidos.Add(quadro);
                return quadro;
            }
        }

        public async Task<QuadroSse> EsperarAsync(string evento)
        {
            while (true)
            {
                var quadro = await ProximoAsync();
                if (quadro.Evento == evento) return quadro;
                Assert.Contains(quadro.Evento, new[] { "vivo", "evento" });
            }
        }

        // Até um quadro final (recarregar, indisponivel, sessao-encerrada), pulando sinais de vida.
        public async Task<QuadroSse> EsperarQualquerAsync(string final)
        {
            while (true)
            {
                var quadro = await ProximoAsync();
                if (quadro.Evento != "vivo") return quadro;
            }
        }

        public async Task<IReadOnlyList<QuadroSse>> QuadrosDeEventoAsync(int quantidade)
        {
            var lista = new List<QuadroSse>();
            // Prazo total: sinais de vida seguidos não seguram a espera por um evento que nunca vem.
            var limite = DateTime.UtcNow + Prazo;
            while (lista.Count < quantidade)
            {
                Assert.True(DateTime.UtcNow < limite, $"Recebidos {lista.Count} de {quantidade} eventos no prazo.");
                var quadro = await ProximoAsync();
                if (quadro.Evento == "evento") lista.Add(quadro);
                else Assert.Equal("vivo", quadro.Evento);
            }
            return lista;
        }

        public async Task<IReadOnlyList<string?>> EventosAsync(int quantidade) =>
            (await QuadrosDeEventoAsync(quantidade)).Select(q => q.Id).ToList();

        public async Task<bool> FechouAsync()
        {
            using var prazo = new CancellationTokenSource(Prazo);
            try
            {
                while (await leitor.ReadLineAsync(prazo.Token) is not null)
                {
                }
                return true;
            }
            catch (IOException)
            {
                return true;
            }
        }

        public void Dispose()
        {
            leitor.Dispose();
            resposta.Dispose();
        }
    }

    // Conta as partidas e as leituras simultâneas do leitor da Application, e pode simular o banco fora.
    private sealed class LeitorContado : IEventosAoVivoAppService
    {
        private int simultaneas;
        public Func<IEventosAoVivoAppService> Interno { get; set; } = () => throw new InvalidOperationException();
        public volatile bool Falhar;
        public int Inicios;
        public int MaximoSimultaneo;
        public int Leituras;
        // Atraso de cada leitura, e uma espera antes da primeira (o banco demorando a responder).
        public TimeSpan Atraso { get; init; }
        public TaskCompletionSource Liberacao { get; init; } = CompletaDesdeOInicio();

        private static TaskCompletionSource CompletaDesdeOInicio()
        {
            var completa = new TaskCompletionSource();
            completa.SetResult();
            return completa;
        }

        public async Task<CursorDeEventos> InicioAsync(CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref Inicios);
            await Liberacao.Task.WaitAsync(cancellationToken);
            return Falhar ? throw new InvalidOperationException("Host=segredo") : await Interno().InicioAsync(cancellationToken);
        }

        public async Task<LoteDeEventosAoVivoDto> LerAsync(ProprietarioDaExecucao proprietario, CursorDeEventos cursor,
            CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref Leituras);
            var agora = Interlocked.Increment(ref simultaneas);
            try
            {
                int maximo;
                while (agora > (maximo = Volatile.Read(ref MaximoSimultaneo)) &&
                       Interlocked.CompareExchange(ref MaximoSimultaneo, agora, maximo) != maximo)
                {
                }
                await Task.Yield();
                if (Atraso > TimeSpan.Zero) await Task.Delay(Atraso, cancellationToken);
                if (Falhar) throw new InvalidOperationException("Host=segredo");
                return await Interno().LerAsync(proprietario, cursor, cancellationToken);
            }
            finally
            {
                Interlocked.Decrement(ref simultaneas);
            }
        }
    }

    private sealed class FluxoParado : Stream
    {
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) =>
            await Task.Delay(Timeout.Infinite, cancellationToken);
    }

    // Aceita cada escrita só depois do atraso (um cliente lento), respeitando o cancelamento.
    private sealed class FluxoLento(TimeSpan atraso) : Stream
    {
        private readonly MemoryStream escrito = new();
        private int escritas;
        public int Escritas => Volatile.Read(ref escritas);
        public string Texto
        {
            get
            {
                lock (escrito) return System.Text.Encoding.UTF8.GetString(escrito.ToArray());
            }
        }
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref escritas);
            await Task.Delay(atraso, cancellationToken);
            lock (escrito) escrito.Write(buffer.Span);
        }
    }

    private sealed class Abortavel(TaskCompletionSource abortada) : Microsoft.AspNetCore.Http.Features.IHttpRequestLifetimeFeature
    {
        public CancellationToken RequestAborted { get; set; }
        public void Abort() => abortada.TrySetResult();
    }

    // Ledger em memória para o leitor real da Application: eventos, execuções, etapas e Issues da esteira.
    private sealed class LedgerEmMemoria : IEventoDeOrquestracaoRepository, IExecucaoRepository, IEtapaDaExecucaoRepository,
        IIssueDaEsteiraRepository
    {
        private readonly List<EventoDeOrquestracao> eventos = [];
        private readonly Dictionary<Guid, Execucao> execucoes = [];
        private readonly Dictionary<Guid, IssueDaEsteira> issues = [];

        public EventosAoVivoAppService Leitor() => new(this, this, this, null, this);

        public Execucao Execucao(long numero, string canal, long usuario, string? alias, int? issue = null)
        {
            var contexto = alias is null ? "{}" : JsonSerializer.Serialize(new { modo = "repositorio", alias });
            var execucao = new Execucao(numero, TipoDeExecucao.Avulsa, canal, usuario, contexto, null, Agora);
            lock (eventos)
            {
                execucoes[execucao.Id] = execucao;
                if (issue is { } numeroDaIssue)
                {
                    var vinculo = (IssueDaEsteira)RuntimeHelpers.GetUninitializedObject(typeof(IssueDaEsteira));
                    typeof(IssueDaEsteira).GetProperty(nameof(IssueDaEsteira.IdExecucao))!.SetValue(vinculo, execucao.Id);
                    typeof(IssueDaEsteira).GetProperty(nameof(IssueDaEsteira.Issue))!.SetValue(vinculo, numeroDaIssue);
                    issues[execucao.Id] = vinculo;
                }
            }
            return execucao;
        }

        // Pelo caminho real do domínio (Execucao.Delegada, interno): mesma autoridade e contexto, raiz da origem.
        public Execucao Delegada(Execucao origem, long numero)
        {
            var criar = typeof(Execucao).GetMethod("Delegada",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!;
            var filha = (Execucao)criar.Invoke(null, [origem, numero, Guid.NewGuid(), null, Agora])!;
            lock (eventos) execucoes[filha.Id] = filha;
            return filha;
        }

        public void Evento(long sequencia, Execucao execucao)
        {
            var evento = EventoDeOrquestracao.DaExecucao(execucao, TipoDeEventoDeOrquestracao.ExecucaoTransitou,
                """{"de":"Pendente","para":"EmExecucao"}""", Agora);
            typeof(EventoDeOrquestracao).GetProperty(nameof(EventoDeOrquestracao.Sequencia))!.SetValue(evento, sequencia);
            lock (eventos) eventos.Add(evento);
        }

        public Task<IReadOnlyList<EventoDeOrquestracao>> ListarDepoisDeAsync(long depoisDe, int limite,
            CancellationToken cancellationToken = default)
        {
            lock (eventos)
                return Task.FromResult<IReadOnlyList<EventoDeOrquestracao>>(
                    eventos.Where(e => e.Sequencia > depoisDe).OrderBy(e => e.Sequencia).Take(limite).ToArray());
        }

        public Task<long> UltimaSequenciaAsync(CancellationToken cancellationToken = default)
        {
            lock (eventos) return Task.FromResult(eventos.Count == 0 ? 0 : eventos.Max(e => e.Sequencia));
        }

        public Task<bool> ReservasEncerradasAsync(CancellationToken cancellationToken = default) => Task.FromResult(true);

        public Task<Execucao?> ObterPorIdAsync(Guid id, CancellationToken cancellationToken = default)
        {
            lock (eventos) return Task.FromResult(execucoes.GetValueOrDefault(id));
        }

        public Task<IReadOnlyList<EtapaDaExecucao>> ConsultarDasExecucoesAsync(IReadOnlyCollection<Guid> idsExecucao,
            CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<EtapaDaExecucao>>([]);

        public Task<IssueDaEsteira?> ObterDaExecucaoAsync(Guid idExecucao, CancellationToken cancellationToken = default)
        {
            lock (eventos) return Task.FromResult(issues.GetValueOrDefault(idExecucao));
        }

        // O resto das portas não é usado pelo leitor ao vivo.
        public Task<IReadOnlyList<EventoDeOrquestracao>> ListarDaExecucaoAsync(Guid idExecucao, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<EventoDeOrquestracao>> ListarDaSessaoAsync(Guid idSessaoDeAgente, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<EventoDeOrquestracao>> ConsultarDoTipoAsync(IReadOnlyCollection<Guid> idsExecucao, TipoDeEventoDeOrquestracao tipo, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        Task<EventoDeOrquestracao?> Dante.Application.Comum.IRepository<EventoDeOrquestracao>.ObterPorIdAsync(Guid id, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task AdicionarAsync(EventoDeOrquestracao entidade, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public void Atualizar(EventoDeOrquestracao entidade) => throw new NotSupportedException();
        public void Remover(EventoDeOrquestracao entidade) => throw new NotSupportedException();
        public Task<long> ReservarNumeroAsync(long acimaDe = 0, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<Execucao?> ObterPorNumeroAsync(long numero, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<Execucao?> ConsultarPorNumeroAsync(long numero, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<Execucao?> ObterParaAtualizarAsync(Guid id, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<Execucao?> TravarComAncestraisAsync(Guid id, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<Execucao>> ListarDoProprietarioAsync(IReadOnlyCollection<IdentidadeDeCanal> identidades, int limiteDeEncerradas, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<Execucao>> ListarDaDemandaAsync(Guid idDemanda, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task AdicionarAsync(Execucao entidade, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public void Atualizar(Execucao entidade) => throw new NotSupportedException();
        public void Remover(Execucao entidade) => throw new NotSupportedException();
        Task<IReadOnlyList<EtapaDaExecucao>> IEtapaDaExecucaoRepository.ListarDaExecucaoAsync(Guid idExecucao, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<IReadOnlyList<EtapaDaExecucao>> ListarDoPlanoAsync(Guid idPlano, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        Task<EtapaDaExecucao?> Dante.Application.Comum.IRepository<EtapaDaExecucao>.ObterPorIdAsync(Guid id, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task AdicionarAsync(EtapaDaExecucao entidade, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public void Atualizar(EtapaDaExecucao entidade) => throw new NotSupportedException();
        public void Remover(EtapaDaExecucao entidade) => throw new NotSupportedException();
        public Task<IReadOnlyList<IssueDaEsteira>> ListarDaAutorizacaoAsync(Guid idAutorizacao, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<IssueDaEsteira>> ListarDaCadeiaAsync(Guid idAutorizacao, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<IssueDaEsteira>> ListarDoProjetoAsync(string alias, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<IssueDaEsteira>> ListarEmAndamentoAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        Task<IssueDaEsteira?> Dante.Application.Comum.IRepository<IssueDaEsteira>.ObterPorIdAsync(Guid id, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task AdicionarAsync(IssueDaEsteira entidade, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public void Atualizar(IssueDaEsteira entidade) => throw new NotSupportedException();
        public void Remover(IssueDaEsteira entidade) => throw new NotSupportedException();
    }
}
