using System.Collections.Concurrent;
using System.Net.Sockets;
using System.Runtime.Versioning;
using System.Text.Json;
using Dante.Application.Execucoes;
using Dante.Application.Supervisao;
using Dante.Cli.Painel;
using Dante.Cli.Supervisao;
using Dante.Domain.Execucoes;
using Dante.Worker.Execucoes;
using Dante.Worker.Supervisao;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using static Dante.Infrastructure.Supervisao.IdentidadeDoSocketLocal;

namespace Dante.Tests;

// #410 (AD-135): "eventos" pelo socket da supervisão. Quadros com cursor, sinal de vida, reconexão pelo cursor, recusa sem
// banco e o cliente que não lê sendo desconectado sem afetar o atendimento dos demais.
[SupportedOSPlatform("linux")]
public sealed class EventosAoVivoSocketTests
{
    private static readonly TimeSpan Prazo = TimeSpan.FromSeconds(20);

    [Fact]
    public async Task QuadrosTrazemOCursorEReconectarContinuaDeleSoComODono()
    {
        if (!OperatingSystem.IsLinux()) return;
        using var pasta = new Pasta();
        var leitor = new LeitorFalso();
        var sinal = new SinalDaFila();
        using var worker = Servir(pasta, Transmissao(leitor, sinal));
        using var prazo = new CancellationTokenSource(Prazo);
        await worker.StartAsync(prazo.Token);

        // Sem cursor: começa do agora, e o primeiro quadro (vazio) já diz o cursor e que a conexão vive.
        leitor.Inicio = 40;
        var quadros = new ConcurrentQueue<JsonElement>();
        using var primeira = CancellationTokenSource.CreateLinkedTokenSource(prazo.Token);
        var conexao = Acompanhar(pasta, [], quadros, primeira.Token);
        await Esperar(() => quadros.Count == 1);
        Assert.Equal(40, Cursor(quadros.Single()));
        Assert.Empty(Eventos(quadros.Single()));

        leitor.Publicar(41, 42);
        sinal.Sinalizar();
        await Esperar(() => quadros.Any(q => Eventos(q).Count > 0));
        var comEventos = quadros.Single(q => Eventos(q).Count > 0);
        Assert.Equal([41L, 42], Eventos(comEventos).Select(e => e.GetProperty("sequencia").GetInt64()));
        Assert.Equal("ExecucaoTransitou", Eventos(comEventos)[0].GetProperty("tipo").GetString());
        Assert.Equal(42, Cursor(comEventos));
        await primeira.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => conexao);

