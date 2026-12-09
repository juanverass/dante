using System.Buffers.Binary;
using System.Net.Sockets;
using System.Runtime.Versioning;
using Dante.Application.Supervisao;
using Dante.Cli.Supervisao;
using Dante.Infrastructure.Agentes.Sandbox;
using Dante.Worker.Supervisao;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using static Dante.Infrastructure.Supervisao.IdentidadeDoSocketLocal;

namespace Dante.Tests;

[SupportedOSPlatform("linux")]
public sealed class SocketDaSupervisaoTests
{
    [Fact]
    public void DesabilitadoPorPadraoNaoRegistraServico()
    {
        if (!OperatingSystem.IsLinux()) return;
        var servicos = new ServiceCollection();
        SocketDaSupervisao.Registrar(servicos, new ConfigurationBuilder().Build(), orquestracao: true);
        Assert.Empty(servicos);
    }

    [Fact]
    public async Task ClienteELifecycleUsamSocketPrivadoEEsperamRecuperacao()
    {
        if (!OperatingSystem.IsLinux()) return;
        using var pasta = new PastaTemporaria();
        var uid = UidAtual;
        var recuperou = false;
        var comandos = 0;
        using var worker = Servir(uid, pasta.Raiz, () => recuperou, (peer, pedido, _) =>
        {
            Assert.Equal(uid, peer);
            Assert.Equal(["estado", "E1"], pedido.Argumentos);
            comandos++;
            return Task.FromResult(new RespostaDaSupervisao(0, ProtocoloDaSupervisao.Dados("E1")));
        });
        using var prazo = new CancellationTokenSource(TimeSpan.FromSeconds(15));

        await worker.StartAsync(prazo.Token);
        Assert.Equal((uid, SocketUnix, ModoPrivadoArquivo), Inspecionar(pasta.Socket));
        using var segundo = Servir(uid, pasta.Raiz);
        await Assert.ThrowsAsync<IOException>(() => segundo.StartAsync(prazo.Token));
        var aguardando = await ClienteDaSupervisao.EnviarAsync(pasta.Canal, uid, ["estado", "E1"], prazo.Token);
        Assert.Equal(3, aguardando.Codigo);
        Assert.Equal(0, comandos);

        recuperou = true;
        var resposta = await ClienteDaSupervisao.EnviarAsync(pasta.Canal, uid, ["estado", "E1"], prazo.Token);
        Assert.Equal(0, resposta.Codigo);
        Assert.Equal("E1", resposta.Dados?.GetString());
        Assert.Equal(1, comandos);

        await worker.StopAsync(prazo.Token);
        worker.Dispose();
        using var reiniciado = Servir(uid, pasta.Raiz, () => false);
        await reiniciado.StartAsync(prazo.Token);
        Assert.Equal(3, (await ClienteDaSupervisao.EnviarAsync(pasta.Canal, uid, ["estado", "E1"], prazo.Token)).Codigo);
        await reiniciado.StopAsync(prazo.Token);
    }

    [Fact]
    public async Task RecusaPermissoesAbertasOuCaminhoSimbolicoSemSubstituirDestino()
    {
        if (!OperatingSystem.IsLinux()) return;
        using var pasta = new PastaTemporaria();
        var uid = UidAtual;
        Directory.CreateDirectory(pasta.Canal, UnixFileMode.UserRead | UnixFileMode.UserWrite |
            UnixFileMode.UserExecute | UnixFileMode.OtherExecute);
        File.SetUnixFileMode(pasta.Canal, (UnixFileMode)0x1c1);
        using var aberto = Servir(uid, pasta.Raiz);
        await Assert.ThrowsAsync<IOException>(() => aberto.StartAsync(CancellationToken.None));
        Directory.Delete(pasta.Canal);
        Directory.CreateSymbolicLink(pasta.Canal, pasta.Raiz);
        using var simbolico = Servir(uid, pasta.Raiz);
        await Assert.ThrowsAsync<IOException>(() => simbolico.StartAsync(CancellationToken.None));
        Assert.Equal(pasta.Raiz, new DirectoryInfo(pasta.Canal).LinkTarget);
    }

