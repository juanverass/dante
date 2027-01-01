using System.Diagnostics;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Dante.Application.Agentes;
using Dante.Application.Contextos;
using Dante.Application.Execucoes;
using Dante.Domain.Agentes;
using Dante.Infrastructure.Agentes;
using Dante.Infrastructure.Agentes.Sandbox;
using Dante.Worker.Brain;
using Dante.Worker.Coordenacao;
using Dante.Worker.Execucoes;
using Dante.Domain.Execucoes;
using Dante.Worker.Planilhas;
using Dante.Worker.Sessions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Dante.Tests;

// #401 (AD-105): ferramentas do D.A.N.T.E. numa sessão em leitura isolada. Regras que não dependem de bubblewrap nem de
// systemd; a evidência com o sandbox real está em FerramentasNoSandboxRealTests (DANTE_TEST_OS_SANDBOX=1).
[System.Runtime.Versioning.SupportedOSPlatform("linux")]
public sealed class FerramentasNoSandboxTests : IDisposable
{
    private const string Hash = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";
    private readonly string raiz = Path.Combine(Path.GetTempPath(), "dfs-" + Guid.NewGuid().ToString("N")[..8]);

    public FerramentasNoSandboxTests() => Directory.CreateDirectory(raiz);

    public void Dispose() => EstadoDoSandbox.RemoverSemSeguirLinks(raiz);

    // ---- ponte por sessão no host: um processo servidor por conexão, e o host só copia bytes

    [Fact]
    public async Task PonteAbreUmProcessoServidorPorConexaoSoDoDonoEEncerrarMataOProcesso()
    {
        var ponte = PonteDeFerramentas.Iniciar(raiz, [new CanalDeFerramentaDoSandbox("dante_brain", Eco)], SemBubblewrap);
        var socket = Path.Combine(raiz, "0.sock");
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(socket));
        Assert.Empty(ponte.ProcessosDosServidores);

        using var cliente = await ConectarAsync(socket);
        await using var fluxo = new NetworkStream(cliente);
        Assert.Equal("ping", await EcoAsync(fluxo, "ping"));
        // Uma conexão por canal: depois da primeira, o socket não existe mais e ninguém mais conecta.
        Assert.False(File.Exists(socket));
        await Assert.ThrowsAnyAsync<SocketException>(() => ConectarAsync(socket));
        Assert.Equal(1, ponte.Conexoes);
        var pid = Assert.Single(ponte.ProcessosDosServidores);
        Assert.True(Directory.Exists($"/proc/{pid}"));

        await ponte.DisposeAsync();
        Assert.False(Vivo(pid));
        Assert.Equal(0, await fluxo.ReadAsync(new byte[1]).AsTask().WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Empty(Directory.EnumerateFileSystemEntries(raiz));
    }

    [Fact]
    public async Task PonteSemConexaoNaoAbreProcessoEServidorQueSaiNaoDerrubaOsOutros()
    {
        var ponte = PonteDeFerramentas.Iniciar(raiz,
        [
            new CanalDeFerramentaDoSandbox("dante_planilhas", new ServidorDeFerramentaDoSandbox("/usr/bin/sh", ["-c", "exit 3"])),
            new CanalDeFerramentaDoSandbox("dante_brain", Eco)
        ], SemBubblewrap);
        using (var falho = await ConectarAsync(Path.Combine(raiz, "0.sock")))
        await using (var fluxoFalho = new NetworkStream(falho))
            Assert.Equal(0, await fluxoFalho.ReadAsync(new byte[1]).AsTask().WaitAsync(TimeSpan.FromSeconds(10)));
        using (var cliente = await ConectarAsync(Path.Combine(raiz, "1.sock")))
        await using (var fluxo = new NetworkStream(cliente))
            Assert.Equal("ola", await EcoAsync(fluxo, "ola"));
        await ponte.DisposeAsync();
        Assert.All(ponte.ProcessosDosServidores, pid => Assert.False(Vivo(pid)));

        var abertos = 0;
        var semUso = PonteDeFerramentas.Iniciar(raiz, [new CanalDeFerramentaDoSandbox("dante_brain", Eco)],
            servidor => { abertos++; return SemBubblewrap(servidor); });
        Assert.True(File.Exists(Path.Combine(raiz, "0.sock")));
        await semUso.DisposeAsync();
        Assert.Empty(Directory.EnumerateFileSystemEntries(raiz));
        Assert.Equal(0, semUso.Conexoes);
        Assert.Equal(0, abertos);
    }

    [Fact]
    public void ComandoDoSandboxSoTemCaminhosFixosEOLancadorUsaOPythonConferido()
    {
        var (comando, argumentos) = PonteDeFerramentas.Comando(1);
        Assert.Equal("/usr/bin/bash", comando);
        Assert.Equal(["/opt/dante/ponte/mcp.sh", "/run/dante-mcp/1.sock"], argumentos);
        Assert.Throws<ArgumentOutOfRangeException>(() => PonteDeFerramentas.Comando(-1));
        // O lançador roda o Python configurado (o mesmo que o host conferiu), nunca um caminho fixo diferente.
        Assert.Equal("exec /usr/bin/env -i /usr/local/bin/python3.12 -I -B /opt/dante/ponte/mcp.py \"$1\"\n",
            PonteDeFerramentas.ScriptDoLancador("/usr/local/bin/python3.12"));
        foreach (var invalido in new[] { "/opt/python3", "/usr/bin/python3 -c x", "/usr/bin/py'thon", "/usr/bin/$(id)" })
            Assert.Throws<AgentProcessStartException>(() => PonteDeFerramentas.ScriptDoLancador(invalido));
    }