        // Reconecta com o último cursor: nada se repete, e o que chegou enquanto estava fora vem.
        leitor.Publicar(43);
        var depois = new ConcurrentQueue<JsonElement>();
        using var segunda = CancellationTokenSource.CreateLinkedTokenSource(prazo.Token);
        var outra = Acompanhar(pasta, ["42"], depois, segunda.Token);
        await Esperar(() => depois.Any(q => Eventos(q).Count > 0));
        Assert.Equal([43L], depois.SelectMany(Eventos).Select(e => e.GetProperty("sequencia").GetInt64()));
        Assert.All(leitor.Donos, d => Assert.Equal(("cli-local", (long)UidAtual), (d.Canal, d.IdDoUsuario)));
        await segunda.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => outra);
        await worker.StopAsync(prazo.Token);
    }

    // Sem evento nem sinal da fila, o Worker ainda manda o quadro vazio a cada batimento, com o mesmo cursor: é o sinal de vida
    // que mantém o cliente dentro do prazo de silêncio. O primeiro quadro é incondicional; aqui importam os seguintes.
    [Fact]
    public async Task SemEventosNemSinaisOBatimentoMandaQuadrosVaziosComOMesmoCursor()
    {
        if (!OperatingSystem.IsLinux()) return;
        using var pasta = new Pasta();
        var leitor = new LeitorFalso { Inicio = 17 };
        var transmissao = new TransmissaoDeEventos(new ServiceCollection()
            .AddScoped<IEventosAoVivoAppService>(_ => leitor).BuildServiceProvider()
            .GetRequiredService<IServiceScopeFactory>(), new SinalDaFila())
        {
            Intervalo = TimeSpan.FromMilliseconds(20),
            Batimento = TimeSpan.FromMilliseconds(150)
        };
        using var worker = Servir(pasta, transmissao);
        using var prazo = new CancellationTokenSource(Prazo);
        await worker.StartAsync(prazo.Token);

        using var aberta = CancellationTokenSource.CreateLinkedTokenSource(prazo.Token);
        var quadros = new ConcurrentQueue<(JsonElement Quadro, long Em)>();
        var conexao = ClienteDaSupervisao.AcompanharAsync(pasta.Canal, UidAtual, [], (quadro, _) =>
        {
            quadros.Enqueue((quadro.Clone(), Environment.TickCount64));
            return Task.CompletedTask;
        }, Prazo, aberta.Token);
        await Esperar(() => quadros.Count >= 3);

        var recebidos = quadros.ToArray();
        Assert.All(recebidos, q => Assert.Equal(17, Cursor(q.Quadro)));
        Assert.All(recebidos, q => Assert.Empty(Eventos(q.Quadro)));
        // Entre leituras a cada 20 ms, só o batimento decide quando escrever: os quadros não saem a cada volta.
        Assert.True(recebidos[2].Em - recebidos[1].Em >= 100, $"batimentos a {recebidos[2].Em - recebidos[1].Em} ms");
        Assert.True(leitor.Donos.Count > recebidos.Length, "o leitor deveria ter sido consultado mais vezes que os quadros");
        await aberta.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => conexao);
        await worker.StopAsync(prazo.Token);
    }

    // O socket segue aberto, mas o Worker para de mandar quadros: o prazo de silêncio do cliente interrompe a leitura sem
    // depender do cancelamento externo, e o painel sai do modo ao vivo (volta à consulta periódica).
    [Fact]
    public async Task SilencioAlemDoPrazoComOSocketAbertoDerrubaOAcompanhamentoEOPainelSaiDoAoVivo()
    {
        if (!OperatingSystem.IsLinux()) return;
        using var pasta = new Pasta();
        var quadrosEnviados = 0;
        using var worker = new SocketDaSupervisao(UidAtual, pasta.Raiz, () => true,
            (_, _, _) => Task.FromResult(new RespostaDaSupervisao(0, ProtocoloDaSupervisao.Dados("ok"))),
            NullLogger<SocketDaSupervisao>.Instance,
            async (_, _, escrever, token) =>
            {
                // Um quadro válido e depois nada: a conexão fica aberta até o cliente desistir ou o Worker parar.
                await escrever(new RespostaDaSupervisao(0, ProtocoloDaSupervisao.Dados(new { cursor = 9, eventos = Array.Empty<object>() })),
                    token);
                Interlocked.Increment(ref quadrosEnviados);
                await Task.Delay(Timeout.Infinite, token);
                return null;
            });
        using var prazo = new CancellationTokenSource(Prazo);
        await worker.StartAsync(prazo.Token);
        var silencio = TimeSpan.FromMilliseconds(400);

        // Direto pelo cliente: o primeiro quadro chega, e o silêncio vira IOException com o token externo intacto.
        using var externo = CancellationTokenSource.CreateLinkedTokenSource(prazo.Token);
        var recebidos = 0;
        var relogio = System.Diagnostics.Stopwatch.StartNew();
        var erro = await Assert.ThrowsAsync<IOException>(() => ClienteDaSupervisao.AcompanharAsync(pasta.Canal, UidAtual, [],
            (_, _) =>
            {
                Interlocked.Increment(ref recebidos);
                return Task.CompletedTask;
            }, silencio, externo.Token));
        Assert.Contains("silêncio", erro.Message);
        Assert.Equal(1, recebidos);
        Assert.False(externo.IsCancellationRequested);
        Assert.True(relogio.Elapsed >= silencio, $"caiu em {relogio.Elapsed}");

        // Pelo painel: entra ao vivo com o quadro e sai quando o silêncio passa do prazo, sem cancelar nada de fora.
        var tentativas = 0;
        var painel = new EventosDoPainel((args, receber, token) =>
        {
            Interlocked.Increment(ref tentativas);
            return ClienteDaSupervisao.AcompanharAsync(pasta.Canal, UidAtual, args, receber, silencio, token);
        }, esperaParaReconectar: TimeSpan.FromMinutes(5));
        using var doPainel = CancellationTokenSource.CreateLinkedTokenSource(prazo.Token);
        var execucao = painel.ExecutarAsync(doPainel.Token);
        await Esperar(() => painel.AoVivo);
        Assert.Equal(9, painel.Cursor);
        await Esperar(() => !painel.AoVivo);
        Assert.False(doPainel.IsCancellationRequested);
        Assert.False(execucao.IsCompleted);
        Assert.Equal(1, Volatile.Read(ref tentativas));
        Assert.Equal(2, Volatile.Read(ref quadrosEnviados));
        await doPainel.CancelAsync();
        await execucao;
        await worker.StopAsync(prazo.Token);
    }

    // Sem banco não há transmissão: a conexão recebe a recusa e fecha, sem alternativa silenciosa.
    [Fact]
    public async Task SemBancoRecusaEFecha()
    {
        if (!OperatingSystem.IsLinux()) return;
        using var pasta = new Pasta();
        var leitor = new LeitorFalso { Falha = new InvalidOperationException("Host=segredo") };
        using var worker = Servir(pasta, Transmissao(leitor, new SinalDaFila()));
        using var prazo = new CancellationTokenSource(Prazo);
        await worker.StartAsync(prazo.Token);
        var final = await ClienteDaSupervisao.AcompanharAsync(pasta.Canal, UidAtual, ["7"], (_, _) => Task.CompletedTask,
            Prazo, prazo.Token);
        Assert.Equal((3, TransmissaoDeEventos.Indisponivel), (final.Codigo, final.Erro));
        var invalido = await ClienteDaSupervisao.AcompanharAsync(pasta.Canal, UidAtual, ["-1"], (_, _) => Task.CompletedTask,
            Prazo, prazo.Token);
        Assert.Equal((2, "Cursor de eventos inválido."), (invalido.Codigo, invalido.Erro));
        await worker.StopAsync(prazo.Token);
    }

    // Quem conecta e não lê: o quadro não cabe no prazo, a conexão é fechada, e o Worker segue atendendo os comandos e
    // aceitando acompanhamentos novos.
    [Fact]
    public async Task ClienteLentoEDesconectadoSemAfetarOWorker()
    {
        if (!OperatingSystem.IsLinux()) return;
        using var pasta = new Pasta();
        var encerrados = 0;
        var grande = ProtocoloDaSupervisao.Dados(new { cursor = 1, eventos = new[] { new string('x', 200 * 1024) } });
        using var worker = new SocketDaSupervisao(UidAtual, pasta.Raiz, () => true,
            (_, _, _) => Task.FromResult(new RespostaDaSupervisao(0, ProtocoloDaSupervisao.Dados("ok"))),
            NullLogger<SocketDaSupervisao>.Instance,
            async (_, _, escrever, token) =>
            {
                try
                {
                    while (true) await escrever(new RespostaDaSupervisao(0, grande), token);
                }
                finally
                {
                    Interlocked.Increment(ref encerrados);
                }
            },
            TimeSpan.FromMilliseconds(300));
        using var prazo = new CancellationTokenSource(Prazo);
        await worker.StartAsync(prazo.Token);

        using var parado = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        parado.ReceiveBufferSize = 4096;
        await parado.ConnectAsync(new UnixDomainSocketEndPoint(pasta.Socket), prazo.Token);
        await using (var canal = new NetworkStream(parado, ownsSocket: false))
            await ProtocoloDaSupervisao.EscreverAsync(canal, new PedidoDaSupervisao(ProtocoloDaSupervisao.Versao, ["eventos"]),
                ProtocoloDaSupervisao.MaximoPedido, prazo.Token);
        await Esperar(() => Volatile.Read(ref encerrados) == 1);

        Assert.False(worker.ExecuteTask!.IsCompleted);
        Assert.Equal(0, (await ClienteDaSupervisao.EnviarAsync(pasta.Canal, UidAtual, ["execucoes"], prazo.Token)).Codigo);
        // A vaga de acompanhamento voltou: os quatro seguintes entram (e também são desconectados por não lerem).
        var lentos = new List<Socket>();
        try
        {
            for (var i = 0; i < SocketDaSupervisao.MaximoDeAcompanhamentos; i++)
            {
                var lento = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
                lentos.Add(lento);
                await lento.ConnectAsync(new UnixDomainSocketEndPoint(pasta.Socket), prazo.Token);
                await using var canal = new NetworkStream(lento, ownsSocket: false);
                await ProtocoloDaSupervisao.EscreverAsync(canal, new PedidoDaSupervisao(ProtocoloDaSupervisao.Versao, ["eventos"]),
                    ProtocoloDaSupervisao.MaximoPedido, prazo.Token);
            }
            await Esperar(() => Volatile.Read(ref encerrados) == 1 + SocketDaSupervisao.MaximoDeAcompanhamentos);
        }
        finally
        {
            foreach (var lento in lentos) lento.Dispose();
        }
        await worker.StopAsync(prazo.Token);
    }

    // Acima do limite, o acompanhamento é recusado na hora; os comandos comuns continuam com vaga.
    [Fact]
    public async Task AcompanhamentosAcimaDoLimiteSaoRecusados()
    {
        if (!OperatingSystem.IsLinux()) return;
        using var pasta = new Pasta();
        var leitor = new LeitorFalso();
        using var worker = Servir(pasta, Transmissao(leitor, new SinalDaFila()));
        using var prazo = new CancellationTokenSource(Prazo);
        await worker.StartAsync(prazo.Token);
        using var abertos = CancellationTokenSource.CreateLinkedTokenSource(prazo.Token);
        var quadros = new ConcurrentQueue<JsonElement>();
        var conexoes = Enumerable.Range(0, SocketDaSupervisao.MaximoDeAcompanhamentos)
            .Select(_ => Acompanhar(pasta, [], quadros, abertos.Token)).ToArray();
        await Esperar(() => quadros.Count >= SocketDaSupervisao.MaximoDeAcompanhamentos);

        var recusa = await ClienteDaSupervisao.AcompanharAsync(pasta.Canal, UidAtual, [], (_, _) => Task.CompletedTask,
            Prazo, prazo.Token);
        Assert.Equal((3, SocketDaSupervisao.AcompanhamentosEsgotados), (recusa.Codigo, recusa.Erro));
        Assert.Equal(0, (await ClienteDaSupervisao.EnviarAsync(pasta.Canal, UidAtual, ["execucoes"], prazo.Token)).Codigo);
        await abertos.CancelAsync();
        foreach (var conexao in conexoes) await Assert.ThrowsAnyAsync<OperationCanceledException>(() => conexao);
        await worker.StopAsync(prazo.Token);
    }

    private static Task<RespostaDaSupervisao> Acompanhar(Pasta pasta, string[] args, ConcurrentQueue<JsonElement> quadros,
        CancellationToken token) => ClienteDaSupervisao.AcompanharAsync(pasta.Canal, UidAtual, args, (quadro, _) =>
    {
        quadros.Enqueue(quadro.Clone());
        return Task.CompletedTask;
    }, Prazo, token);

    private static TransmissaoDeEventos Transmissao(LeitorFalso leitor, SinalDaFila sinal) =>
        new(new ServiceCollection().AddScoped<IEventosAoVivoAppService>(_ => leitor).BuildServiceProvider()
            .GetRequiredService<IServiceScopeFactory>(), sinal)
        {
            Intervalo = TimeSpan.FromSeconds(30)
        };

    private static SocketDaSupervisao Servir(Pasta pasta, TransmissaoDeEventos transmissao) =>
        new(UidAtual, pasta.Raiz, () => true,
            (_, _, _) => Task.FromResult(new RespostaDaSupervisao(0, ProtocoloDaSupervisao.Dados("ok"))),
            NullLogger<SocketDaSupervisao>.Instance, transmissao.TransmitirAsync);

    private static long Cursor(JsonElement quadro) => quadro.GetProperty("cursor").GetInt64();
    private static IReadOnlyList<JsonElement> Eventos(JsonElement quadro) => quadro.GetProperty("eventos").EnumerateArray().ToArray();

    private static async Task Esperar(Func<bool> condicao)
    {
        using var prazo = new CancellationTokenSource(Prazo);
        while (!condicao()) await Task.Delay(10, prazo.Token);
    }

    private sealed class LeitorFalso : IEventosAoVivoAppService
    {
        private readonly List<long> publicados = [];
        public long Inicio { get; set; }
        public Exception? Falha { get; init; }
        public ConcurrentBag<ProprietarioDaExecucao> Donos { get; } = [];

        public void Publicar(params long[] sequencias)
        {
            lock (publicados) publicados.AddRange(sequencias);
        }

        public Task<CursorDeEventos> InicioAsync(CancellationToken cancellationToken = default) =>
            Falha is null ? Task.FromResult(new CursorDeEventos(Inicio)) : Task.FromException<CursorDeEventos>(Falha);

        public Task<LoteDeEventosAoVivoDto> LerAsync(ProprietarioDaExecucao proprietario, CursorDeEventos cursor,
            CancellationToken cancellationToken = default)
        {
            if (Falha is not null) return Task.FromException<LoteDeEventosAoVivoDto>(Falha);
            Donos.Add(proprietario);
            long[] novos;
            lock (publicados) novos = publicados.Where(s => s > cursor.Sequencia).Order().ToArray();
            var eventos = novos.Select(s => new EventoAoVivoDto
            {
                Sequencia = s, Tipo = TipoDeEventoDeOrquestracao.ExecucaoTransitou, Execucao = "E1", OcorridoEm = DateTimeOffset.UnixEpoch
            }).ToArray();
            return Task.FromResult(new LoteDeEventosAoVivoDto(eventos, new(novos.Length == 0 ? cursor.Sequencia : novos[^1]), false));
        }
    }

    private sealed class Pasta : IDisposable
    {
        public string Raiz { get; } = Directory.CreateTempSubdirectory("dante-sup-").FullName;
        public string Canal => Path.Combine(Raiz, Subdiretorio);
        public string Socket => Path.Combine(Canal, NomeDoSocket);
        public void Dispose() => Directory.Delete(Raiz, recursive: true);
    }
}
