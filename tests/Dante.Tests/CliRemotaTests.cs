using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Authentication;
using System.Text;
using System.Text.Json;
using Dante.Application.Agentes;
using Dante.Application.IntegracaoDeCodigo;
using Dante.Cli;
using Dante.Cli.Transporte;
using Dante.Infrastructure.Agentes;
using Dante.Infrastructure.Contextos;
using Dante.Infrastructure.IntegracaoDeCodigo;
using Dante.WebApi.CliRemota;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;

namespace Dante.Tests;

// #362 (AD-87): transporte remoto da CLI. Do lado do host, o endpoint somente leitura da WebApi: desabilitado por
// padrão, autenticado pelo hash do token do cliente, autorizado por permissão e repositório, revogável, só por TLS ou
// loopback, gramática fechada, limite de taxa, erros sem detalhe, configuração conferida na partida e auditoria sem
// segredo. Do lado do cliente, a FonteRemotaDoPlanoDaEsteira contra a WebApi em memória: o mesmo JSON v1 e o mesmo
// texto da fonte local, códigos 4, 5 e 6 para cada falha, nenhum fallback para o modo local, resposta lida estritamente
// e sanitizada, URL insegura recusada e o cofre em arquivo. Nenhum teste abre rede externa ou processo; só os de TLS
// real da #365 (CliRemotaTests.Endurecimento) abrem uma porta efêmera em 127.0.0.1, fechada no fim do teste.
public sealed partial class CliRemotaTests : IDisposable
{
    private const string Remoto = "https://localhost/";
    private readonly string diretorio = Directory.CreateTempSubdirectory("dante-cli-remota-").FullName;
    private readonly string token = CredencialRemota.Gerar();
    private readonly PlanosFalsos planos = new();
    private readonly Auditoria auditoria = new();
    private readonly List<IDisposable> descartaveis = [];

    public void Dispose()
    {
        foreach (var descartavel in descartaveis) descartavel.Dispose();
        Directory.Delete(diretorio, recursive: true);
    }

    // ---- endpoint: desabilitado por padrão ----

