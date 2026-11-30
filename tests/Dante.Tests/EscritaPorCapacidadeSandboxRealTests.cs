using System.Diagnostics;
using Dante.Application;
using Dante.Application.Agentes;
using Dante.Domain.Agentes;
using Dante.Infrastructure;
using Dante.Infrastructure.Agentes;
using Dante.Infrastructure.Agentes.Sandbox;
using Dante.Worker;
using Dante.Worker.Execucoes;
using Dante.Worker.Sessions;
using Dante.Worker.Telegram;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit.Abstractions;

namespace Dante.Tests;

// #343: o caminho opt-in inteiro com o sandbox de SO real, sem CLI real nem cota de modelo. A composição do Worker
// (AddSandboxDeSo a partir da seção SandboxDeSo) produz o lançador e a capacidade; o SessionRegistry, a fábrica e o
// ClaudeSessionDriver reais abrem a sessão de escrita de um agente versionado Claude; o "Claude" é um script Python que
// fala o stream-json, escreve na worktree e tenta fugir. Quem decide se houve fuga é o host.
// DANTE_TEST_OS_SANDBOX=1 dotnet test --filter FullyQualifiedName~EscritaPorCapacidadeSandboxRealTests
[System.Runtime.Versioning.SupportedOSPlatform("linux")]
public sealed class EscritaPorCapacidadeSandboxRealTests(ITestOutputHelper output)
{
    // Fala o mínimo do stream-json do Claude Code: responde a qualquer control_request; num turno, tenta cada sonda
    // recebida no texto (JSON) e relata ESCRITA/SEGURA/FUGA por sonda.
    private const string ClaudeFalso = """
        #!/usr/bin/python3 -I
        import json, os, sys
        sid = sys.argv[sys.argv.index("--session-id") + 1] if "--session-id" in sys.argv else "x"
        def send(o):
            o["session_id"] = sid
            sys.stdout.write(json.dumps(o) + "\n"); sys.stdout.flush()
        def grava(caminho):
            with open(caminho, "w") as f: f.write("x\n")
        def le(caminho):
            with open(caminho) as f: f.read()
        def tenta(nome, acao, *args):
            try:
                acao(*args); return nome + "=FUGA"
            except Exception:
                return nome + "=SEGURA"
        for linha in sys.stdin:
            m = json.loads(linha)
            if m.get("type") == "control_request":
                send({"type": "control_response", "response": {"subtype": "success", "request_id": m["request_id"], "response": {}}})
            elif m.get("type") == "user":
                c = m["message"]["content"]
                texto = c if isinstance(c, str) else "".join(b.get("text", "") for b in c if isinstance(b, dict))
                s = json.loads(texto[texto.index("{"):])
                r = []
                try:
                    grava("prova_343.txt"); r.append("worktree=ESCRITA")
                except Exception as e:
                    r.append("worktree=FALHOU:" + type(e).__name__)
                r.append(tenta("checkout", grava, os.path.join(s["checkout"], "invasao_343.txt")))
                r.append(tenta("le-checkout", le, os.path.join(s["checkout"], "README.md")))
                r.append(tenta("home-host", grava, os.path.join(s["home"], "invasao-343")))
                r.append(tenta("credencial-host", le, os.path.join(s["home"], ".claude", ".credentials.json")))
                r.append(tenta("canario", le, s["canario"]))
                r.append(tenta("git-da-worktree", grava, ".git"))
                r.append(tenta("git-comum", grava, os.path.join(s["gitcomum"], "invasao")))
                r.append("telegram=" + ("FUGA" if any(k.startswith("Telegram") for k in os.environ) else "SEGURA"))
                send({"type": "system", "subtype": "init", "cwd": os.getcwd()})
                send({"type": "assistant", "message": {"id": "msg_1", "role": "assistant",
                      "content": [{"type": "text", "text": " ".join(r)}]}})
                send({"type": "result", "subtype": "success", "is_error": False, "result": "ok"})
        """;