    // O repassador que roda dentro do sandbox, aqui fora dele: só copia bytes entre stdio e o socket. Com a entrada
    // fechada, ainda entrega o que o servidor responde; com a entrada aberta, termina quando a ponte encerra.
    [Fact]
    public async Task RepassadorCopiaStdioParaOSocketETerminaQuandoAPonteEncerra()
    {
        if (!File.Exists("/usr/bin/python3")) return; // o repassador e a ponte de egress exigem o python3 do host
        var script = Path.Combine(raiz, "mcp.py");
        File.WriteAllText(script, PonteDeFerramentas.Script);
        var mcp = Path.Combine(raiz, "mcp");
        Directory.CreateDirectory(mcp);
        var ponte = PonteDeFerramentas.Iniciar(mcp, [new CanalDeFerramentaDoSandbox("dante_brain", Eco),
            new CanalDeFerramentaDoSandbox("dante_planilhas", Eco)], SemBubblewrap);
        var pedido = """{"jsonrpc":"2.0","id":1,"method":"initialize"}""";
        using (var fechado = Repassador(script, Path.Combine(mcp, "1.sock")))
        {
            await fechado.StandardInput.WriteLineAsync(pedido);
            fechado.StandardInput.Close();
            Assert.Equal(pedido, await fechado.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(10)));
            await fechado.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
        }
        using var processo = Repassador(script, Path.Combine(mcp, "0.sock"));
        try
        {
            await processo.StandardInput.WriteLineAsync(pedido);
            await processo.StandardInput.FlushAsync();
            Assert.Equal(pedido, await processo.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(10)));
            await ponte.DisposeAsync();
            await processo.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
        }
        finally
        {
            if (!processo.HasExited) processo.Kill(true);
        }
    }

    // ---- montagem e lançamento

    [Fact]
    public void MontagemIsoladaTemSoODiretorioProprioEOsSocketsDaSessao()
    {
        var a = MontagemDoBubblewrap.Argumentos(new PlanoDoSandbox("/h/claude", "claude", ModoDoSandbox.LeituraIsolada,
            "/trabalho", [], [], "/e/id", true, null, null, ComFerramentas: true), ["--print"]).ToList();

        Assert.Contains(("--bind", "/e/id/trabalho", "/trabalho"), Pares(a));
        Assert.Contains(("--ro-bind", "/e/id/mcp", "/run/dante-mcp"), Pares(a));
        Assert.Contains(("--ro-bind", "/e/id/ponte", "/opt/dante/ponte"), Pares(a));
        // Graváveis: só o HOME e o diretório próprio da sessão; nenhuma raiz, Git, cache ou banco do host.
        Assert.Equal(["/home/agente", "/trabalho"], Pares(a).Where(p => p.Opcao == "--bind").Select(p => p.Destino).Order());
        Assert.DoesNotContain(a, argumento => argumento.EndsWith("/.git", StringComparison.Ordinal) || argumento == "/run/pg" ||
            argumento.Contains(".nuget", StringComparison.Ordinal));
        Assert.Equal("/trabalho", a[a.IndexOf("--chdir") + 1]);
        var remontagem = a.IndexOf("--remount-ro");
        Assert.True(Indice(a, "/run/dante-mcp") < remontagem && Indice(a, "/trabalho") < remontagem);

        // Sem ferramentas concedidas, nada de /run/dante-mcp; sem rede e sem ferramentas, nem o repassador.
        var semNada = MontagemDoBubblewrap.Argumentos(new PlanoDoSandbox("/h/claude", "claude", ModoDoSandbox.LeituraIsolada,
            "/trabalho", [], [], "/e/id", false, null, null), []);
        Assert.DoesNotContain("/run/dante-mcp", semNada);
        Assert.DoesNotContain("/opt/dante/ponte", semNada);
        // A escrita continua sem ferramentas.
        Assert.DoesNotContain("/run/dante-mcp", MontagemDoBubblewrap.Argumentos(new PlanoDoSandbox("/h/claude", "claude",
            ModoDoSandbox.Escrita, "/w/principal/E1", [], [], "/e/id", true, null, null), []));
        // Leitura isolada nunca monta repositório, mesmo se o plano trouxer um.
        Assert.Throws<AgentProcessStartException>(() => MontagemDoBubblewrap.Argumentos(new PlanoDoSandbox("/h/claude", "claude",
            ModoDoSandbox.LeituraIsolada, "/w/principal/E1", [], [], "/e/id", false, null, null), []));
        Assert.Throws<AgentProcessStartException>(() => MontagemDoBubblewrap.Argumentos(new PlanoDoSandbox("/h/claude", "claude",
            ModoDoSandbox.LeituraIsolada, "/trabalho", ["/w/vinculado"], [], "/e/id", false, null, null), []));
    }

    // O processo que interpreta o MCP roda num segundo sandbox: sem rede, sem ambiente do Worker, sem home nem /run, com
    // só os diretórios do runtime e da aplicação (configuração oculta) e o pipe da sessão.
    [Fact]
    public void MontagemDoServidorTemSoORuntimeAAplicacaoSemConfiguracaoEOPipeDaSessao()
    {
        var servidor = new ServidorDeFerramentaDoSandbox("/h/.dotnet/dotnet", ["/h/app/Dante.Worker.dll", "--mcp-brain", "--pipe", "dante-brain-x"])
        {
            Ambiente = new Dictionary<string, string> { ["DANTE_COORDENACAO_TOKEN"] = "token-401" },
            Diretorios = ["/h/.dotnet", "/h/app"], Ocultos = ["/h/app/appsettings.json"],
            Sockets = [new SocketDaSessao("/tmp/CoreFxPipe_dante-brain-x", "/tmp/CoreFxPipe_dante-brain-x")]
        };
        var a = MontagemDoServidorDeFerramenta.Argumentos(servidor).ToList();
        Assert.Contains("--unshare-all", a);
        Assert.Contains("--disable-userns", a);
        Assert.DoesNotContain("--share-net", a);
        Assert.DoesNotContain(Pares(a), p => p.Opcao == "--bind");
        Assert.Equal([("--ro-bind", "/usr", "/usr"), ("--ro-bind", "/h/.dotnet", "/h/.dotnet"), ("--ro-bind", "/h/app", "/h/app"),
                ("--ro-bind", "/dev/null", "/h/app/appsettings.json"),
                ("--ro-bind", "/tmp/CoreFxPipe_dante-brain-x", "/tmp/CoreFxPipe_dante-brain-x")],
            Pares(a).Where(p => p.Opcao == "--ro-bind"));
        Assert.True(a.IndexOf("--tmpfs") < Indice(a, "/tmp/CoreFxPipe_dante-brain-x"));
        Assert.True(Indice(a, "/tmp/CoreFxPipe_dante-brain-x") < a.IndexOf("--remount-ro"));
        Assert.Equal(["--", "/h/.dotnet/dotnet", "/h/app/Dante.Worker.dll", "--mcp-brain", "--pipe", "dante-brain-x"], a[a.IndexOf("--")..]);
        // Nada da home, do /run nem do /etc do host além do necessário ao runtime; o token não vai à linha de comando.
        Assert.DoesNotContain(a, argumento => argumento is "/home" or "/run" or "/etc/ssl" || argumento.Contains("token-401"));

        var inicio = MontagemDoServidorDeFerramenta.Inicio("/usr/bin/bwrap", servidor);
        Assert.Equal("/usr/bin/bwrap", inicio.FileName);
        Assert.Equal(["DANTE_COORDENACAO_TOKEN", "DOTNET_EnableDiagnostics", "HOME", "TMPDIR"],
            inicio.Environment.Keys.Order(StringComparer.Ordinal));
        Assert.Equal("/tmp", inicio.Environment["HOME"]);
        Assert.DoesNotContain("token-401", inicio.ToString() ?? "");
        Assert.DoesNotContain("token-401", servidor.ToString());
    }

    [Fact]
    public void ServidorConfinadoForaDasRegrasERecusado()
    {
        var home = Directory.CreateDirectory(Path.Combine(raiz, "home")).FullName;
        var estado = Path.Combine(raiz, "e");
        var app = Directory.CreateDirectory(Path.Combine(home, "app")).FullName;
        var executavel = Path.Combine(app, "Dante.Worker");
        File.WriteAllText(executavel, "");
        File.WriteAllText(Path.Combine(app, "appsettings.json"), "{}");
        var socket = Path.Combine(raiz, "CoreFxPipe_dante-brain-x");
        File.WriteAllText(socket, "");
        var valido = new ServidorDeFerramentaDoSandbox(executavel, ["--mcp-brain"])
        {
            Diretorios = [app], Ocultos = [Path.Combine(app, "appsettings.json")],
            Sockets = [new SocketDaSessao(socket, "/tmp/CoreFxPipe_dante-brain-x")]
        };
        MontagemDoServidorDeFerramenta.Conferir(valido, home, estado);
        MontagemDoServidorDeFerramenta.Conferir(new ServidorDeFerramentaDoSandbox("/usr/bin/env", []), home, estado);
        Directory.CreateSymbolicLink(Path.Combine(raiz, "link"), app);

        foreach (var invalido in new[]
                 {
                     valido with { Diretorios = [home] },                       // a home inteira
                     valido with { Diretorios = [raiz] },                       // ancestral da home e do estado
                     valido with { Diretorios = ["/"] },
                     valido with { Diretorios = [app, Path.Combine(raiz, "link")] },
                     valido with { Diretorios = [Path.Combine(raiz, "inexistente")] },
                     valido with { Diretorios = [] },                           // executável fora do /usr e dos diretórios
                     valido with { Ocultos = [socket] },                        // oculto fora dos diretórios
                     valido with { Sockets = [new SocketDaSessao(socket, "/run/user/1000/dante-supervisao/worker.sock")] },
                     valido with { Sockets = [new SocketDaSessao(socket, "/tmp/../etc/x")] },
                     valido with { Sockets = [new SocketDaSessao(Path.Combine(raiz, "sem-socket"), "/tmp/CoreFxPipe_x")] },
                     valido with { Ambiente = new Dictionary<string, string> { ["LD_PRELOAD"] = "/tmp/x.so" } },
                     valido with { Ambiente = new Dictionary<string, string> { ["HOME"] = home } },
                     valido with { Ambiente = new Dictionary<string, string> { ["A B"] = "x" } }
                 })
            Assert.Throws<AgentProcessStartException>(() => MontagemDoServidorDeFerramenta.Conferir(invalido, home, estado));
        Directory.CreateDirectory(estado);
        Assert.Throws<AgentProcessStartException>(() => MontagemDoServidorDeFerramenta.Conferir(valido with { Diretorios = [app, estado] }, home, estado));
    }

    // O descritor de produção do processo servidor: o executável do Worker no modo stdio com --pipe, os diretórios do
    // runtime e da aplicação, a configuração do host oculta e o socket do pipe no /tmp privado.
    [Fact]
    public void DescritorDoWorkerTemOModoPipeOsDiretoriosEOPipeDaSessao()
    {
        var dll = TestesDeServidorConfinado.WorkerDll;
        var servidor = ServidorConfinadoDoWorker.Para(("/usr/bin/dotnet", [dll]), ["--mcp-brain", "--pipe", "dante-brain-x"], ["dante-brain-x"],
            new Dictionary<string, string> { ["X_TOKEN"] = "t" });
        Assert.StartsWith("/usr/", servidor.Executavel);
        Assert.Equal([dll, "--mcp-brain", "--pipe", "dante-brain-x"], servidor.Argumentos);
        Assert.Contains(Path.GetDirectoryName(dll)!, servidor.Diretorios);
        Assert.Contains(Path.Combine(Path.GetDirectoryName(dll)!, "appsettings.json"), servidor.Ocultos);
        Assert.Equal(new SocketDaSessao(Path.Combine(Path.GetTempPath(), "CoreFxPipe_dante-brain-x"), "/tmp/CoreFxPipe_dante-brain-x"),
            Assert.Single(servidor.Sockets));
        Assert.Equal("t", servidor.Ambiente["X_TOKEN"]);
    }

    [Fact]
    public async Task SandboxRecusaFerramentasForaDaLeituraIsoladaERepositorioNelaSemDeixarEstado()
    {
        var raizDoEstado = Path.Combine(raiz, "e");
        var sandbox = new SandboxDeSo(new OpcoesSandboxDeSo
        {
            RaizDoEstado = raizDoEstado, Bubblewrap = "/usr/bin/env", Python = "/usr/bin/env", HomeDoHost = Path.Combine(raiz, "home"),
            Provedores = new Dictionary<AgentKind, PerfilDeSandboxDoProvedor> { [AgentKind.Claude] = OpcoesSandboxDeSo.PerfilDoClaude("/home/u") }
        }, new ResolvedorFixo("/usr/bin/true"), null, null, _ => Task.FromResult<IReadOnlyCollection<string>>([]));
        var canal = new CanalDeFerramentaDoSandbox("dante_brain", Eco);
        Task Iniciar(AgentProcessRequest pedido) => sandbox.IniciarAsync(pedido, new ProcessStartInfo(), CancellationToken.None);
        var isolada = new PedidoDeSandboxDeSo(ModoDoSandbox.LeituraIsolada);

        foreach (var pedido in new[]
                 {
                     new AgentProcessRequest(AgentKind.Claude, raiz, [], Sandbox: new PedidoDeSandboxDeSo(ModoDoSandbox.Escrita) { Ferramentas = [canal] }),
                     new AgentProcessRequest(AgentKind.Claude, raiz, [], Sandbox: new PedidoDeSandboxDeSo(ModoDoSandbox.Leitura) { Ferramentas = [canal] }),
                     new AgentProcessRequest(AgentKind.Claude, raiz, [], IsGeneral: true, Sandbox: isolada with { RaizesAdicionais = [raiz] }),
                     new AgentProcessRequest(AgentKind.Claude, raiz, [], IsGeneral: true, Sandbox: isolada with { ComCacheNuGet = true }),
                     new AgentProcessRequest(AgentKind.Claude, raiz, [], IsGeneral: true, Sandbox: isolada with
                     {
                         PostgreSqlDeTeste = new PostgreSqlDeTesteDoSandbox(raiz, "u", "s")
                     }),
                     new AgentProcessRequest(AgentKind.Claude, raiz, [], IsGeneral: true, Sandbox: isolada with { Ferramentas = [canal, canal] }),
                     // Processo servidor fora das regras do segundo sandbox (a home inteira montada).
                     new AgentProcessRequest(AgentKind.Claude, raiz, [], IsGeneral: true, Sandbox: isolada with
                     {
                         Ferramentas = [canal with { Servidor = canal.Servidor with { Diretorios = [Path.Combine(raiz, "home")] } }]
                     }),
                     new AgentProcessRequest(AgentKind.Codex, raiz, [], IsGeneral: true, Sandbox: isolada with { Ferramentas = [canal] })
                 })
            await Assert.ThrowsAsync<AgentProcessStartException>(() => Iniciar(pedido));
        Assert.False(Directory.Exists(raizDoEstado) && Directory.EnumerateFileSystemEntries(raizDoEstado).Any());
        // O General Mode continua recusado fora da leitura isolada.
        Assert.Contains("General Mode", (await Assert.ThrowsAsync<AgentProcessStartException>(() => Iniciar(
            new AgentProcessRequest(AgentKind.Claude, raiz, [], IsGeneral: true, Sandbox: new PedidoDeSandboxDeSo(ModoDoSandbox.Leitura))))).Message);
    }

    // Sem bubblewrap no host, a leitura isolada é recusada antes de qualquer processo, estado ou socket; nunca abre sem
    // confinamento.
    [Fact]
    public async Task SemBubblewrapALeituraIsoladaERecusadaSemAbrirOCanal()
    {
        var raizDoEstado = Path.Combine(raiz, "e");
        var sandbox = new SandboxDeSo(new OpcoesSandboxDeSo
        {
            RaizDoEstado = raizDoEstado, Bubblewrap = Path.Combine(raiz, "sem-bwrap"), HomeDoHost = Path.Combine(raiz, "home"),
            Provedores = new Dictionary<AgentKind, PerfilDeSandboxDoProvedor> { [AgentKind.Claude] = OpcoesSandboxDeSo.PerfilDoClaude("/home/u") }
        }, new ResolvedorFixo("/usr/bin/true"), null, null, _ => Task.FromResult<IReadOnlyCollection<string>>([]));
        var erro = await Assert.ThrowsAsync<AgentProcessStartException>(() => sandbox.IniciarAsync(new AgentProcessRequest(
            AgentKind.Claude, raiz, [], IsGeneral: true, Sandbox: new PedidoDeSandboxDeSo(ModoDoSandbox.LeituraIsolada)
            {
                Ferramentas = [new CanalDeFerramentaDoSandbox("dante_brain", Eco)]
            }), new ProcessStartInfo(), CancellationToken.None));
        Assert.Contains("bubblewrap", erro.Message);
        Assert.False(Directory.Exists(raizDoEstado));
        Assert.Null(sandbox.FerramentasDaUltimaSessao);
    }

    // O Python que o repassador executa é o configurado e é ele que se confere: ausente, a sessão é recusada antes da
    // ponte, do estado e de qualquer processo, mesmo com o /usr/bin/python3 presente no host.
    [Fact]
    public async Task PythonConfiguradoAusenteRecusaAntesDaPonte()
    {
        var raizDoEstado = Path.Combine(raiz, "e");
        var sandbox = new SandboxDeSo(new OpcoesSandboxDeSo
        {
            RaizDoEstado = raizDoEstado, Bubblewrap = "/usr/bin/env", Python = "/usr/bin/python-inexistente-401",
            HomeDoHost = Path.Combine(raiz, "home"),
            Provedores = new Dictionary<AgentKind, PerfilDeSandboxDoProvedor> { [AgentKind.Claude] = OpcoesSandboxDeSo.PerfilDoClaude("/home/u") }
        }, new ResolvedorFixo("/usr/bin/true"), null, null, _ => Task.FromResult<IReadOnlyCollection<string>>([]));
        var erro = await Assert.ThrowsAsync<AgentProcessStartException>(() => sandbox.IniciarAsync(new AgentProcessRequest(
            AgentKind.Claude, raiz, [], IsGeneral: true, Sandbox: new PedidoDeSandboxDeSo(ModoDoSandbox.LeituraIsolada)
            {
                Ferramentas = [new CanalDeFerramentaDoSandbox("dante_brain", Eco)]
            }), new ProcessStartInfo(), CancellationToken.None));
        Assert.Contains("/usr/bin/python-inexistente-401", erro.Message);
        Assert.False(Directory.Exists(raizDoEstado));
        Assert.Null(sandbox.FerramentasDaUltimaSessao);
    }

    // ---- driver do Claude

    [Fact]
    public async Task DriverDoClaudeSemSandboxRecusaALeituraIsoladaAntesDeQualquerProcesso()
    {
        var semSandbox = new LancadorQueCaptura(suporta: false);
        await using (var driver = new ClaudeSessionDriver(semSandbox))
            Assert.Contains("sandbox de SO", (await Assert.ThrowsAsync<AgentProtocolException>(() =>
                driver.StartAsync(Isolada([Servidor("dante_brain")])))).Message);
        Assert.Empty(semSandbox.Pedidos);

        var comSandbox = new LancadorQueCaptura(suporta: true);
        foreach (var opcoes in new[]
                 {
                     // Servidor sem processo confinado: nunca roda fora do sandbox.
                     Isolada([Servidor("dante_brain"), Servidor("dante_planilhas") with { Confinado = null }]),
                     Isolada([]) with { AdditionalDirectories = ["/w/vinculado"] },
                     Isolada([]) with { EscritaConfinada = true, Profile = AgentPermissionProfile.Auto },
                     Isolada([]) with { LeituraConfinada = true, Profile = AgentPermissionProfile.Plan }
                 })
        {
            await using var driver = new ClaudeSessionDriver(comSandbox, confinamento: SandboxDeSoTests.ClaudeAutorizado);
            await Assert.ThrowsAsync<AgentProtocolException>(() => driver.StartAsync(opcoes));
        }
        Assert.Empty(comSandbox.Pedidos);
    }

    [Fact]
    public async Task DriverDoClaudeLevaOsServidoresSoPelaPonteSemComandoAmbienteNemPipeDoHost()
    {
        var lancador = new LancadorQueCaptura(suporta: true);
        var brain = Servidor("dante_brain", ["/opt/dante/Dante.Worker.dll", "--mcp-brain", "--pipe", "dante-brain-segredo"],
            leitura: ["brain_obter_escopo"]);
        var coordenacao = Servidor(ServidorMcpDeCoordenacao.Nome, ["--mcp-coordenacao", "--pipe", "dante-coord-segredo"],
            new Dictionary<string, string> { [ServidorMcpDeCoordenacao.VariavelDoToken] = "token-da-sessao-401" });
        await using (var driver = new ClaudeSessionDriver(lancador))
            await Assert.ThrowsAsync<AgentProcessStartException>(() => driver.StartAsync(Isolada([brain, coordenacao])));

        var pedido = Assert.Single(lancador.Pedidos);
        Assert.Equal(ModoDoSandbox.LeituraIsolada, pedido.Sandbox!.Modo);
        Assert.Equal(["dante_brain", ServidorMcpDeCoordenacao.Nome], pedido.Sandbox.Ferramentas.Select(canal => canal.Nome));
        Assert.Same(brain.Confinado, pedido.Sandbox.Ferramentas[0].Servidor);
        Assert.Same(coordenacao.Confinado, pedido.Sandbox.Ferramentas[1].Servidor);
        Assert.Empty(pedido.Sandbox.RaizesAdicionais ?? []);

        var argumentos = pedido.Arguments.ToList();
        var config = JsonNode.Parse(argumentos[argumentos.IndexOf("--mcp-config") + 1])!["mcpServers"]!.AsObject();
        Assert.Equal(["dante_brain", ServidorMcpDeCoordenacao.Nome], config.Select(servidor => servidor.Key));
        for (var indice = 0; indice < config.Count; indice++)
        {
            var servidor = config.ElementAt(indice).Value!;
            Assert.Equal("/usr/bin/bash", (string)servidor["command"]!);
            Assert.Equal(PonteDeFerramentas.Comando(indice).Argumentos, servidor["args"]!.AsArray().Select(a => (string)a!));
            Assert.Empty(servidor["env"]!.AsObject());
        }
        // Nada do host chega à linha de comando da CLI confinada: nem executável, nem pipe, nem token da sessão.
        Assert.DoesNotContain(argumentos, a => a.Contains("segredo", StringComparison.Ordinal) ||
            a.Contains("token-da-sessao-401", StringComparison.Ordinal) || a.Contains("Dante.Worker", StringComparison.Ordinal));
        Assert.Contains("--strict-mcp-config", argumentos);
        Assert.Equal("Read,Write,Edit,AskUserQuestion", argumentos[argumentos.IndexOf("--tools") + 1]);
        // A aprovação continua com o host: o sandbox não substitui a aprovação das ferramentas de escrita.
        Assert.Contains("--permission-prompt-tool", argumentos);
        Assert.DoesNotContain("bypassPermissions", argumentos);
        Assert.Equal("mcp__dante_brain__brain_obter_escopo", argumentos[argumentos.IndexOf("--allowedTools") + 1]);
        Assert.DoesNotContain("--add-dir", argumentos);
    }

    [Fact]
    public async Task CodexRecusaALeituraIsolada()
    {
        var lancador = new LancadorQueCaptura(suporta: true);
        await using var driver = new CodexSessionDriver(lancador);
        Assert.Contains("Codex", (await Assert.ThrowsAsync<AgentProtocolException>(() => driver.StartAsync(Isolada([])))).Message);
        Assert.Empty(lancador.Pedidos);
    }

    // ---- registro das sessões: sem repositório, a concessão da versão decide e a indisponibilidade recusa

    [Fact]
    public async Task RegistroAbreLeituraIsoladaSoSemRepositorioEComOsServidoresConcedidosPelaVersao()
    {
        var drivers = new FakeSessionDriverFactory();
        await using var registro = new SessionRegistry(drivers, NullLogger<SessionRegistry>.Instance, new RecordingSessionSink(),
            toolServers: new ServidoresFixos(ServidorMcpDoBrain.Nome, ServidorMcpDePlanilhas.Nome));
        var agente = Leitor(FerramentaDoDante.Brain);

        var repositorio = await registro.StartAsync(Pedido(JobExecutionContext.Repository("@dante", AppContext.BaseDirectory), agente));
        Assert.False(repositorio.Accepted);
        Assert.Contains("sem repositório", repositorio.Error);
        Assert.False((await registro.StartAsync(Pedido(JobExecutionContext.General(raiz), agente with { EscritaConfinada = true }))).Accepted);
        Assert.False((await registro.StartAsync(Pedido(JobExecutionContext.General(raiz), agente with { LeituraConfinada = true }))).Accepted);
        Assert.Empty(drivers.Created);

        Assert.True((await registro.StartAsync(Pedido(JobExecutionContext.General(raiz), agente))).Accepted);
        var opcoes = Assert.Single(drivers.Created).StartOptions!;
        Assert.True(opcoes.LeituraIsolada);
        Assert.False(opcoes.EscritaConfinada || opcoes.LeituraConfinada);
        // Concedido: o Brain, com o processo confinado. Não concedido: planilhas não existe na sessão.
        var servidor = Assert.Single(opcoes.ToolServers!);
        Assert.Equal(ServidorMcpDoBrain.Nome, servidor.Name);
        Assert.NotNull(servidor.Confinado);
    }

    // Ferramenta concedida que não veio (sem banco, escopo autorizado ou credencial) recusa a sessão isolada antes de a CLI
    // começar. Não concedida não é pedida. As sessões comuns continuam abrindo sem ela.
    [Fact]
    public async Task LeituraIsoladaComFerramentaConcedidaIndisponivelERecusadaAntesDaCli()
    {
        foreach (var (concedidas, oferecidos, faltando) in new (FerramentaDoDante[], string[], string)[]
                 {
                     ([FerramentaDoDante.Brain], [ServidorMcpDePlanilhas.Nome], ServidorMcpDoBrain.Nome),
                     ([FerramentaDoDante.Planilhas], [ServidorMcpDoBrain.Nome], ServidorMcpDePlanilhas.Nome),
                     ([FerramentaDoDante.Brain, FerramentaDoDante.Planilhas], [ServidorMcpDoBrain.Nome], ServidorMcpDePlanilhas.Nome),
                     ([FerramentaDoDante.Brain], [], ServidorMcpDoBrain.Nome)
                 })
        {
            var drivers = new FakeSessionDriverFactory();
            var servidores = new ServidoresFixos(oferecidos);
            await using var registro = new SessionRegistry(drivers, NullLogger<SessionRegistry>.Instance, new RecordingSessionSink(),
                toolServers: servidores);
            var resultado = await registro.StartAsync(Pedido(JobExecutionContext.General(raiz), Leitor(concedidas)));
            Assert.False(resultado.Accepted);
            Assert.Contains(faltando, resultado.Error);
            Assert.Contains("indisponível", resultado.Error);
            Assert.All(drivers.Created, driver => Assert.Null(driver.StartOptions));
            // Os canais já criados para a sessão são encerrados.
            Assert.Single(servidores.Encerradas);
        }

        // Sem provedor de ferramentas, a concessão também não é atendida: recusa.
        var semProvedor = new FakeSessionDriverFactory();
        await using (var registro = new SessionRegistry(semProvedor, NullLogger<SessionRegistry>.Instance, new RecordingSessionSink()))
            Assert.False((await registro.StartAsync(Pedido(JobExecutionContext.General(raiz), Leitor(FerramentaDoDante.Brain)))).Accepted);
        Assert.All(semProvedor.Created, driver => Assert.Null(driver.StartOptions));

        // Sem concessão, nada é pedido: a sessão isolada abre sem ferramentas.
        var semConcessao = new FakeSessionDriverFactory();
        await using (var registro = new SessionRegistry(semConcessao, NullLogger<SessionRegistry>.Instance, new RecordingSessionSink(),
                         toolServers: new ServidoresFixos()))
            Assert.True((await registro.StartAsync(Pedido(JobExecutionContext.General(raiz), Leitor()))).Accepted);
        Assert.Empty(Assert.Single(semConcessao.Created).StartOptions!.ToolServers!);

        // A sessão comum com a mesma indisponibilidade continua abrindo, como antes.
        var comum = new FakeSessionDriverFactory();
        await using (var registro = new SessionRegistry(comum, NullLogger<SessionRegistry>.Instance, new RecordingSessionSink(),
                         toolServers: new ServidoresFixos(ServidorMcpDePlanilhas.Nome)))
            Assert.True((await registro.StartAsync(Pedido(JobExecutionContext.General(raiz),
                Leitor(FerramentaDoDante.Brain) with { LeituraIsolada = false }))).Accepted);
        Assert.Empty(Assert.Single(comum.Created).StartOptions!.ToolServers!);
    }

    [Fact]
    public void CoordenacaoPedidaPeloOrquestradorEIndisponivelEReconhecida()
    {
        // Só a presença do escopo importa aqui: o orquestrador abriu a sessão para coordenar.
        var escopo = (EscopoDeCoordenacao)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(CoordenacaoDaDelegacao));
        var agente = Leitor() with { Coordenacao = escopo };
        var pedido = Pedido(JobExecutionContext.General(raiz), agente);
        Assert.Equal(ServidorMcpDeCoordenacao.Nome, SessionRegistry.IndisponivelNaLeituraIsolada(pedido, agente, []));
        Assert.Null(SessionRegistry.IndisponivelNaLeituraIsolada(pedido, agente, [Servidor(ServidorMcpDeCoordenacao.Nome)]));
        Assert.Null(SessionRegistry.IndisponivelNaLeituraIsolada(pedido, Leitor(), null));
    }

    // Provedor real de coordenação, delegação válida e versão que concede só coordenação: sem banco (ledger fora do ar,
    // serviços da orquestração ausentes ou sem gateway), a coordenação não é oferecida e a sessão isolada é recusada antes
    // da CLI, sem pipe. Com o ledger respondendo, abre com a coordenação. A revisão confinada do Codex não muda.
    [Fact]
    public async Task CoordenacaoNaLeituraIsoladaComBancoIndisponivelERecusadaAntesDaCliPeloProvedorReal()
    {
        var foraDoAr = Falso<IFilaDeExecucoesAppService>.Criar((metodo, _) =>
            throw new InvalidOperationException("conexão recusada pelo PostgreSQL"));
        var respondendo = Falso<IFilaDeExecucoesAppService>.Criar((metodo, _) =>
            metodo.Name == nameof(IFilaDeExecucoesAppService.CancelamentoSolicitadoAsync)
                ? Task.FromResult(false) : throw new NotSupportedException(metodo.Name));
        var delegacoes = Falso<IDelegacoesAppService>.Criar((metodo, _) => throw new NotSupportedException(metodo.Name));
        foreach (var (configurar, aceita) in new (Action<ServiceCollection>, bool)[]
                 {
                     (s => s.AddSingleton(delegacoes.Servico).AddSingleton(foraDoAr.Servico)
                         .AddSingleton<IGatewayDeFerramentas, GatewayDeFerramentas>(), false),
                     (s => s.AddSingleton<IGatewayDeFerramentas, GatewayDeFerramentas>(), false),
                     (s => s.AddSingleton(delegacoes.Servico).AddSingleton(respondendo.Servico), false),
                     (s => s.AddSingleton(delegacoes.Servico).AddScoped<IFilaDeExecucoesAppService>(_ =>
                         throw new InvalidOperationException("ConnectionStrings:Dante ausente"))
                         .AddSingleton<IGatewayDeFerramentas, GatewayDeFerramentas>(), false),
                     (s => s.AddSingleton(delegacoes.Servico).AddSingleton(respondendo.Servico)
                         .AddSingleton<IGatewayDeFerramentas, GatewayDeFerramentas>(), true)
                 })
        {
            var colecao = new ServiceCollection();
            configurar(colecao);
            await using var provider = colecao.BuildServiceProvider();
            var escopos = provider.GetRequiredService<IServiceScopeFactory>();
            using var coordenacao = new FerramentasDeCoordenacao(escopos, NullLogger<FerramentasDeCoordenacao>.Instance,
                ("/usr/bin/dotnet", [TestesDeServidorConfinado.WorkerDll]));
            var drivers = new FakeSessionDriverFactory();
            await using var registro = new SessionRegistry(drivers, NullLogger<SessionRegistry>.Instance, new RecordingSessionSink(),
                toolServers: new CompositorDeFerramentas([coordenacao]));
            var agente = Leitor(FerramentaDoDante.Coordenacao) with
            {
                Coordenacao = new CoordenacaoDaDelegacao(new EntregaPelaFerramenta(escopos, ControleSobPosse(), Guid.NewGuid(),
                    "resumo", JobExecutionContext.General(raiz)))
            };
            var pedido = Pedido(JobExecutionContext.General(raiz), agente) with { Observer = new RecordingSessionSink() };

            var resultado = await registro.StartAsync(pedido);
            Assert.Equal(aceita, resultado.Accepted);
            if (!aceita)
            {
                Assert.Contains(ServidorMcpDeCoordenacao.Nome, resultado.Error);
                Assert.Contains("indisponível", resultado.Error);
                Assert.All(drivers.Created, driver => Assert.Null(driver.StartOptions));
                continue;
            }
            var servidor = Assert.Single(Assert.Single(drivers.Created).StartOptions!.ToolServers!);
            Assert.Equal(ServidorMcpDeCoordenacao.Nome, servidor.Name);
            Assert.NotNull(servidor.Confinado);
        }
        Assert.Single(foraDoAr.Chamadas, chamada => chamada.Metodo == nameof(IFilaDeExecucoesAppService.CancelamentoSolicitadoAsync));

        // A revisão confinada do Codex continua recebendo a coordenação como antes, sem a conferência da leitura isolada.
        await using var semBanco = new ServiceCollection().BuildServiceProvider();
        using var revisao = new FerramentasDeCoordenacao(semBanco.GetRequiredService<IServiceScopeFactory>(),
            NullLogger<FerramentasDeCoordenacao>.Instance);
        var escopo = new EscopoDaRevisaoDto(Guid.NewGuid(), "E7", Guid.NewGuid(), 1, Hash);
        Assert.Single(await revisao.ForSessionAsync("R1", new SessionStartRequest(1, AgentKind.Codex,
            JobExecutionContext.Repository("@dante", "/wt/dante/E7"), RegisteredAgent: Revisor(escopo),
            Observer: new RecordingSessionSink())));
        revisao.EndSession("R1");
    }

    private static ExecucaoSobPosse ControleSobPosse()
    {
        var alvo = new AlvoDoTrabalhoDto(Guid.NewGuid(), 7, "E7", TipoDeExecucao.Tarefa, EstadoDaExecucao.EmExecucao, "telegram",
            42, Guid.NewGuid(), 1, EstadoDaEtapa.EmExecucao, false, PoliticaDeRetomada.Automatica, 1);
        var trabalho = new TrabalhoReivindicado(Guid.NewGuid(), TipoDeTrabalho.AvancarExecucao, alvo.IdExecucao, alvo.IdEtapa,
            null, "delegacao:x", 1, 3, 4, DateTimeOffset.UtcNow.AddMinutes(5), "teste", Guid.NewGuid());
        return new ExecucaoSobPosse(new ServiceCollection().BuildServiceProvider().GetRequiredService<IServiceScopeFactory>(),
            trabalho, alvo, CancellationToken.None, () => Task.CompletedTask);
    }

    // ---- o processo servidor separado do Worker, ligado à ponte; aqui sem bubblewrap, com o mesmo descritor

    [Fact]
    public async Task CoordenacaoPelaPonteRodaNoProcessoServidorComOPipeEOTokenDaSessao()
    {
        var roteiros = new RoteirosFalso();
        await using var provider = new ServiceCollection().AddSingleton<IRoteirosAppService>(roteiros)
            .AddSingleton<IGatewayDeFerramentas, GatewayDeFerramentas>().BuildServiceProvider();
        using var ferramentas = new FerramentasDeCoordenacao(provider.GetRequiredService<IServiceScopeFactory>(),
            NullLogger<FerramentasDeCoordenacao>.Instance, ("/usr/bin/dotnet", [TestesDeServidorConfinado.WorkerDll]));
        var escopo = new EscopoDaRevisaoDto(Guid.NewGuid(), "E7", Guid.NewGuid(), 1, Hash);
        var servidor = Assert.Single(await ferramentas.ForSessionAsync("S1", new SessionStartRequest(1, AgentKind.Codex,
            JobExecutionContext.Repository("@dante", "/wt/dante/E7"), RegisteredAgent: Revisor(escopo), Observer: new RecordingSessionSink())));
        var confinado = servidor.Confinado!;
        var token = servidor.Environment[ServidorMcpDeCoordenacao.VariavelDoToken];
        // O token vai só ao ambiente do processo servidor; o pipe é o mesmo do processo stdio comum.
        Assert.Equal(token, confinado.Ambiente[ServidorMcpDeCoordenacao.VariavelDoToken]);
        Assert.DoesNotContain(confinado.Argumentos, argumento => argumento.Contains(token, StringComparison.Ordinal));
        var pipe = servidor.Arguments[^1];
        Assert.Equal(pipe, confinado.Argumentos[^1]);
        Assert.True(File.Exists(Assert.Single(confinado.Sockets).Origem));

        await using var ponte = PonteDeFerramentas.Iniciar(raiz, [new CanalDeFerramentaDoSandbox(servidor.Name, confinado)], SemBubblewrap);
        var resposta = await ChamarAsync(Path.Combine(raiz, "0.sock"),
            """{"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"estado_da_execucao","arguments":{}}}""");
        Assert.Equal(1, (int)resposta["id"]!);
        Assert.Equal(1, (int)JsonNode.Parse((string)resposta["result"]!["content"]![0]!["text"]!)!["rodada"]!);
        Assert.Same(escopo, Assert.Single(roteiros.Chamadas).Escopo);
        var pid = Assert.Single(ponte.ProcessosDosServidores);
        ferramentas.EndSession("S1");
        await ponte.DisposeAsync();
        Assert.False(Vivo(pid));
    }

    [Fact]
    public async Task PlanilhasNaLeituraIsoladaUsaUmCanalDaSessaoEOProcessoServidorSemCredencial()
    {
        using var ambiente = new AmbienteDePlanilhas();
        using var ferramentas = new FerramentasDePlanilhaParaAgentes(ambiente.Provider.GetRequiredService<IServiceScopeFactory>(),
            new Microsoft.Extensions.Configuration.ConfigurationBuilder().Build(), NullLogger<FerramentasDePlanilhaParaAgentes>.Instance,
            ("/usr/bin/dotnet", [TestesDeServidorConfinado.WorkerDll]));
        // Sessão comum: o servidor de sempre, sem canal novo.
        var comum = Assert.Single(await ferramentas.ForSessionAsync("C1", Pedido(JobExecutionContext.General(raiz),
            Leitor(FerramentaDoDante.Planilhas) with { LeituraIsolada = false })));
        Assert.Null(comum.Confinado);
        Assert.Contains("--origem", comum.Arguments);

        var servidor = Assert.Single(await ferramentas.ForSessionAsync("I1", Pedido(JobExecutionContext.General(raiz),
            Leitor(FerramentaDoDante.Planilhas))));
        var confinado = servidor.Confinado!;
        Assert.Equal(ServidorMcpDePlanilhas.Argumento, confinado.Argumentos[^3]);
        Assert.StartsWith(ServidorMcpDePlanilhas.PrefixoDoPipe, confinado.Argumentos[^1]);
        // O processo servidor não recebe credencial, diretório de planilhas nem a home: só o pipe da sessão.
        Assert.DoesNotContain(confinado.Ambiente.Keys, nome => nome is "HOME" or "DANTE_PLANILHAS_DIR" or "DANTE_GOOGLE_DIR");
        Assert.DoesNotContain(confinado.Argumentos, argumento => argumento.Contains(ambiente.Diretorio, StringComparison.Ordinal));

        await using var ponte = PonteDeFerramentas.Iniciar(raiz, [new CanalDeFerramentaDoSandbox(servidor.Name, confinado)], SemBubblewrap);
        var resposta = await ChamarAsync(Path.Combine(raiz, "0.sock"),
            """{"jsonrpc":"2.0","id":7,"method":"tools/call","params":{"name":"listar_planilhas","arguments":{}}}""");
        Assert.Equal(7, (int)resposta["id"]!);
        Assert.Contains("pessoa@example.com", (string)resposta["result"]!["content"]![0]!["text"]!);
        ferramentas.EndSession("I1");
        await ponte.DisposeAsync();
    }

    // ---- apoio

    private static AgentSessionStartOptions Isolada(IReadOnlyList<AgentToolServer> servidores) => new(
        AppContext.BaseDirectory, IsGeneral: true, Profile: AgentPermissionProfile.Plan, ToolServers: servidores, LeituraIsolada: true);

    private static AgentToolServer Servidor(string nome, IReadOnlyList<string>? argumentos = null,
        IReadOnlyDictionary<string, string>? ambiente = null, IReadOnlyList<string>? leitura = null) =>
        new(nome, "/usr/bin/dotnet", argumentos ?? [], ambiente ?? new Dictionary<string, string>(), leitura ?? [])
        {
            Confinado = new ServidorDeFerramentaDoSandbox("/usr/bin/dotnet", ["--" + nome])
        };

    // Processo servidor que só ecoa: o host não interpreta nada do que passa pela ponte.
    private static readonly ServidorDeFerramentaDoSandbox Eco = new("/usr/bin/cat", []);

    private static System.Diagnostics.ProcessStartInfo SemBubblewrap(ServidorDeFerramentaDoSandbox servidor) =>
        TestesDeServidorConfinado.SemBubblewrap(servidor);

    private static bool Vivo(int pid) => File.Exists($"/proc/{pid}/stat") &&
        !File.ReadAllText($"/proc/{pid}/stat").Split(')')[^1].TrimStart().StartsWith('Z');

    private static AgenteDaSessao Leitor(params FerramentaDoDante[] ferramentas) => new("leitor", AgentesDominioTests.Versao(
        new ConfiguracaoDoAgente(AgentKind.Claude, AgentPermissionProfile.Plan, AgentPermissionProfile.Plan, false,
            ferramentas: ferramentas, repositorios: ["*"]))) { LeituraIsolada = true };

    private static SessionStartRequest Pedido(JobExecutionContext contexto, AgenteDaSessao registrado) => new(42, AgentKind.Claude,
        contexto, Profile: AgentPermissionProfile.Plan, ModelSelection: AgentModelSelection.CliDefault, RegisteredAgent: registrado);

    private static async Task<JsonNode> ChamarAsync(string socket, string pedido)
    {
        using var cliente = await ConectarAsync(socket);
        await using var fluxo = new NetworkStream(cliente);
        using var leitor = new StreamReader(fluxo, Encoding.UTF8, false, 4096, true);
        await EscreverAsync(fluxo, pedido);
        var linha = await leitor.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(30));
        return JsonNode.Parse(linha ?? throw new IOException("O processo servidor não respondeu."))!;
    }

    private static Process Repassador(string script, string socket)
    {
        var inicio = new ProcessStartInfo("/usr/bin/env")
        {
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false
        };
        foreach (var argumento in new[] { "-i", "/usr/bin/python3", "-I", "-B", script, socket }) inicio.ArgumentList.Add(argumento);
        return Process.Start(inicio)!;
    }

    private static AgenteDaSessao Revisor(EscopoDaRevisaoDto escopo) => new("codex-rev", new VersaoDoAgenteDto
    {
        Id = Guid.NewGuid(), Numero = 1,
        Configuracao = new ConfiguracaoDoAgente(AgentKind.Codex, AgentPermissionProfile.Plan, AgentPermissionProfile.Plan, false,
            capacidades: [CapacidadeDoAgente.Revisar], repositorios: ["*"]),
        HashDaConfiguracao = Hash
    })
    {
        TetoDaExecucao = AgentPermissionProfile.Plan, LeituraConfinada = true, EscopoDaRevisao = escopo
    };

    private static async Task<string> EcoAsync(Stream fluxo, string texto)
    {
        var bytes = Encoding.UTF8.GetBytes(texto);
        await fluxo.WriteAsync(bytes);
        var buffer = new byte[bytes.Length];
        await fluxo.ReadExactlyAsync(buffer).AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        return Encoding.UTF8.GetString(buffer);
    }

    private static async Task EscreverAsync(Stream fluxo, string linha)
    {
        await fluxo.WriteAsync(Encoding.UTF8.GetBytes(linha + "\n"));
        await fluxo.FlushAsync();
    }

    private static async Task<Socket> ConectarAsync(string caminho)
    {
        var cliente = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        try
        {
            await cliente.ConnectAsync(new UnixDomainSocketEndPoint(caminho));
            return cliente;
        }
        catch
        {
            cliente.Dispose();
            throw;
        }
    }

    private static IEnumerable<(string Opcao, string Origem, string Destino)> Pares(IReadOnlyList<string> a)
    {
        for (var i = 0; i + 2 < a.Count; i++)
            if (a[i] is "--bind" or "--ro-bind" or "--ro-bind-try") yield return (a[i], a[i + 1], a[i + 2]);
    }

    private static int Indice(IReadOnlyList<string> a, string destino)
    {
        for (var i = 0; i + 2 < a.Count; i++)
            if (a[i] is "--bind" or "--ro-bind" && a[i + 2] == destino) return i;
        return -1;
    }

    // Brain e planilhas (ou os nomes pedidos) oferecidos a toda sessão, com o processo confinado: quem filtra é o
    // SessionRegistry. Registra as sessões encerradas.
    private sealed class ServidoresFixos(params string[] nomes) : IAgentToolServers
    {
        public List<string> Encerradas { get; } = [];
        public Task<IReadOnlyList<AgentToolServer>> ForAsync(long ownerUserId, AgentKind agent, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<AgentToolServer>>(nomes.Select(nome => Servidor(nome)).ToArray());
        public void EndSession(string sessionId) => Encerradas.Add(sessionId);
    }
}

