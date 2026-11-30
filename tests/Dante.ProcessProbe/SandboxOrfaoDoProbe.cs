using Dante.Infrastructure.Agentes;
using Dante.Infrastructure.Agentes.Sandbox;

namespace Dante.ProcessProbe;

// #343: um "Worker" mínimo que abre uma sessão no sandbox de SO real (bubblewrap no scope estrito da AD-63) e fica vivo
// até ser morto. O teste o mata com SIGKILL no meio da sessão, confere que o scope sobreviveu (sem --die-with-parent,
// AD-78) e que a reconciliação do Worker seguinte o para e remove o estado.
// args: raiz-do-estado worktree home-do-host executável (o "agente"; recebe -c "echo pronto; exec sleep 600").
[System.Runtime.Versioning.SupportedOSPlatform("linux")]
internal static class SandboxOrfaoDoProbe
{
    internal static async Task<int> RunAsync(string[] args)
    {
        var opcoes = new OpcoesSandboxDeSo
        {
            RaizDoEstado = args[1], HomeDoHost = args[3],
            Provedores = new Dictionary<Dante.Domain.Agentes.AgentKind, PerfilDeSandboxDoProvedor>
            {
                [Dante.Domain.Agentes.AgentKind.Claude] = new()
                {
                    NomeDoExecutavel = Path.GetFileName(args[4]),
                    Limites = new LimitesDoSandbox(TimeSpan.FromMinutes(10), 256L * 1024 * 1024, 64)
                }
            }
        };
        var resolvedor = new Fixo(args[4]);
        var lancador = new InteractiveAgentProcessLauncher(resolvedor, new OpcoesContencaoAgentes { Modo = ModoContencaoAgentes.Estrito },
            sandbox: new SandboxDeSo(opcoes, resolvedor));
        var agente = await lancador.StartAsync(new AgentProcessRequest(Dante.Domain.Agentes.AgentKind.Claude, args[2],
            ["-c", "echo pronto; exec sleep 600"], EnvironmentVariables: new Dictionary<string, string>(),
            Sandbox: new PedidoDeSandboxDeSo(ModoDoSandbox.Escrita)));
        var linha = await agente.Output.ReadAsync();
        Console.WriteLine("unidade:" + agente.UnidadeDeContencao + " agente:" + linha.Text);
        await Task.Delay(Timeout.Infinite);
        return 0;
    }

    private sealed class Fixo(string executavel) : IAgentExecutableResolver
    {
        public string? Resolve(Dante.Domain.Agentes.AgentKind agent) => executavel;
    }
}