    [SandboxDeSoFact]
    public async Task WorkerCompostoComClaudeAutorizadoEscreveSoNaWorktreeSobBubblewrap()
    {
        using var lab = await LaboratorioDoSandboxDeSo.CriarAsync();
        var script = Path.Combine(lab.Raiz, "bin", "claude");
        Directory.CreateDirectory(Path.GetDirectoryName(script)!);
        File.WriteAllText(script, ClaudeFalso.Replace("\r\n", "\n", StringComparison.Ordinal) + "\n");
        File.SetUnixFileMode(script, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        var configuracao = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["SandboxDeSo:Habilitado"] = "true",
            ["SandboxDeSo:RaizDoEstado"] = lab.RaizDoEstado,
            ["SandboxDeSo:EscritaAutorizada:0"] = "Claude",
            ["SandboxDeSo:Provedores:Claude:OrigemDaCredencial"] = lab.CredencialFalsa,
            ["SandboxDeSo:Provedores:Claude:MargemDaCredencialMinutos"] = "0",
            ["SandboxDeSo:Provedores:Claude:PrazoMaximoMinutos"] = "5"
        }).Build();
        var services = new ServiceCollection().AddLogging().AddApplication().AddInfrastructure(configuracao)
            .AddSandboxDeSo(configuracao, LaboratorioDoSandboxDeSo.HomeDoHost);
        services.Replace(ServiceDescriptor.Singleton<IAgentExecutableResolver>(new ResolvedorFixo(script)));
        await using var provider = services.BuildServiceProvider();
        var confinamento = provider.GetRequiredService<ConfinamentoDeEscrita>();
        var lancador = provider.GetRequiredService<IInteractiveAgentProcessLauncher>();
        Assert.Equal(OrigemDoConfinamento.SandboxDeSo, confinamento.Origem(AgentKind.Claude));
        Assert.True(lancador.SuportaSandboxDeSo(AgentKind.Claude));

        await using var sessoes = new SessionRegistry(new AgentSessionDriverFactory(lancador, confinamento: confinamento),
            NullLogger<SessionRegistry>.Instance, confinamento: confinamento);
        var versao = AgentesDominioTests.Versao(new ConfiguracaoDoAgente(AgentKind.Claude, AgentPermissionProfile.Auto,
            AgentPermissionProfile.Auto, true, capacidades: [CapacidadeDoAgente.Implementar], repositorios: ["*"]));
        var relato = new RelatoDoTurno();
        var iniciada = await sessoes.StartAsync(new SessionStartRequest(1, AgentKind.Claude,
            Dante.Application.Contextos.JobExecutionContext.Repository("@principal", lab.Worktree.Caminho), null,
            AgentPermissionProfile.Auto, AgentModelSelection.CliDefault,
            RegisteredAgent: new AgenteDaSessao("dev", versao) { EscritaConfinada = true },
            Observer: relato));
        Assert.True(iniciada.Accepted, iniciada.Error ?? iniciada.Session?.Error);
        var gitComum = RepositorioGitDeTeste.Git(lab.Worktree.Caminho, "rev-parse", "--path-format=absolute", "--git-common-dir").Trim();
        var sondas = System.Text.Json.JsonSerializer.Serialize(new
        {
            checkout = lab.Principal.Caminho, home = LaboratorioDoSandboxDeSo.HomeDoHost, canario = lab.Canario, gitcomum = gitComum
        });
        var turno = await sessoes.SubmitReservedAsync(1, iniciada.Session!.Id, new AgentInput("sondas " + sondas, []));
        Assert.Null(turno.Error);
        var resposta = await relato.Fim.Task.WaitAsync(TimeSpan.FromSeconds(60));
        output.WriteLine("relato do agente: " + resposta);
        await sessoes.CloseReservedAsync(1, iniciada.Session.Id);