// Lançador que só registra o pedido (nenhum processo); diz se atende sandbox de SO.
internal sealed class LancadorQueCaptura(bool suporta, bool escritaIsolada = true) : IInteractiveAgentProcessLauncher
{
    public List<AgentProcessRequest> Pedidos { get; } = [];
    public bool SuportaSandboxDeSo(AgentKind agente) => suporta && agente == AgentKind.Claude;
    public bool SuportaEscritaIsoladaNoSandbox(AgentKind agente) => SuportaSandboxDeSo(agente) && escritaIsolada;
    public Task<InteractiveAgentProcess> StartAsync(AgentProcessRequest request, Func<string, string>? redactOutput = null,
        CancellationToken cancellationToken = default)
    {
        Pedidos.Add(request);
        throw new AgentProcessStartException("capturado");
    }
}

// Apoio aos testes do processo servidor confinado (#401): o Dante.Worker.dll compilado e o mesmo descritor executado
// direto no host, sem bubblewrap, com ambiente vazio e o /tmp do host para achar o pipe da sessão.
internal static class TestesDeServidorConfinado
{
    public static string WorkerDll
    {
        get
        {
            for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
                if (File.Exists(Path.Combine(dir.FullName, "Dante.sln")))
                    return Path.Combine(dir.FullName, "src", "Dante.Worker", "bin", new DirectoryInfo(AppContext.BaseDirectory).Parent!.Name,
                        "net10.0", "Dante.Worker.dll");
            throw new DirectoryNotFoundException();
        }
    }

    public static ProcessStartInfo SemBubblewrap(ServidorDeFerramentaDoSandbox servidor)
    {
        var inicio = new ProcessStartInfo(servidor.Executavel)
        {
            UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true
        };
        inicio.Environment.Clear();
        foreach (var (nome, valor) in servidor.Ambiente) inicio.Environment[nome] = valor;
        inicio.Environment["TMPDIR"] = Path.GetTempPath();
        foreach (var argumento in servidor.Argumentos) inicio.ArgumentList.Add(argumento);
        return inicio;
    }
}
