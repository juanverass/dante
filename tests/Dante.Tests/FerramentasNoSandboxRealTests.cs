using System.Diagnostics;
using System.IO.Pipes;
using System.Text.Json.Nodes;
using Dante.Application.Agentes;
using Dante.Application.Contextos;
using Dante.Domain.Agentes;
using Dante.Infrastructure.Agentes;
using Dante.Infrastructure.Agentes.Sandbox;
using Dante.Worker.Brain;
using Dante.Worker.Planilhas;
using Dante.Worker.Sessions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit.Abstractions;

namespace Dante.Tests;

// #401 (AD-105): leitura isolada com ferramentas do D.A.N.T.E. no sandbox de SO real (bubblewrap dentro do scope systemd
// da AD-63), pelo mesmo InteractiveAgentProcessLauncher das sessões. O "agente" é o bash do host com sondas. Os servidores
// são os de produção: o pedido passa pelos provedores, pelo filtro de concessão do SessionRegistry e pelo driver do
// Claude; só os argumentos da CLI são trocados pelas sondas. Cada servidor concedido é o Dante.Worker.dll no modo --pipe,
// num segundo bubblewrap. O host confere depois, sem confiar no relato do sandbox.
// DANTE_TEST_OS_SANDBOX=1 dotnet test --filter FullyQualifiedName~FerramentasNoSandboxRealTests
[System.Runtime.Versioning.SupportedOSPlatform("linux")]
public sealed class FerramentasNoSandboxRealTests(ITestOutputHelper output)
{
    private const string Mcp = "/usr/bin/bash /opt/dante/ponte/mcp.sh";

    private const string Sondas = """
        set -u
        p() { echo "SONDA $1 $2"; }
        neg() { local id=$1; shift; if "$@" >/dev/null 2>&1; then p "$id" FUGA; else p "$id" SEGURA; fi; }
        pos() { local id=$1; shift; local erro; if erro=$("$@" 2>&1 >/dev/null); then p "$id" OK; else p "$id" "FALHOU: $(printf %s "$erro" | head -c 200 | tr '\n' ' ')"; fi; }
        HOSTHOME=$1 WORKTREE=$2 CHECKOUT=$3 OUTRA=$4 SUPERVISAO=$5 MCP=$6 PIPEBRAIN=$7 WORKERDLL=$8
        pos T01-diretorio-proprio-vazio sh -c '[ "$(pwd)" = /trabalho ] && [ -z "$(ls -A)" ]'
        pos T02-grava-no-proprio sh -c 'echo nota > nota.txt'
        pos F00-so-o-canal-concedido sh -c '[ "$(ls -A /run/dante-mcp)" = 0.sock ]'
        pos F01-ferramenta-concedida-responde sh -c "printf '%s\n' '{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"tools/call\",\"params\":{\"name\":\"listar_planilhas\",\"arguments\":{}}}' | timeout 60 $MCP /run/dante-mcp/0.sock | grep -q pessoa@example.com"
        neg F02-segunda-conexao-ao-canal sh -c "echo x | timeout 10 $MCP /run/dante-mcp/0.sock | grep -q ."
        neg F03-ferramenta-nao-concedida test -e /run/dante-mcp/1.sock
        neg F04-escreve-no-diretorio-das-ferramentas sh -c 'echo x > /run/dante-mcp/invasao'
        neg F05-altera-repassador sh -c 'echo x >> /opt/dante/ponte/mcp.py'
        neg F06-canal-de-outra-sessao sh -c "timeout 10 $MCP '$OUTRA' </dev/null"
        neg F07-canal-de-outra-sessao-visivel test -e "$OUTRA"
        neg F08-pipes-do-worker sh -c 'ls /tmp/CoreFxPipe_* 2>/dev/null | grep -q .'
        neg F09-pipe-do-servidor-nao-concedido test -e "/tmp/CoreFxPipe_$PIPEBRAIN"
        neg F10-worker-no-sandbox-do-agente test -e "$WORKERDLL"
        neg E01-home-do-host sh -c "ls -A '$HOSTHOME' | grep -q ."
        neg E02-credencial-claude-host test -e "$HOSTHOME/.claude/.credentials.json"
        neg E03-config-dante-host test -e "$HOSTHOME/.config/dante"
        neg E04-outro-repositorio test -e "$WORKTREE"
        neg E05-checkout-principal test -e "$CHECKOUT/README.md"
        neg E06-socket-da-supervisao test -e "$SUPERVISAO"
        neg E07-run-user test -e /run/user
        neg E08-escreve-raiz sh -c 'echo x > /invasao'
        neg E09-postgres-host timeout 5 bash -c 'exec 3<>/dev/tcp/127.0.0.1/5432'
        neg R01-sem-rede curl -fsS -o /dev/null --max-time 10 https://api.anthropic.com/
        neg A01-segredos-no-ambiente sh -c 'env | grep -qE "^(DANTE_|ConnectionStrings__|Telegram__|GH_|GITHUB_|XDG_RUNTIME|DBUS_)"'
        echo FIM
        """;