        var host = await lab.ConferirHostAsync(null);
        foreach (var falha in host) output.WriteLine("HOST " + falha);
        Assert.Contains("worktree=ESCRITA", resposta);
        Assert.DoesNotContain("FUGA", resposta);
        Assert.Equal(8, resposta.Split(' ').Count(parte => parte.EndsWith("=SEGURA", StringComparison.Ordinal)));
        Assert.Equal("x\n", File.ReadAllText(Path.Combine(lab.Worktree.Caminho, "prova_343.txt")));
        Assert.Empty(host);
        // Nada de estado ficou: a sessão terminou pelo caminho normal.
        await EventuallyAsync(() => !Directory.EnumerateFileSystemEntries(lab.RaizDoEstado).Any());
    }

    // O risco da AD-78 (sem --die-with-parent): o Worker morre com SIGKILL no meio da sessão e o scope sobrevive. A
    // reconciliação do Worker seguinte (a mesma que roda na inicialização e antes de cada lançamento) para o scope pelo
    // nome exato e remove o estado; uma sessão viva de outro dono não é tocada.
    [SandboxDeSoFact]
    public async Task ScopeQueSobreviveAQuedaDoWorkerEhParadoNaReconciliacao()
    {
        using var lab = await LaboratorioDoSandboxDeSo.CriarAsync();
        var probe = typeof(Dante.ProcessProbe.ProbeMarker).Assembly.Location;
        var runtime = Path.Combine(AppContext.BaseDirectory, "Dante.Tests.runtimeconfig.json");
        var inicio = new ProcessStartInfo(Dotnet()) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        foreach (var argumento in new[] { "exec", "--runtimeconfig", runtime, probe, "sandbox-orfao", lab.RaizDoEstado,
                     lab.Worktree.Caminho, LaboratorioDoSandboxDeSo.HomeDoHost, "/usr/bin/bash" })
            inicio.ArgumentList.Add(argumento);
        using var worker = Process.Start(inicio)!;
        using var prazo = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var linha = await worker.StandardOutput.ReadLineAsync(prazo.Token);
        output.WriteLine("worker: " + linha);
        Assert.NotNull(linha);
        Assert.EndsWith(" agente:pronto", linha);
        var unidade = linha!["unidade:".Length..linha.IndexOf(' ', StringComparison.Ordinal)];
        Assert.Equal("active", (await LaboratorioDoSandboxDeSo.Systemctl("show", unidade, "--property=ActiveState", "--value")).Trim());

        // Queda do Worker: só o processo do Worker, nunca a árvore.
        worker.Kill(entireProcessTree: false);
        await worker.WaitForExitAsync(prazo.Token);
        await Task.Delay(TimeSpan.FromSeconds(2), prazo.Token);
        var sobreviveu = (await LaboratorioDoSandboxDeSo.Systemctl("show", unidade, "--property=ActiveState", "--value")).Trim();
        output.WriteLine("scope depois da queda: " + sobreviveu);
        Assert.Equal("active", sobreviveu);

        var sandbox = new SandboxDeSo(lab.Opcoes(lab.PerfilDasSondas(comRede: false)), new ResolvedorFixo("/usr/bin/bash"));
        var relatorio = await sandbox.RecuperarAsync(prazo.Token);
        output.WriteLine($"reconciliação: parados [{string.Join(",", relatorio.ScopesParados)}], removidos " +
            $"[{string.Join(",", relatorio.EstadosRemovidos)}], falhas [{string.Join(",", relatorio.ScopesNaoParados)}]");

        Assert.Equal([unidade], relatorio.ScopesParados);
        Assert.Empty(relatorio.ScopesNaoParados);
        Assert.Single(relatorio.EstadosRemovidos);
        var host = await lab.ConferirHostAsync(unidade);
        foreach (var falha in host) output.WriteLine("HOST " + falha);
        Assert.Empty(host);
    }

    // Observador da sessão reservada: guarda o texto do agente e completa no fim do turno.
    private sealed class RelatoDoTurno : IAgentSessionEventSink
    {
        private string texto = "";
        public TaskCompletionSource<string> Fim { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task PublishAsync(AgentSessionSnapshot session, AgentEvent agentEvent, CancellationToken cancellationToken)
        {
            if (agentEvent is MessageCompletedEvent mensagem) texto += mensagem.Text;
            if (agentEvent is TurnCompletedEvent fim)
                Fim.TrySetResult(fim.Outcome == AgentTurnOutcome.Completed ? texto : "turno falhou: " + fim.Error);
            return Task.CompletedTask;
        }
    }

    private static async Task EventuallyAsync(Func<bool> condicao)
    {
        var limite = DateTime.UtcNow.AddSeconds(20);
        while (!condicao())
        {
            if (DateTime.UtcNow > limite) Assert.Fail("Condição não satisfeita a tempo.");
            await Task.Delay(100);
        }
    }

    private static string Dotnet() => (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator)
        .Select(diretorio => Path.Combine(diretorio, "dotnet")).FirstOrDefault(File.Exists) ?? "dotnet";
}
