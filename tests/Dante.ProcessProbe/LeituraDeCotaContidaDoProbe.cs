using Dante.Application.Uso;
using Dante.Domain.Agentes;
using Dante.Infrastructure.Agentes;
using Dante.Infrastructure.Contextos;
using Dante.Infrastructure.Uso;

namespace Dante.ProcessProbe;

// #381: a leitura de cota REAL da composição (UsageQuotaReader + InteractiveAgentProcessLauncher em contenção estrita,
// codex resolvido pelo PATH), num processo próprio para que o teste possa colocá-lo inteiro sob strace (um tracer só
// rastreia descendentes). Uma linha por leitura: "ok <sessão> <semana>" ou "falha <motivo>".
internal static class LeituraDeCotaContidaDoProbe
{
    public static async Task<int> AguardarBootstrapAsync(string marcador)
    {
        var alvo = new System.Diagnostics.ProcessStartInfo("/usr/bin/touch", [marcador]);
        alvo.Environment.Clear();
        var iniciado = await ContencaoSystemd.IniciarAsync(alvo, CancellationToken.None, async (bootstrap, _) =>
        {
            Console.WriteLine($"{bootstrap.PidBootstrap} {bootstrap.Unidade}");
            await Task.Delay(Timeout.Infinite);
        });
        iniciado.Processo.Dispose();
        return 1;
    }

    public static async Task<int> RunAsync(string[] args)
    {
        var repeticoes = args.Length > 1 ? int.Parse(args[1], System.Globalization.CultureInfo.InvariantCulture) : 1;
        var leitor = new UsageQuotaReader(new InteractiveAgentProcessLauncher(new AgentExecutableResolver()),
            new GeneralWorkspace());
        var falhas = 0;
        for (var i = 0; i < repeticoes; i++)
        {
            try
            {
                var relatorio = await leitor.ReadAsync(AgentKind.Codex);
                Console.WriteLine($"ok {relatorio.Session.Window?.UsedPercent} {relatorio.Weekly.Window?.UsedPercent}");
            }
            catch (UsageQueryException erro)
            {
                falhas++;
                Console.WriteLine($"falha {erro.Failure}");
            }
        }
        return falhas == 0 ? 0 : 1;
    }
}