    [Fact]
    public async Task EndpointDesabilitadoPorPadraoNaoExisteNemCompoeAutenticacao()
    {
        using var semNada = new WebApplicationFactory<Dante.WebApi.Program>();
        var desligado = Host(new() { ["CliRemota:Habilitada"] = "false" });

        foreach (var factory in new[] { semNada, desligado })
        {
            using var cliente = factory.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri(Remoto) });
            var resposta = await GetAsync(cliente, "repo=@dante&grupo=engenharia", token);
            Assert.Equal(HttpStatusCode.NotFound, resposta.StatusCode);
            Assert.Equal("application/problem+json", resposta.Content.Headers.ContentType!.MediaType);
            var esquemas = factory.Services.GetService<IAuthenticationSchemeProvider>();
            Assert.True(esquemas is null || await esquemas.GetSchemeAsync(ConfiguracaoDaCliRemota.Esquema) is null);
            Assert.Equal(HttpStatusCode.OK, (await cliente.GetAsync("/health")).StatusCode);
        }
        Assert.Empty(planos.Pedidos);
    }

    // ---- endpoint: autenticação e revogação ----

    [Fact]
    public async Task SemCredencialRecusaComDesafioBearerSemConsultar()
    {
        using var cliente = Cliente(Host());

        var resposta = await GetAsync(cliente, "repo=@dante&grupo=engenharia", autorizacao: null);

        Assert.Equal(HttpStatusCode.Unauthorized, resposta.StatusCode);
        Assert.Equal("Bearer", resposta.Headers.WwwAuthenticate.Single().Scheme);
        Assert.Equal("application/problem+json", resposta.Content.Headers.ContentType!.MediaType);
        Assert.Empty(planos.Pedidos);
        Assert.Contains(auditoria.Mensagens, m => m.Contains("credencial ausente recusada"));
    }

    public static TheoryData<string> CredenciaisRecusadas => new()
    {
        "Bearer " + CredencialRemota.Gerar(),
        "Bearer dcli_curto",
        "Bearer ghp_ValorSecretoDoTokenGitHub1234567890",
        "Basic ZGFudGU6c2VuaGE=",
        "dcli_semEsquemaAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA",
        "Bearer"
    };

    [Theory]
    [MemberData(nameof(CredenciaisRecusadas))]
    public async Task CredencialDesconhecidaOuMalformadaRecusaSemConsultarNemEcoar(string autorizacao)
    {
        using var cliente = Cliente(Host());
        using var requisicao = new HttpRequestMessage(HttpMethod.Get, Rota("repo=@dante&grupo=engenharia"));
        requisicao.Headers.TryAddWithoutValidation("Authorization", autorizacao);

        var resposta = await cliente.SendAsync(requisicao);

        Assert.Equal(HttpStatusCode.Unauthorized, resposta.StatusCode);
        var corpo = await resposta.Content.ReadAsStringAsync();
        Assert.DoesNotContain("dcli_", corpo);
        Assert.DoesNotContain("ghp_", corpo);
        Assert.Empty(planos.Pedidos);
        Assert.All(auditoria.Mensagens, m => Assert.DoesNotContain(autorizacao.Split(' ').Last(), m));
    }

    [Fact]
    public async Task DuasCredenciaisNaMesmaRequisicaoSaoRecusadas()
    {
        using var cliente = Cliente(Host());
        using var requisicao = new HttpRequestMessage(HttpMethod.Get, Rota("repo=@dante&grupo=engenharia"));
        requisicao.Headers.TryAddWithoutValidation("Authorization", ["Bearer " + token, "Bearer " + token]);

        Assert.Equal(HttpStatusCode.Unauthorized, (await cliente.SendAsync(requisicao)).StatusCode);
        Assert.Empty(planos.Pedidos);
    }

    [Fact]
    public async Task ClienteRevogadoNaConfiguracaoRecusa()
    {
        using var cliente = Cliente(Host(new() { ["CliRemota:Clientes:notebook:Revogado"] = "true" }));

        var resposta = await GetAsync(cliente, "repo=@dante&grupo=engenharia", token);

        Assert.Equal(HttpStatusCode.Unauthorized, resposta.StatusCode);
        Assert.Empty(planos.Pedidos);
        Assert.Contains(auditoria.Mensagens, m => m.Contains("credencial revogada recusada (cliente notebook"));
    }

    // A configuração é relida a cada requisição: revogar (ou remover) o cliente vale na requisição seguinte, sem reinício
    // e sem estado em memória que mantenha a sessão.
    [Fact]
    public async Task RevogacaoEmTempoDeExecucaoValeNaRequisicaoSeguinte()
    {
        var mutavel = new ConfiguracaoMutavel();
        using var cliente = Cliente(Host(mutavel: mutavel));

        Assert.Equal(HttpStatusCode.OK, (await GetAsync(cliente, "repo=@dante&grupo=engenharia", token)).StatusCode);
        mutavel.Definir("CliRemota:Clientes:notebook:Revogado", "true");
        Assert.Equal(HttpStatusCode.Unauthorized, (await GetAsync(cliente, "repo=@dante&grupo=engenharia", token)).StatusCode);
        mutavel.Definir("CliRemota:Clientes:notebook:Revogado", "false");
        Assert.Equal(HttpStatusCode.OK, (await GetAsync(cliente, "repo=@dante&grupo=engenharia", token)).StatusCode);

        Assert.Equal(2, planos.Pedidos.Count);
    }

    // ---- endpoint: autorização e transporte ----

    [Fact]
    public async Task RepositorioForaDaCredencialRecusa403SemConsultar()
    {
        var outro = CredencialRemota.Gerar();
        using var cliente = Cliente(Host(new()
        {
            ["CliRemota:Clientes:outro:HashDoToken"] = CredencialRemota.Hash(outro),
            ["CliRemota:Clientes:outro:Repositorios:0"] = "@app",
            ["CliRemota:Clientes:outro:Permissoes:0"] = "esteira.plano.ler"
        }));

        Assert.Equal(HttpStatusCode.Forbidden, (await GetAsync(cliente, "repo=@app&grupo=engenharia", token)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await GetAsync(cliente, "repo=@dante&grupo=engenharia", outro)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await GetAsync(cliente, "repo=@app&grupo=engenharia", outro)).StatusCode);

        Assert.Equal(["@app"], planos.Pedidos.Select(p => p.Alias));
        Assert.Contains(auditoria.Mensagens, m => m.Contains("cliente notebook sem permissão para @app"));
    }

    // Sem TLS, só loopback (um proxy TLS local); de outra origem, recusado antes de avaliar o token, mesmo válido.
    [Theory]
    [InlineData(null, HttpStatusCode.Forbidden)]
    [InlineData("203.0.113.7", HttpStatusCode.Forbidden)]
    [InlineData("127.0.0.1", HttpStatusCode.OK)]
    [InlineData("::1", HttpStatusCode.OK)]
    [InlineData("::ffff:127.0.0.1", HttpStatusCode.OK)]
    public async Task SemTlsSoLoopback(string? origem, HttpStatusCode esperado)
    {
        var factory = Host(servicos: services => services.AddSingleton<IStartupFilter>(
            new OrigemDaConexao(origem is null ? null : IPAddress.Parse(origem))));
        using var cliente = factory.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("http://localhost/") });

        var resposta = await GetAsync(cliente, "repo=@dante&grupo=engenharia", token);

        Assert.Equal(esperado, resposta.StatusCode);
        Assert.Equal(esperado == HttpStatusCode.OK ? 1 : 0, planos.Pedidos.Count);
    }

    // ---- endpoint: gramática fechada ----

    [Theory]
    [InlineData("grupo=engenharia")]
    [InlineData("repo=@dante")]
    [InlineData("repo=dante&grupo=engenharia")]
    [InlineData("repo=@Dante&grupo=engenharia")]
    [InlineData("repo=@dante&grupo=Engenharia")]
    [InlineData("repo=@dante&grupo=engenharia&issue=0")]
    [InlineData("repo=@dante&grupo=engenharia&issue=%23359")]
    [InlineData("repo=@dante&grupo=engenharia&issue=abc")]
    [InlineData("repo=@dante&grupo=engenharia&sha=ABCDEF0123456789ABCDEF0123456789ABCDEF01")]
    [InlineData("repo=@dante&grupo=engenharia&sha=123")]
    [InlineData("repo=@dante&grupo=engenharia&extra=1")]
    [InlineData("repo=@dante&repo=@dante&grupo=engenharia")]
    [InlineData("repo=@dante&grupo=engenharia&token=dcli_x")]
    public async Task PedidoForaDaGramaticaRecusa400SemConsultarNemEcoar(string consulta)
    {
        using var cliente = Cliente(Host());

        var resposta = await GetAsync(cliente, consulta, token);

        Assert.Equal(HttpStatusCode.BadRequest, resposta.StatusCode);
        var corpo = await resposta.Content.ReadAsStringAsync();
        Assert.DoesNotContain("engenharia", corpo, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("dcli_", corpo);
        Assert.Empty(planos.Pedidos);
    }

    // ---- endpoint: limite, erro interno, configuração ----

    [Fact]
    public async Task LimiteDeTaxaPorClienteResponde429()
    {
        using var cliente = Cliente(Host(new() { ["CliRemota:LimitePorMinuto"] = "2" }));

        var codigos = new List<HttpStatusCode>();
        for (var i = 0; i < 3; i++) codigos.Add((await GetAsync(cliente, "repo=@dante&grupo=engenharia", token)).StatusCode);

        Assert.Equal([HttpStatusCode.OK, HttpStatusCode.OK, HttpStatusCode.TooManyRequests], codigos);
        Assert.Equal(2, planos.Pedidos.Count);
    }

    [Fact]
    public async Task FalhaInternaDoPlanoNaoExpoeDetalhe()
    {
        planos.Responder = _ => throw new InvalidOperationException("segredo-sintetico Host=db;Password=x");
        using var cliente = Cliente(Host());

        var resposta = await GetAsync(cliente, "repo=@dante&grupo=engenharia", token);

        Assert.Equal(HttpStatusCode.InternalServerError, resposta.StatusCode);
        var corpo = await resposta.Content.ReadAsStringAsync();
        Assert.DoesNotContain("segredo", corpo);
        Assert.DoesNotContain("InvalidOperationException", corpo);
        Assert.DoesNotContain("Password", corpo);
    }

    public static TheoryData<string, string?> ConfiguracoesInvalidas => new()
    {
        { "CliRemota:Clientes:notebook:HashDoToken", "sha256:ABC" },
        { "CliRemota:Clientes:notebook:HashDoToken", "dcli_tokenEmVezDoHash" },
        { "CliRemota:Clientes:notebook:Permissoes:0", "esteira.executar" },
        { "CliRemota:Clientes:notebook:Repositorios:0", "dante x" },
        { "CliRemota:LimitePorMinuto", "0" },
        { "CliRemota:Clientes:x_y:HashDoToken", null },
        { "CliRemota:Habilitada", "talvez" }
    };

    // Habilitada com configuração inválida não sobe: o host falha na partida em vez de servir com regra frouxa.
    [Theory]
    [MemberData(nameof(ConfiguracoesInvalidas))]
    public void ConfiguracaoInvalidaImpedeAPartida(string chave, string? valor)
    {
        var extra = new Dictionary<string, string?> { [chave] = valor ?? CredencialRemota.Hash(CredencialRemota.Gerar()) };
        var erro = Record.Exception(() => Host(extra).CreateClient());
        Assert.NotNull(erro);
        Assert.Empty(planos.Pedidos);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void HabilitadaSemClienteValidoOuComHashRepetidoNaoSobe(bool repetido)
    {
        var extra = repetido
            ? new Dictionary<string, string?>
            {
                ["CliRemota:Clientes:outro:HashDoToken"] = CredencialRemota.Hash(token),
                ["CliRemota:Clientes:outro:Repositorios:0"] = "@dante",
                ["CliRemota:Clientes:outro:Permissoes:0"] = "esteira.plano.ler"
            }
            : null;
        Assert.NotNull(Record.Exception(() => Host(extra, cliente: repetido).CreateClient()));
    }

    // ---- endpoint: sucesso, contrato e auditoria ----

    [Fact]
    public async Task PlanoServidoEOContratoV1DaApplicationSemSegredoComAuditoria()
    {
        using var cliente = Cliente(Host());

        var resposta = await GetAsync(cliente, $"repo=%40dante&grupo=engenharia&issue=7&sha={new string('a', 40)}", token);

        Assert.Equal(HttpStatusCode.OK, resposta.StatusCode);
        Assert.Equal("application/json", resposta.Content.Headers.ContentType!.MediaType);
        Assert.True(resposta.Headers.CacheControl!.NoStore);
        var pedido = Assert.Single(planos.Pedidos);
        Assert.Equal(new PedidoDoPlanoDaEsteiraDto("@dante", "engenharia", 7, new string('a', 40)), pedido);
        var corpo = await resposta.Content.ReadAsStringAsync();
        Assert.Equal(PlanoDaEsteiraJson.Serializar(planos.Responder(pedido)), corpo);
        Assert.DoesNotContain("secret://", corpo);
        Assert.DoesNotContain(token, corpo);

        var servido = Assert.Single(auditoria.Mensagens, m => m.Contains("plano servido"));
        Assert.Contains("cliente notebook (@dante, Issue 7, situação AguardandoAutorizacaoHumana", servido);
        Assert.All(auditoria.Mensagens, m =>
        {
            Assert.DoesNotContain(token, m);
            Assert.DoesNotContain(CredencialRemota.Hash(token)[7..], m);
        });
    }

    // ---- CLI remota contra a WebApi em memória ----

    // O mesmo plano pela fonte local e pela remota sai byte a byte igual, em JSON e em texto, com o mesmo código.
    [Theory]
    [InlineData(SituacaoDoPlanoDaEsteira.AguardandoAutorizacaoHumana, CodigosDeSaida.Sucesso)]
    [InlineData(SituacaoDoPlanoDaEsteira.Bloqueado, CodigosDeSaida.PlanoBloqueado)]
    public async Task CliRemotaDaOMesmoJsonETextoDaFonteLocal(SituacaoDoPlanoDaEsteira situacao, int codigo)
    {
        planos.Responder = pedido => CliDoDanteTests.Plano(situacao) with { Pedido = pedido };
        var transporte = Host().Server.CreateHandler();
        var local = new FonteDeDto(pedido => CliDoDanteTests.Plano(situacao) with { Pedido = pedido });
        string[] args = ["esteira", "plano", "--repo", "dante", "--grupo", "engenharia", "--issue", "7"];

        foreach (var formato in new[] { Array.Empty<string>(), ["--json"] })
        {
            var remoto = await CliAsync(transporte, [.. args, .. formato, "--modo", "remoto"]);
            var pelaFonteLocal = await CliAsync(transporte, [.. args, .. formato], fonteLocal: local);

            Assert.Equal(codigo, remoto.Codigo);
            Assert.Equal(codigo, pelaFonteLocal.Codigo);
            Assert.Empty(remoto.Erros);
            Assert.Equal(pelaFonteLocal.Saida, remoto.Saida);
        }
        Assert.Equal(2, planos.Pedidos.Count);
        Assert.Equal(2, local.Chamadas);
    }

    [Fact]
    public async Task ModoVemDaOpcaoOuDeDanteModoENuncaTrocaSozinho()
    {
        var transporte = Host().Server.CreateHandler();
        var local = new FonteDeDto(pedido => CliDoDanteTests.Plano(SituacaoDoPlanoDaEsteira.Bloqueado) with { Pedido = pedido });
        string[] args = ["esteira", "plano", "--repo", "dante", "--grupo", "engenharia"];

        var peloAmbiente = await CliAsync(transporte, args, new() { ["DANTE_MODO"] = "remoto" }, local);
        Assert.Equal((CodigosDeSaida.Sucesso, 1, 0), (peloAmbiente.Codigo, planos.Pedidos.Count, local.Chamadas));

        var opcaoVence = await CliAsync(transporte, [.. args, "--modo", "local"], new() { ["DANTE_MODO"] = "remoto" }, local);
        Assert.Equal((CodigosDeSaida.PlanoBloqueado, 1, 1), (opcaoVence.Codigo, planos.Pedidos.Count, local.Chamadas));

        var semNada = await CliAsync(transporte, args, fonteLocal: local);
        Assert.Equal((CodigosDeSaida.PlanoBloqueado, 1, 2), (semNada.Codigo, planos.Pedidos.Count, local.Chamadas));

        var invalido = await CliAsync(transporte, args, new() { ["DANTE_MODO"] = "remota" }, local);
        Assert.Equal(CodigosDeSaida.UsoInvalido, invalido.Codigo);
        Assert.StartsWith("erro: DANTE_MODO inválida", invalido.Erros);
        Assert.DoesNotContain("remota", invalido.Erros.Replace("remoto", ""));

        var opcaoInvalida = await CliAsync(transporte, [.. args, "--modo", "automatico"], fonteLocal: local);
        Assert.Equal(CodigosDeSaida.UsoInvalido, opcaoInvalida.Codigo);
        Assert.Equal((1, 2), (planos.Pedidos.Count, local.Chamadas));
    }

    // Cada falha do remoto tem código próprio (5 autenticação, 6 transporte), mensagem fixa sem corpo, URL ou token, e
    // nunca consulta a fonte local.
    public static TheoryData<string, int> FalhasDoRemoto => new()
    {
        { "401", CodigosDeSaida.AutenticacaoRecusada },
        { "403", CodigosDeSaida.AutenticacaoRecusada },
        { "404", CodigosDeSaida.FalhaRemota },
        { "429", CodigosDeSaida.FalhaRemota },
        { "400", CodigosDeSaida.FalhaRemota },
        { "500", CodigosDeSaida.FalhaRemota },
        { "503", CodigosDeSaida.FalhaRemota },
        { "redirecionamento", CodigosDeSaida.FalhaRemota },
        { "html", CodigosDeSaida.FalhaRemota },
        { "json-invalido", CodigosDeSaida.FalhaRemota },
        { "formato-v2", CodigosDeSaida.FalhaRemota },
        { "campo-desconhecido", CodigosDeSaida.FalhaRemota },
        { "campo-ausente", CodigosDeSaida.FalhaRemota },
        { "elemento-nulo", CodigosDeSaida.FalhaRemota },
        { "outro-pedido", CodigosDeSaida.FalhaRemota },
        { "grande-demais", CodigosDeSaida.FalhaRemota },
        { "rede", CodigosDeSaida.FalhaRemota },
        { "tls", CodigosDeSaida.FalhaRemota },
        { "tempo", CodigosDeSaida.FalhaRemota }
    };

    [Theory]
    [MemberData(nameof(FalhasDoRemoto))]
    public async Task FalhaDoRemotoTemCodigoProprioENaoCaiParaOLocal(string caso, int codigo)
    {
        var local = new FonteDeDto(_ => throw new InvalidOperationException("não deveria consultar"));
        var transporte = new TransporteFalso(requisicao => Responder(caso, requisicao));

        var resultado = await CliAsync(transporte, ["esteira", "plano", "--repo", "dante", "--grupo", "engenharia", "--json",
            "--modo", "remoto"], fonteLocal: local, limiteDeTempo: TimeSpan.FromMilliseconds(300));

        Assert.Equal(codigo, resultado.Codigo);
        Assert.Empty(resultado.Saida);
        Assert.StartsWith("erro: ", resultado.Erros);
        Assert.DoesNotContain("corpo-sintetico", resultado.Erros);
        Assert.DoesNotContain(token, resultado.Erros);
        Assert.DoesNotContain("localhost", resultado.Erros);
        Assert.Equal(0, local.Chamadas);
        var enviada = Assert.Single(transporte.Requisicoes);
        Assert.Equal(("Bearer", token), (enviada.Headers.Authorization!.Scheme, enviada.Headers.Authorization.Parameter));
        Assert.Equal("/api/cli/v1/esteira/plano?repo=%40dante&grupo=engenharia", enviada.RequestUri!.PathAndQuery);
    }

    // Sem credencial utilizável, nenhuma requisição sai (nem anônima) e o código é 5.
    [Theory]
    [InlineData("ausente")]
    [InlineData("malformada")]
    [InlineData("insegura")]
    public async Task CredencialLocalInutilizavelNaoEnviaNada(string caso)
    {
        var arquivo = Path.Combine(diretorio, "token-" + caso);
        if (caso == "malformada") File.WriteAllText(arquivo, "nao-e-um-token\n");
        if (caso == "insegura")
        {
            if (OperatingSystem.IsWindows()) return;
            File.WriteAllText(arquivo, token);
            File.SetUnixFileMode(arquivo, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead);
        }
        var transporte = new TransporteFalso(_ => throw new InvalidOperationException("não deveria enviar"));

        var resultado = await CliAsync(transporte, ["esteira", "plano", "--repo", "dante", "--grupo", "engenharia",
            "--modo", "remoto"], cofre: new CofreEmArquivo(arquivo, "o arquivo de teste"));

        Assert.Equal(CodigosDeSaida.AutenticacaoRecusada, resultado.Codigo);
        Assert.Contains("o arquivo de teste", resultado.Erros);
        Assert.DoesNotContain(token, resultado.Erros);
        Assert.Empty(transporte.Requisicoes);
    }

    // A resposta vem da rede: texto hostil ou um segredo num campo chega ao terminal sanitizado, em texto e em JSON.
    [Fact]
    public async Task RespostaRemotaESanitizadaDeNovo()
    {
        var transporte = new TransporteFalso(requisicao =>
        {
            var pedido = new PedidoDoPlanoDaEsteiraDto("@dante", "engenharia");
            var json = PlanoDaEsteiraJson.Serializar(CliDoDanteTests.Plano(SituacaoDoPlanoDaEsteira.Bloqueado) with
                {
                    Pedido = pedido
                })
                .Replace("\"titulo\": \"Tarefa\"", "\"titulo\": \"\\u001b[31mTarefa\\u202e ghp_ValorSecretoDoTokenGitHub1234567890\"");
            Assert.Contains("ghp_", json);
            return Task.FromResult(Json(json));
        });

        foreach (var formato in new[] { Array.Empty<string>(), ["--json"] })
        {
            var resultado = await CliAsync(transporte, ["esteira", "plano", "--repo", "dante", "--grupo", "engenharia",
                "--modo", "remoto", .. formato]);
            Assert.Equal(CodigosDeSaida.PlanoBloqueado, resultado.Codigo);
            IEnumerable<string> textos = formato.Length == 0
                ? [resultado.Saida]
                : Textos(JsonDocument.Parse(resultado.Saida).RootElement).ToArray();
            Assert.All(textos, texto =>
            {
                Assert.DoesNotContain('\u001b', texto);
                Assert.DoesNotContain('‮', texto);
                Assert.DoesNotContain("ghp_", texto);
            });
            Assert.Contains(SanitizacaoDoPlano.Redigido, resultado.Saida);
        }
    }

    // ---- configuração do cliente ----

    [Theory]
    [InlineData("https://dante.exemplo.ts.net", "https://dante.exemplo.ts.net/")]
    [InlineData("https://dante.exemplo.ts.net:8443/dante", "https://dante.exemplo.ts.net:8443/dante/")]
    [InlineData("http://localhost:5000", "http://localhost:5000/")]
    [InlineData("http://127.0.0.1:5000/", "http://127.0.0.1:5000/")]
    [InlineData("http://[::1]:5000", "http://[::1]:5000/")]
    public void EnderecoSeguroEAceito(string valor, string esperado) =>
        Assert.Equal(esperado, ConfiguracaoDoModoRemoto.LerEndereco(valor).AbsoluteUri);

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("dante.exemplo.ts.net")]
    [InlineData("/api")]
    [InlineData("http://dante.exemplo.ts.net")]
    [InlineData("http://192.168.0.10:5000")]
    [InlineData("ftp://dante.exemplo.ts.net")]
    [InlineData("https://dono:senha@dante.exemplo.ts.net")]
    [InlineData("https://dante.exemplo.ts.net/?token=x")]
    [InlineData("https://dante.exemplo.ts.net/#x")]
    public async Task EnderecoInseguroOuAusenteSaiComQuatroSemEnviarNemCairParaOLocal(string? valor)
    {
        var local = new FonteDeDto(_ => throw new InvalidOperationException("não deveria consultar"));
        var ambiente = new Dictionary<string, string?>
        {
            ["DANTE_REMOTO_URL"] = valor,
            ["DANTE_REMOTO_TOKEN_ARQUIVO"] = Path.Combine(diretorio, "nao-lido")
        };
        var saida = new StringWriter();
        var erros = new StringWriter();
        var aplicacao = new AplicacaoDaCli(
            modo => modo == ModoDeConexao.Remoto ? FonteRemotaDoPlanoDaEsteira.DoAmbiente(n => ambiente.GetValueOrDefault(n)) : local,
            saida, erros, n => ambiente.GetValueOrDefault(n));

        var codigo = await aplicacao.ExecutarAsync(["esteira", "plano", "--repo", "dante", "--grupo", "engenharia", "--modo",
            "remoto"]);

        Assert.Equal(CodigosDeSaida.ConfiguracaoInvalida, codigo);
        Assert.Contains("(DANTE_REMOTO_URL)", erros.ToString());
        if (!string.IsNullOrEmpty(valor)) Assert.DoesNotContain(valor, erros.ToString());
        Assert.Empty(saida.ToString());
        Assert.Equal(0, local.Chamadas);
    }

    [Fact]
    public void CofreEscolhidoPorVariavelOuPeloSistemaSemAlternativa()
    {
        var explicito = ConfiguracaoDoModoRemoto.Cofre(n => n == "DANTE_REMOTO_TOKEN_ARQUIVO" ? Path.Combine(diretorio, "t") : null);
        Assert.IsType<CofreEmArquivo>(explicito);
        Assert.Contains("DANTE_REMOTO_TOKEN_ARQUIVO", explicito.Descricao);

        var relativo = Assert.Throws<FalhaDoModoRemotoException>(() =>
            ConfiguracaoDoModoRemoto.Cofre(n => n == "DANTE_REMOTO_TOKEN_ARQUIVO" ? "token" : null));
        Assert.Equal(FalhaDoModoRemoto.ConfiguracaoInvalida, relativo.Falha);

        var doSistema = ConfiguracaoDoModoRemoto.Cofre(n => n == "XDG_CONFIG_HOME" ? diretorio : null);
        if (OperatingSystem.IsWindows()) Assert.IsType<GerenciadorDeCredenciaisDoWindows>(doSistema);
        else Assert.IsType<CofreEmArquivo>(doSistema);
    }

    // O token nasce no cliente e vai direto para o cofre (600, diretório 700); só o hash sai, e o host o aceita.
    [Fact]
    public async Task GerarCredencialGravaNoCofreImprimeSoOHashENaoSobrescreve()
    {
        if (OperatingSystem.IsWindows()) return;
        var ambiente = new Dictionary<string, string?> { ["XDG_CONFIG_HOME"] = diretorio };
        var arquivo = Path.Combine(diretorio, "dante", "token-remoto");

        var gerada = await ComandoAsync(ambiente, "remoto", "credencial", "gerar");

        Assert.Equal(CodigosDeSaida.Sucesso, gerada.Codigo);
        var gravado = File.ReadAllText(arquivo).Trim();
        Assert.True(CredencialRemota.Valida(gravado));
        Assert.Equal(CredencialRemota.Hash(gravado) + Environment.NewLine, gerada.Saida);
        Assert.Matches("^sha256:[0-9a-f]{64}$", gerada.Saida.Trim());
        Assert.DoesNotContain(gravado, gerada.Saida + gerada.Erros);
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(arquivo));
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute,
            File.GetUnixFileMode(Path.GetDirectoryName(arquivo)!));

        var repetida = await ComandoAsync(ambiente, "remoto", "credencial", "gerar");
        Assert.Equal(CodigosDeSaida.ConfiguracaoInvalida, repetida.Codigo);
        Assert.Empty(repetida.Saida);
        Assert.Equal(gravado, File.ReadAllText(arquivo).Trim());

        // O hash impresso é o que o host declara: a credencial gravada autentica.
        var host = Host(new() { ["CliRemota:Clientes:notebook:HashDoToken"] = gerada.Saida.Trim() });
        var cofre = ConfiguracaoDoModoRemoto.Cofre(n => ambiente.GetValueOrDefault(n));
        var resultado = await CliAsync(host.Server.CreateHandler(), ["esteira", "plano", "--repo", "dante", "--grupo",
            "engenharia", "--modo", "remoto"], cofre: cofre);
        Assert.Equal(CodigosDeSaida.Sucesso, resultado.Codigo);
    }

    [Theory]
    [InlineData("remoto")]
    [InlineData("remoto", "--help")]
    [InlineData("remoto", "credencial", "gerar", "--help")]
    public async Task AjudaDoRemotoDescreveCofreVariaveisECodigos(params string[] args)
    {
        var resultado = await ComandoAsync([], args);
        Assert.Equal(CodigosDeSaida.Sucesso, resultado.Codigo);
        foreach (var trecho in new[] { "credencial gerar", "dante-cli", "token-remoto", "DANTE_REMOTO_URL", "DANTE_MODO",
                     "DANTE_REMOTO_TOKEN_ARQUIVO", "Revogado" })
            Assert.Contains(trecho, resultado.Saida);
        Assert.Empty(resultado.Erros);
    }

    [Theory]
    [InlineData("remoto", "credencial")]
    [InlineData("remoto", "credencial", "mostrar")]
    [InlineData("remoto", "credencial", "gerar", "--token", "dcli_valorQueNaoPodeVoltar")]
    public async Task RemotoForaDaGramaticaEUsoInvalidoSemEco(params string[] args)
    {
        var resultado = await ComandoAsync([], args);
        Assert.Equal(CodigosDeSaida.UsoInvalido, resultado.Codigo);
        Assert.DoesNotContain("dcli_", resultado.Erros);
        Assert.Empty(resultado.Saida);
    }

    // ---- sem efeitos: a composição real da WebApi, sem banco nem App ----

    // O endpoint usa a mesma Application que a CLI local: sem banco, App, política nem grupo, o plano remoto sai igual ao
    // local (gates não configurados, sem rede) e nenhum processo de agente é lançado.
    [Fact]
    public async Task ComposicaoRealSemBancoNemAppDaOMesmoPlanoDaLocalSemEfeitos()
    {
        var lancador = new LancadorQueConta();
        var catalogo = Path.Combine(diretorio, "repositories.json");
        var politicas = Path.Combine(diretorio, "sem-politicas");
        var host = Host(new()
        {
            [PoliticasDaEsteiraEmArquivo.ChaveDoDiretorio] = politicas,
            ["CliRemota:Clientes:notebook:Repositorios:1"] = "@app"
        }, planoReal: true, servicos: services => services
            .Replace(ServiceDescriptor.Singleton(new RepositoryRegistry(catalogo)))
            .Replace(ServiceDescriptor.Singleton<IInteractiveAgentProcessLauncher>(lancador)));
        var local = new FonteLocalDoPlanoDaEsteira(new ConfigurationBuilder().AddInMemoryCollection(
                new Dictionary<string, string?> { [PoliticasDaEsteiraEmArquivo.ChaveDoDiretorio] = politicas }).Build(),
            diretorio, services => services
                .AddSingleton(new RepositoryRegistry(catalogo))
                .Replace(ServiceDescriptor.Singleton<IInteractiveAgentProcessLauncher>(lancador)));
        string[] args = ["esteira", "plano", "--repo", "app", "--grupo", "eng", "--issue", "7", "--json"];

        var remoto = await CliAsync(host.Server.CreateHandler(), [.. args, "--modo", "remoto"]);
        var pelaLocal = await CliAsync(host.Server.CreateHandler(), args, fonteLocal: local);

        Assert.Equal((CodigosDeSaida.PlanoBloqueado, CodigosDeSaida.PlanoBloqueado), (remoto.Codigo, pelaLocal.Codigo));
        Assert.Empty(remoto.Erros);
        Assert.Equal(SemInstante(pelaLocal.Saida), SemInstante(remoto.Saida));
        using var documento = JsonDocument.Parse(remoto.Saida);
        var gates = documento.RootElement.GetProperty("gates").EnumerateArray()
            .Select(g => g.GetProperty("situacao").GetString()!).ToArray();
        Assert.Equal(["Indeterminado", "NaoConfigurado", "NaoConfigurado", "NaoConfigurado", "Bloqueado"], gates[..5]);
        Assert.Equal(0, lancador.Chamadas);
    }

    // ---- apoio ----

    private WebApplicationFactory<Dante.WebApi.Program> Host(Dictionary<string, string?>? extra = null,
        ConfiguracaoMutavel? mutavel = null, bool planoReal = false, Action<IServiceCollection>? servicos = null,
        bool cliente = true)
    {
        var valores = new Dictionary<string, string?>
        {
            ["CliRemota:Habilitada"] = "true",
            ["Logging:LogLevel:Default"] = "Information"
        };
        if (cliente)
        {
            valores["CliRemota:Clientes:notebook:HashDoToken"] = CredencialRemota.Hash(token);
            valores["CliRemota:Clientes:notebook:Repositorios:0"] = "@dante";
            valores["CliRemota:Clientes:notebook:Permissoes:0"] = "esteira.plano.ler";
        }
        foreach (var (chave, valor) in extra ?? []) valores[chave] = valor;
        var factory = new WebApplicationFactory<Dante.WebApi.Program>().WithWebHostBuilder(builder =>
        {
            foreach (var (chave, valor) in valores) builder.UseSetting(chave, valor);
            if (mutavel is not null) builder.ConfigureAppConfiguration(configuracao => configuracao.Add(mutavel));
            builder.ConfigureLogging(logs => logs.AddProvider(auditoria));
            builder.ConfigureTestServices(services =>
            {
                if (!planoReal) services.Replace(ServiceDescriptor.Scoped<IPlanoDaEsteiraAppService>(_ => planos));
                servicos?.Invoke(services);
            });
        });
        descartaveis.Add(factory);
        return factory;
    }

    private static HttpClient Cliente(WebApplicationFactory<Dante.WebApi.Program> factory) =>
        factory.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri(Remoto) });

    private static string Rota(string consulta) => ConfiguracaoDaCliRemota.Rota + "?" + consulta;

    private static Task<HttpResponseMessage> GetAsync(HttpClient cliente, string consulta, string? autorizacao)
    {
        var requisicao = new HttpRequestMessage(HttpMethod.Get, Rota(consulta));
        if (autorizacao is not null) requisicao.Headers.Authorization = new AuthenticationHeaderValue("Bearer", autorizacao);
        return cliente.SendAsync(requisicao);
    }

    private ICofreDaCredencialRemota CofreComToken()
    {
        var cofre = new CofreEmArquivo(Path.Combine(diretorio, "cofre", Guid.NewGuid().ToString("N")), "o cofre de teste");
        cofre.Gravar(token);
        return cofre;
    }

    // A CLI com as duas fontes: a remota sobre o transporte dado e um cofre com o token do teste; a local, a informada
    // (por padrão, uma que falha se consultada).
    private async Task<Resultado> CliAsync(HttpMessageHandler transporte, string[] args,
        Dictionary<string, string?>? ambiente = null, IFonteDoPlanoDaEsteira? fonteLocal = null,
        ICofreDaCredencialRemota? cofre = null, TimeSpan? limiteDeTempo = null)
    {
        var cofreUsado = cofre ?? CofreComToken();
        var local = fonteLocal ?? new FonteDeDto(_ => throw new InvalidOperationException("não deveria consultar"));
        return await ExecutarAsync(modo => modo == ModoDeConexao.Remoto
            ? new FonteRemotaDoPlanoDaEsteira(new Uri(Remoto), cofreUsado, transporte, limiteDeTempo)
            : local, args, ambiente);
    }

    private static async Task<Resultado> ExecutarAsync(Func<ModoDeConexao, IFonteDoPlanoDaEsteira> fontes, string[] args,
        Dictionary<string, string?>? ambiente)
    {
        var saida = new StringWriter();
        var erros = new StringWriter();
        var codigo = await new AplicacaoDaCli(fontes, saida, erros, nome => ambiente?.GetValueOrDefault(nome)).ExecutarAsync(args);
        return new Resultado(codigo, saida.ToString(), erros.ToString());
    }

    private static async Task<Resultado> ComandoAsync(Dictionary<string, string?> ambiente, params string[] args)
    {
        var saida = new StringWriter();
        var erros = new StringWriter();
        var codigo = await new AplicacaoDaCli(_ => throw new InvalidOperationException("não deveria consultar"), saida, erros,
            nome => ambiente.GetValueOrDefault(nome)).ExecutarAsync(args);
        return new Resultado(codigo, saida.ToString(), erros.ToString());
    }

    // Instantes da consulta (o plano e cada leitura de cota): o resto do JSON é igual byte a byte.
    private static string SemInstante(string json) =>
        System.Text.RegularExpressions.Regex.Replace(json, "\"(obtidoEm|consultadaEm)\": \"[^\"]*\"", "\"$1\": \"-\"");

    private static IEnumerable<string> Textos(JsonElement elemento) => elemento.ValueKind switch
    {
        JsonValueKind.String => [elemento.GetString()!],
        JsonValueKind.Object => elemento.EnumerateObject().SelectMany(p => Textos(p.Value)),
        JsonValueKind.Array => elemento.EnumerateArray().SelectMany(Textos),
        _ => []
    };

    private static HttpResponseMessage Json(string corpo) =>
        new(HttpStatusCode.OK) { Content = new StringContent(corpo, Encoding.UTF8, "application/json") };

    // Respostas fora do contrato; o corpo sintético nunca pode aparecer no terminal.
    private static async Task<HttpResponseMessage> Responder(string caso, HttpRequestMessage requisicao)
    {
        var pedido = new PedidoDoPlanoDaEsteiraDto("@dante", "engenharia");
        var valido = PlanoDaEsteiraJson.Serializar(CliDoDanteTests.Plano(SituacaoDoPlanoDaEsteira.Bloqueado) with { Pedido = pedido });
        switch (caso)
        {
            case "redirecionamento":
                var redirecionada = new HttpResponseMessage(HttpStatusCode.Found);
                redirecionada.Headers.Location = new Uri("https://outro.exemplo/corpo-sintetico");
                return redirecionada;
            case "html":
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("<html>corpo-sintetico</html>", Encoding.UTF8, "text/html")
                };
            case "json-invalido":
                return Json("{\"formato\": \"corpo-sintetico\"");
            case "formato-v2":
                return Json(valido.Replace(PlanoDaEsteiraJson.Formato, "dante.esteira.plano/v2"));
            case "campo-desconhecido":
                return Json(valido.Replace("\"sombra\": true,", "\"sombra\": true, \"extra\": \"corpo-sintetico\","));
            case "campo-ausente":
                return Json(valido.Replace("\"hashDaIdentidade\":", "\"outroNome\":"));
            case "elemento-nulo":
                return Json(valido.Replace("\"riscos\": [", "\"riscos\": [null, "));
            case "outro-pedido":
                return Json(valido.Replace("\"repositorio\": \"@dante\"", "\"repositorio\": \"@outro\""));
            case "grande-demais":
                return Json(valido.Replace("\"riscos\": [", "\"riscos\": [\"" + new string('x', FonteRemotaDoPlanoDaEsteira.LimiteDaResposta) + "\", "));
            case "rede":
                throw new HttpRequestException("corpo-sintetico: connection refused");
            case "tls":
                throw new HttpRequestException("corpo-sintetico", new AuthenticationException("corpo-sintetico"));
            case "tempo":
                await Task.Delay(TimeSpan.FromSeconds(30));
                throw new InvalidOperationException("inalcançável");
            default:
                return new HttpResponseMessage((HttpStatusCode)int.Parse(caso))
                {
                    Content = new StringContent("{\"title\": \"corpo-sintetico\"}", Encoding.UTF8, "application/problem+json")
                };
        }
    }

    private sealed record Resultado(int Codigo, string Saida, string Erros);

    private sealed class PlanosFalsos : IPlanoDaEsteiraAppService
    {
        private readonly ConcurrentQueue<PedidoDoPlanoDaEsteiraDto> pedidos = new();

        public IReadOnlyList<PedidoDoPlanoDaEsteiraDto> Pedidos => pedidos.ToArray();

        public Func<PedidoDoPlanoDaEsteiraDto, PlanoDaEsteiraDto> Responder { get; set; } = pedido =>
            CliDoDanteTests.Plano(SituacaoDoPlanoDaEsteira.AguardandoAutorizacaoHumana) with { Pedido = pedido };

        public Task<PlanoDaEsteiraDto> PlanejarAsync(PedidoDoPlanoDaEsteiraDto pedido, CancellationToken cancellationToken = default)
        {
            pedidos.Enqueue(pedido);
            return Task.FromResult(Responder(pedido));
        }

        public Task<PlanoDaEsteiraDto> PlanejarCorrecaoAsync(PedidoDoPlanoDaEsteiraDto pedido, CancellationToken cancellationToken = default) =>
            PlanejarAsync(pedido, cancellationToken);
    }

    private sealed class FonteDeDto(Func<PedidoDoPlanoDaEsteiraDto, PlanoDaEsteiraDto> responder) : IFonteDoPlanoDaEsteira
    {
        private int chamadas;
        public int Chamadas => Volatile.Read(ref chamadas);

        public Task<PlanoDaEsteiraJson.PlanoJson> PlanejarAsync(PedidoDoPlanoDaEsteiraDto pedido, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref chamadas);
            return Task.FromResult(PlanoDaEsteiraJson.Mapear(responder(pedido)));
        }
    }

    private sealed class TransporteFalso(Func<HttpRequestMessage, Task<HttpResponseMessage>> responder) : HttpMessageHandler
    {
        private readonly ConcurrentQueue<HttpRequestMessage> requisicoes = new();
        public IReadOnlyList<HttpRequestMessage> Requisicoes => requisicoes.ToArray();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            requisicoes.Enqueue(request);
            return await responder(request).WaitAsync(cancellationToken);
        }
    }

    private sealed class OrigemDaConexao(IPAddress? origem) : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.Use((contexto, proximo) =>
            {
                contexto.Connection.RemoteIpAddress = origem;
                return proximo(contexto);
            });
            next(app);
        };
    }

    private sealed class ConfiguracaoMutavel : ConfigurationProvider, IConfigurationSource
    {
        public IConfigurationProvider Build(IConfigurationBuilder builder) => this;

        public void Definir(string chave, string? valor)
        {
            Data[chave] = valor;
            OnReload();
        }
    }

    private sealed class Auditoria : ILoggerProvider
    {
        private readonly ConcurrentQueue<string> mensagens = new();
        public IReadOnlyList<string> Mensagens => mensagens.ToArray();

        public ILogger CreateLogger(string categoryName) => new Registro(categoryName, mensagens);

        public void Dispose()
        {
        }

        private sealed class Registro(string categoria, ConcurrentQueue<string> mensagens) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
                Func<TState, Exception?, string> formatter)
            {
                if (categoria == ConfiguracaoDaCliRemota.CategoriaDeAuditoria) mensagens.Enqueue(formatter(state, exception));
            }
        }
    }

    private sealed class LancadorQueConta : IInteractiveAgentProcessLauncher
    {
        private int chamadas;
        public int Chamadas => Volatile.Read(ref chamadas);

        public Task<InteractiveAgentProcess> StartAsync(AgentProcessRequest request, Func<string, string>? redactOutput = null,
            CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref chamadas);
            throw new AgentProcessStartException("O endpoint remoto não lança processos de agente.");
        }
    }
}