    [Theory]
    [InlineData(null, int.MaxValue)]
    [InlineData("""{"versao":1,"versao":1,"argumentos":["estado","E1"]}""", null)]
    [InlineData("""{"versao":1,"argumentos":["estado","E1"],"uid":0}""", null)]
    public async Task MensagemInvalidaNaoChegaAoDespacho(string? json, int? tamanho)
    {
        if (!OperatingSystem.IsLinux()) return;
        using var pasta = new PastaTemporaria();
        using var worker = Servir(UidAtual, pasta.Raiz, () => true,
            (_, _, _) => throw new Xunit.Sdk.XunitException("Mensagem inválida despachada."));
        using var prazo = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await worker.StartAsync(prazo.Token);

        using var cliente = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        await cliente.ConnectAsync(new UnixDomainSocketEndPoint(pasta.Socket), prazo.Token);
        using var fluxo = new NetworkStream(cliente);
        var bytes = System.Text.Encoding.UTF8.GetBytes(json ?? "");
        var cabecalho = new byte[4];
        BinaryPrimitives.WriteInt32BigEndian(cabecalho, tamanho ?? bytes.Length);
        await fluxo.WriteAsync(cabecalho, prazo.Token);
        await fluxo.WriteAsync(bytes, prazo.Token);
        var resposta = await ProtocoloDaSupervisao.LerAsync<RespostaDaSupervisao>(fluxo,
            ProtocoloDaSupervisao.MaximoResposta, prazo.Token);
        Assert.Equal(2, resposta.Codigo);
        // O atendimento continua depois de uma mensagem inválida e de um cliente que some no meio do quadro.
        using (var sumiu = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified))
        {
            await sumiu.ConnectAsync(new UnixDomainSocketEndPoint(pasta.Socket), prazo.Token);
            await sumiu.SendAsync(new byte[] { 0, 0 }, prazo.Token);
        }
        using var depois = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        await depois.ConnectAsync(new UnixDomainSocketEndPoint(pasta.Socket), prazo.Token);
        using var outro = new NetworkStream(depois);
        await outro.WriteAsync(cabecalho.Select(_ => (byte)0).ToArray(), prazo.Token);
        Assert.Equal(2, (await ProtocoloDaSupervisao.LerAsync<RespostaDaSupervisao>(outro,
            ProtocoloDaSupervisao.MaximoResposta, prazo.Token)).Codigo);
        await worker.StopAsync(prazo.Token);
    }

    [Fact]
    public async Task ValidaUidRealDoPeerAntesDeAtender()
    {
        if (!OperatingSystem.IsLinux()) return;
        using var pasta = new PastaTemporaria();
        using var servidor = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        var caminho = Path.Combine(pasta.Raiz, "peer.sock");
        servidor.Bind(new UnixDomainSocketEndPoint(caminho));
        servidor.Listen(1);
        using var cliente = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        await cliente.ConnectAsync(new UnixDomainSocketEndPoint(caminho), CancellationToken.None);
        using var peer = await servidor.AcceptAsync(CancellationToken.None);
        Assert.True(SocketDaSupervisao.AutorizarPeer(peer, UidAtual));
        Assert.False(SocketDaSupervisao.AutorizarPeer(peer, UidAtual + 1));
    }

    // Uma falha interna do comando não se confunde com mensagem inválida (2) nem derruba o atendimento.
    [Fact]
    public async Task FalhaInternaDoComandoNaoEncerraOAtendimento()
    {
        if (!OperatingSystem.IsLinux()) return;
        using var pasta = new PastaTemporaria();
        var falhar = true;
        using var worker = Servir(UidAtual, pasta.Raiz, () => true, (_, _, _) => falhar
            ? throw new System.Text.Json.JsonException("interno") : Task.FromResult(new RespostaDaSupervisao(0)));
        using var prazo = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await worker.StartAsync(prazo.Token);
        var falha = await ClienteDaSupervisao.EnviarAsync(pasta.Canal, UidAtual, ["execucoes"], prazo.Token);
        Assert.Equal(3, falha.Codigo);
        Assert.DoesNotContain("interno", falha.Erro);
        falhar = false;
        Assert.Equal(0, (await ClienteDaSupervisao.EnviarAsync(pasta.Canal, UidAtual, ["execucoes"], prazo.Token)).Codigo);
        await worker.StopAsync(prazo.Token);
    }

    [Theory]
    [InlineData(false, true, 0)]
    [InlineData(true, false, 0)]
    [InlineData(true, true, 1)]
    [InlineData(true, true, null)]
    public void HabilitadaExigeOrquestracaoContencaoEOUidDoWorker(bool orquestracao, bool contencao, int? desvioDoUid)
    {
        if (!OperatingSystem.IsLinux()) return;
        var configuracao = Configuracao(desvioDoUid is { } desvio ? UidAtual + (uint)desvio : null);
        Assert.Throws<InvalidOperationException>(() =>
            SocketDaSupervisao.Registrar(new ServiceCollection(), configuracao, orquestracao, contencao));
    }

    [Fact]
    public void HabilitadaRegistraUmUnicoServicoSemDependerDoTelegram()
    {
        if (!OperatingSystem.IsLinux() || UidAtual == 0) return;
        var servicos = new ServiceCollection();
        SocketDaSupervisao.Registrar(servicos, Configuracao(UidAtual), orquestracao: true, contencaoEstrita: true);
        Assert.Single(servicos, s => s.ServiceType == typeof(Microsoft.Extensions.Hosting.IHostedService));
        Assert.DoesNotContain(servicos, s => s.ServiceType.FullName!.Contains("Telegram", StringComparison.Ordinal));
    }

    // Os dois papéis confinados, com a montagem real do sandbox de SO (a mesma UID do Worker): o socket não existe lá
    // dentro e, mesmo montado por engano nas raízes da sessão, o peer é recusado sem chegar ao despacho.
    [SandboxDeSoTheory]
    [InlineData((int)ModoDoSandbox.Escrita)]
    [InlineData((int)ModoDoSandbox.Leitura)]
    public async Task PapeisConfinadosNaoAlcancamOSocket(int modo)
    {
        using var pasta = new PastaTemporaria();
        var despachos = 0;
        using var worker = Servir(UidAtual, pasta.Raiz, () => true, (_, _, _) =>
        {
            despachos++;
            return Task.FromResult(new RespostaDaSupervisao(0));
        });
        using var prazo = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await worker.StartAsync(prazo.Token);
        var estado = Directory.CreateDirectory(Path.Combine(pasta.Raiz, "estado")).FullName;
        var trabalho = Directory.CreateDirectory(Path.Combine(pasta.Raiz, "trabalho")).FullName;
        Directory.CreateDirectory(Path.Combine(estado, "home"));
        Directory.CreateDirectory(Path.Combine(estado, "etc"));
        foreach (var arquivo in new[] { "passwd", "group", "hosts", "nsswitch.conf" })
            File.WriteAllText(Path.Combine(estado, "etc", arquivo), "");

        Assert.Equal("ausente", await NoSandboxAsync([]));
        Assert.Equal("recusado", await NoSandboxAsync([pasta.Canal]));
        Assert.Equal(0, despachos);
        // O mesmo cliente, fora do sandbox, é atendido: a recusa acima vem do confinamento.
        Assert.Equal("atendido", await RodarAsync("/usr/bin/python3", ["-I", "-c", Sonda, pasta.Socket]));
        Assert.Equal(1, despachos);
        await worker.StopAsync(prazo.Token);

        async Task<string> NoSandboxAsync(string[] raizes) => await RodarAsync("/usr/bin/bwrap", MontagemDoBubblewrap.Argumentos(
            new PlanoDoSandbox(Path.GetFullPath(new FileInfo("/usr/bin/python3").ResolveLinkTarget(true)?.FullName ?? "/usr/bin/python3"),
                "sonda", (ModoDoSandbox)modo, trabalho, raizes, [], estado, false, null, null), ["-I", "-c", Sonda, pasta.Socket]));

        async Task<string> RodarAsync(string comando, IEnumerable<string> argumentos)
        {
            var inicio = new System.Diagnostics.ProcessStartInfo(comando, argumentos)
            {
                RedirectStandardOutput = true, RedirectStandardError = true
            };
            using var processo = System.Diagnostics.Process.Start(inicio)!;
            var erro = processo.StandardError.ReadToEndAsync(prazo.Token);
            var saida = (await processo.StandardOutput.ReadToEndAsync(prazo.Token)).Trim();
            await processo.WaitForExitAsync(prazo.Token);
            return saida.Length > 0 ? saida : "erro: " + await erro;
        }
    }

    private const string Sonda = """
        import socket, struct, sys
        s = socket.socket(socket.AF_UNIX); s.settimeout(10)
        try: s.connect(sys.argv[1])
        except FileNotFoundError: print("ausente"); sys.exit()
        p = b'{"versao":1,"argumentos":["execucoes"]}'
        try:
            s.sendall(struct.pack(">i", len(p)) + p); r = s.recv(4)
        except (BrokenPipeError, ConnectionResetError): r = b""
        print("atendido" if r else "recusado")
        """;

    private static IConfiguration Configuracao(uint? uid) => new ConfigurationBuilder().AddInMemoryCollection(
        new Dictionary<string, string?>
        {
            ["CliSupervisionada:Habilitada"] = "true", ["CliSupervisionada:UidDoOperador"] = uid?.ToString()
        }).Build();

    [SupportedOSPlatform("linux")]
    private static SocketDaSupervisao Servir(uint uid, string pasta, Func<bool>? recuperado = null,
        Func<uint, PedidoDaSupervisao, CancellationToken, Task<RespostaDaSupervisao>>? atender = null) =>
        new(uid, pasta, recuperado ?? (() => false), atender ?? ((_, _, _) => Task.FromResult(new RespostaDaSupervisao(0))),
            NullLogger<SocketDaSupervisao>.Instance);

    [SupportedOSPlatform("linux")]
    private sealed class PastaTemporaria : IDisposable
    {
        public string Raiz { get; } = Directory.CreateTempSubdirectory("dante-sup-").FullName;
        public string Canal => Path.Combine(Raiz, Subdiretorio);
        public string Socket => Path.Combine(Canal, NomeDoSocket);
        public void Dispose() => Directory.Delete(Raiz, recursive: true);
    }
}