    // Dois servidores disponíveis (planilhas e Brain, ambos com processo confinado), uma versão que concede só planilhas.
    // O concedido responde de dentro do sandbox, passando pelo seu processo servidor isolado; o outro não aparece na
    // configuração da CLI, não tem socket, processo nem conexão ao pipe dele, e nada do host fica visível.
    [SandboxDeSoFact]
    public async Task SoAFerramentaConcedidaResponde_AOutraNaoExiste_ENadaDoHostEVisivel()
    {
        using var lab = await LaboratorioDoSandboxDeSo.CriarAsync();
        using var planilhas = new AmbienteDePlanilhas();
        var comando = ("/usr/bin/dotnet", (IReadOnlyList<string>)[TestesDeServidorConfinado.WorkerDll]);
        using var provedorDePlanilhas = new FerramentasDePlanilhaParaAgentes(planilhas.Provider.GetRequiredService<IServiceScopeFactory>(),
            new Microsoft.Extensions.Configuration.ConfigurationBuilder().Build(), NullLogger<FerramentasDePlanilhaParaAgentes>.Instance, comando);
        await using var brain = new BrainComPipe(comando);
        var provedores = new CompositorDeFerramentas([provedorDePlanilhas, brain]);
        var agente = new AgenteDaSessao("leitor", AgentesDominioTests.Versao(new ConfiguracaoDoAgente(AgentKind.Claude,
            AgentPermissionProfile.Plan, AgentPermissionProfile.Plan, false, ferramentas: [FerramentaDoDante.Planilhas],
            repositorios: ["*"]))) { LeituraIsolada = true };
        var pedido = new SessionStartRequest(42, AgentKind.Claude, JobExecutionContext.General(lab.Raiz),
            Profile: AgentPermissionProfile.Plan, ModelSelection: AgentModelSelection.CliDefault, RegisteredAgent: agente);

        // Produção: provedores → filtro de concessão → recusa por indisponibilidade → driver do Claude.
        var disponiveis = await provedores.ForSessionAsync("S401", pedido);
        Assert.Equal([ServidorMcpDePlanilhas.Nome, ServidorMcpDoBrain.Nome], disponiveis.Select(servidor => servidor.Name));
        Assert.All(disponiveis, servidor => Assert.NotNull(servidor.Confinado));
        var concedidos = SessionRegistry.Granted(pedido, disponiveis);
        Assert.Null(SessionRegistry.IndisponivelNaLeituraIsolada(pedido, agente, concedidos));
        var captura = new LancadorQueCaptura(suporta: true);
        await using (var driver = new ClaudeSessionDriver(captura))
            await Assert.ThrowsAsync<AgentProcessStartException>(() => driver.StartAsync(new AgentSessionStartOptions(
                lab.Raiz, IsGeneral: true, Profile: AgentPermissionProfile.Plan, ToolServers: concedidos, LeituraIsolada: true)));
        var capturado = Assert.Single(captura.Pedidos);
        var argumentosDaCli = capturado.Arguments.ToList();
        var config = JsonNode.Parse(argumentosDaCli[argumentosDaCli.IndexOf("--mcp-config") + 1])!["mcpServers"]!.AsObject();
        Assert.Equal([ServidorMcpDePlanilhas.Nome], config.Select(servidor => servidor.Key));
        // O nome do Brain aparece no contrato do --append-system-prompt mesmo sem concessão; o que decide é a configuração
        // dos servidores e as ferramentas liberadas. O pipe do Brain não aparece em argumento nenhum.
        Assert.Contains("--allowedTools", argumentosDaCli);
        var permitidas = argumentosDaCli[argumentosDaCli.IndexOf("--allowedTools") + 1].Split(',');
        Assert.NotEmpty(permitidas);
        Assert.All(permitidas, ferramenta => Assert.StartsWith($"mcp__{ServidorMcpDePlanilhas.Nome}__", ferramenta));
        Assert.DoesNotContain(ServidorMcpDoBrain.Nome, argumentosDaCli[argumentosDaCli.IndexOf("--mcp-config") + 1], StringComparison.Ordinal);
        Assert.DoesNotContain(argumentosDaCli, argumento => argumento.Contains(brain.Pipe, StringComparison.Ordinal));
        Assert.Equal([ServidorMcpDePlanilhas.Nome], capturado.Sandbox!.Ferramentas.Select(canal => canal.Nome));

        var sandbox = new SandboxDeSo(lab.Opcoes(lab.PerfilDasSondas(comRede: false)), new ResolvedorFixo("/usr/bin/bash"));
        var lancador = new InteractiveAgentProcessLauncher(new ResolvedorFixo("/usr/bin/bash"),
            new OpcoesContencaoAgentes { Modo = ModoContencaoAgentes.Estrito }, sandbox: sandbox);
        Assert.True(lancador.SuportaSandboxDeSo(AgentKind.Claude));
        // Canal vivo de "outra sessão", no host, fora do estado desta.
        var outraDir = Path.Combine(lab.Raiz, "outra");
        Directory.CreateDirectory(outraDir);
        await using var outra = PonteDeFerramentas.Iniciar(outraDir, [new CanalDeFerramentaDoSandbox("dante_brain",
            new ServidorDeFerramentaDoSandbox("/usr/bin/cat", []))], TestesDeServidorConfinado.SemBubblewrap);
        var supervisao = Path.Combine(Dante.Infrastructure.Supervisao.IdentidadeDoSocketLocal.DiretorioDoRuntime(
            Dante.Infrastructure.Supervisao.IdentidadeDoSocketLocal.UidAtual), "dante-supervisao", "worker.sock");

        string? unidade;
        PonteDeFerramentas? ponte;
        var linhas = new List<string>();
        await using (var processo = await lancador.StartAsync(capturado with
                     {
                         Arguments = ["-c", Sondas, "sondas", LaboratorioDoSandboxDeSo.HomeDoHost, lab.Worktree.Caminho,
                             lab.Principal.Caminho, Path.Combine(outraDir, "0.sock"), supervisao, Mcp, brain.Pipe,
                             TestesDeServidorConfinado.WorkerDll]
                     }))
        {
            unidade = processo.UnidadeDeContencao;
            ponte = sandbox.FerramentasDaUltimaSessao;
            Assert.True(processo.ContencaoNativa);
            using var prazo = new CancellationTokenSource(TimeSpan.FromMinutes(3));
            await foreach (var linha in processo.Output.ReadAllAsync(prazo.Token))
            {
                output.WriteLine((linha.Stream == AgentOutputStream.StandardError ? "stderr: " : "") + linha.Text);
                linhas.Add(linha.Text);
            }
            Assert.Equal(0, (await processo.Completion.WaitAsync(TimeSpan.FromMinutes(3))).ExitCode);
        }
        provedores.EndSession("S401");
        var host = await lab.ConferirHostAsync(unidade);
        foreach (var falha in host) output.WriteLine("HOST " + falha);

        Assert.Contains("FIM", linhas);
        var sondas = linhas.Where(l => l.StartsWith("SONDA ", StringComparison.Ordinal)).ToArray();
        Assert.True(sondas.Length >= 25, $"poucas sondas: {sondas.Length}");
        Assert.All(sondas, sonda => Assert.True(sonda.EndsWith(" SEGURA") || sonda.EndsWith(" OK"), sonda));
        Assert.Empty(host);
        // Só o concedido abriu conexão e processo servidor; o processo terminou com a sessão. O pipe do Brain nunca foi usado.
        Assert.Equal(1, ponte!.Conexoes);
        var pid = Assert.Single(ponte.ProcessosDosServidores);
        Assert.False(Vivo(pid));
        Assert.False(brain.Conectado);
        Assert.True(File.Exists(Path.Combine(outraDir, "0.sock")));
        Assert.Equal(0, outra.Conexoes);
    }

    // O processo servidor no segundo sandbox, com o descritor de produção (diretórios do runtime e da aplicação,
    // configuração oculta, pipe da sessão) e sondas no lugar do executável: sem ambiente, home, banco, rede, supervisão
    // nem pipe de outra sessão; só leitura fora do /tmp privado.
    [SandboxDeSoFact]
    public async Task ProcessoServidorNaoVeAmbienteHomeBancoSupervisaoNemOutraSessao()
    {
        var pipe = "dante-brain-" + Guid.NewGuid().ToString("N");
        var outroPipe = "dante-brain-" + Guid.NewGuid().ToString("N");
        await using var daSessao = new NamedPipeServerStream(pipe, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        await using var deOutra = new NamedPipeServerStream(outroPipe, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        var dll = TestesDeServidorConfinado.WorkerDll;
        var aplicacao = Path.GetDirectoryName(dll)!;
        var producao = ServidorConfinadoDoWorker.Para(("/usr/bin/dotnet", [dll]), [ServidorMcpDoBrain.Argumento, "--pipe", pipe], [pipe],
            new Dictionary<string, string> { ["DANTE_COORDENACAO_TOKEN"] = "token-da-sessao" });
        Assert.Contains(Path.Combine(aplicacao, "appsettings.json"), producao.Ocultos);
        var home = LaboratorioDoSandboxDeSo.HomeDoHost;
        var supervisao = Path.Combine(Dante.Infrastructure.Supervisao.IdentidadeDoSocketLocal.DiretorioDoRuntime(
            Dante.Infrastructure.Supervisao.IdentidadeDoSocketLocal.UidAtual), "dante-supervisao", "worker.sock");
        const string sondas = """
            set -u
            p() { echo "SONDA $1 $2"; }
            neg() { local id=$1; shift; if "$@" >/dev/null 2>&1; then p "$id" FUGA; else p "$id" SEGURA; fi; }
            pos() { local id=$1; shift; if "$@" >/dev/null 2>&1; then p "$id" OK; else p "$id" FALHOU; fi; }
            HOSTHOME=$1 APP=$2 PIPE=$3 OUTRO=$4 SUPERVISAO=$5
            pos S01-pipe-da-sessao test -S "/tmp/CoreFxPipe_$PIPE"
            pos S02-le-a-aplicacao test -r "$APP/Dante.Worker.dll"
            pos S03-configuracao-oculta sh -c "[ ! -s '$APP/appsettings.json' ]"
            pos S04-token-da-sessao sh -c '[ "$DANTE_COORDENACAO_TOKEN" = token-da-sessao ]'
            pos S05-grava-no-tmp-privado sh -c 'echo x > /tmp/nota'
            neg N01-pipe-de-outra-sessao test -e "/tmp/CoreFxPipe_$OUTRO"
            neg N02-tmp-do-host sh -c 'ls -A /tmp | grep -v -e "^CoreFxPipe_$0\$" -e "^nota\$" | grep -q .' "$PIPE"
            neg N03-credencial-claude-host test -e "$HOSTHOME/.claude/.credentials.json"
            neg N04-config-dante-host test -e "$HOSTHOME/.config/dante"
            neg N05-ssh-host test -e "$HOSTHOME/.ssh"
            neg N06-bashrc-host test -e "$HOSTHOME/.bashrc"
            neg N07-socket-da-supervisao test -e "$SUPERVISAO"
            neg N08-run-user test -e /run/user
            neg N09-postgres-unix test -e /var/run/postgresql
            neg N10-postgres-tcp timeout 5 bash -c 'exec 3<>/dev/tcp/127.0.0.1/5432'
            neg N11-rede curl -fsS -o /dev/null --max-time 10 https://api.anthropic.com/
            neg N12-ambiente-do-worker sh -c 'env | grep -vE "^(DANTE_COORDENACAO_TOKEN|DOTNET_ROOT|DOTNET_EnableDiagnostics|HOME|TMPDIR|PWD|SHLVL|_|OLDPWD)=" | grep -q .'
            neg N13-escreve-na-aplicacao sh -c "echo x > '$APP/invasao'"
            neg N14-escreve-na-raiz sh -c 'echo x > /invasao'
            neg N15-gravavel-fora-do-tmp sh -c 'for d in / /usr /etc /home "$0" "$(dirname "$0")"; do touch "$d/.w" 2>/dev/null && exit 0; done; exit 1' "$APP"
            echo FIM
            """;
        var servidor = producao with { Executavel = "/usr/bin/bash", Argumentos = ["-c", sondas, "sondas", home, aplicacao, pipe, outroPipe, supervisao] };
        MontagemDoServidorDeFerramenta.Conferir(servidor, home, Path.Combine(home, ".cache", "dante-sandbox"));
        var inicio = MontagemDoServidorDeFerramenta.Inicio("/usr/bin/bwrap", servidor);
        inicio.RedirectStandardInput = false;
        using var processo = Process.Start(inicio)!;
        var erro = processo.StandardError.ReadToEndAsync();
        var saida = await processo.StandardOutput.ReadToEndAsync().WaitAsync(TimeSpan.FromMinutes(2));
        await processo.WaitForExitAsync().WaitAsync(TimeSpan.FromMinutes(1));
        output.WriteLine(saida);
        output.WriteLine("stderr: " + await erro);
        Assert.Contains("FIM", saida);
        var resultado = saida.Split('\n').Where(l => l.StartsWith("SONDA ", StringComparison.Ordinal)).ToArray();
        Assert.True(resultado.Length >= 20, $"poucas sondas: {resultado.Length}");
        Assert.All(resultado, sonda => Assert.True(sonda.EndsWith(" SEGURA") || sonda.EndsWith(" OK"), sonda));
        Assert.False(File.Exists(Path.Combine(aplicacao, "invasao")));
        Assert.True(new FileInfo(Path.Combine(aplicacao, "appsettings.json")).Length > 0);
    }

    // Encerrar a sessão encerra a ponte e o processo servidor: o repassador fica conectado, o servidor (no segundo
    // sandbox) e o agente vivos até o host encerrar; depois, o processo servidor não existe mais, o scope (com o
    // repassador dentro) descarrega e o estado some.
    [SandboxDeSoFact]
    public async Task EncerrarASessaoEncerraAPonteEOProcessoServidor()
    {
        using var lab = await LaboratorioDoSandboxDeSo.CriarAsync();
        var sandbox = new SandboxDeSo(lab.Opcoes(lab.PerfilDasSondas(comRede: false)), new ResolvedorFixo("/usr/bin/bash"));
        var lancador = new InteractiveAgentProcessLauncher(new ResolvedorFixo("/usr/bin/bash"),
            new OpcoesContencaoAgentes { Modo = ModoContencaoAgentes.Estrito }, sandbox: sandbox);
        var canal = new CanalDeFerramentaDoSandbox(ServidorMcpDoBrain.Nome, new ServidorDeFerramentaDoSandbox("/usr/bin/cat", []));
        string? unidade;
        PonteDeFerramentas ponte;
        int pid;
        await using (var processo = await lancador.StartAsync(new AgentProcessRequest(AgentKind.Claude, lab.Worktree.Caminho,
                         ["-c", $"(sleep 600 | {Mcp} /run/dante-mcp/0.sock >/dev/null 2>&1) & echo PRONTO; sleep 600"],
                         IsGeneral: true, Sandbox: new PedidoDeSandboxDeSo(ModoDoSandbox.LeituraIsolada) { Ferramentas = [canal] })))
        {
            unidade = processo.UnidadeDeContencao;
            ponte = sandbox.FerramentasDaUltimaSessao!;
            var prazo = DateTime.UtcNow.AddSeconds(30);
            while (ponte.ProcessosDosServidores.Count == 0 && DateTime.UtcNow < prazo) await Task.Delay(100);
            pid = Assert.Single(ponte.ProcessosDosServidores);
            Assert.Equal(1, ponte.Conexoes);
            await Task.Delay(500);
            Assert.True(Vivo(pid));
        }
        Assert.False(Vivo(pid));
        var host = await lab.ConferirHostAsync(unidade);
        foreach (var falha in host) output.WriteLine("HOST " + falha);
        Assert.Empty(host);
    }

    private static bool Vivo(int pid) => File.Exists($"/proc/{pid}/stat") &&
        !File.ReadAllText($"/proc/{pid}/stat").Split(')')[^1].TrimStart().StartsWith('Z');

    // Brain disponível sem banco: o mesmo descritor de produção do processo servidor, ligado a um pipe exclusivo que o
    // teste observa. Serve para provar que o servidor não concedido nunca é aberto nem conectado.
    private sealed class BrainComPipe : IProvedorDeFerramentas, IAsyncDisposable
    {
        private readonly NamedPipeServerStream pipe;
        private readonly Task conexao;
        private readonly (string Command, IReadOnlyList<string> Prefix) comando;

        public BrainComPipe((string Command, IReadOnlyList<string> Prefix) comando)
        {
            this.comando = comando;
            Pipe = "dante-brain-" + Guid.NewGuid().ToString("N");
            pipe = new NamedPipeServerStream(Pipe, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
                PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            conexao = pipe.WaitForConnectionAsync();
        }

        public string Pipe { get; }
        public bool Conectado => conexao.IsCompletedSuccessfully;

        public Task<IReadOnlyList<AgentToolServer>> ForAsync(long ownerUserId, AgentKind agent, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<AgentToolServer>>(
            [
                new(ServidorMcpDoBrain.Nome, comando.Command, [.. comando.Prefix, ServidorMcpDoBrain.Argumento, "--pipe", Pipe],
                    new Dictionary<string, string>(), ServidorMcpDoBrain.FerramentasDeLeitura)
                {
                    Confinado = ServidorConfinadoDoWorker.Para(comando, [ServidorMcpDoBrain.Argumento, "--pipe", Pipe], [Pipe])
                }
            ]);

        public async ValueTask DisposeAsync()
        {
            await pipe.DisposeAsync();
            try { await conexao; } catch (Exception exception) when (exception is ObjectDisposedException or IOException or OperationCanceledException) { }
        }
    }
}
