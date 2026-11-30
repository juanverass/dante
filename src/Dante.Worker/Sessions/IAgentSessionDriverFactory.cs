using Dante.Infrastructure.Agentes;
using Dante.Worker.Attachments;

namespace Dante.Worker.Sessions;

// Every session gets a fresh driver: one driver instance owns one agent process (AD-15).
public interface IAgentSessionDriverFactory
{
    IAgentSessionDriver Create(AgentKind agent);
}

// With a media preparer, every driver is wrapped so audio and video reach the agent as transcript and frames (#96).
// The host's write authorization (AD-79) reaches the Claude driver, which also checks the launcher's OS sandbox.
public sealed class AgentSessionDriverFactory(IInteractiveAgentProcessLauncher launcher, MediaPreparer? media = null,
    Dante.Application.Agentes.ConfinamentoDeEscrita? confinamento = null)
    : IAgentSessionDriverFactory
{
    public IAgentSessionDriver Create(AgentKind agent)
    {
        IAgentSessionDriver driver = agent switch
        {
            AgentKind.Claude => new ClaudeSessionDriver(launcher, confinamento: confinamento),
            AgentKind.Codex => new CodexSessionDriver(launcher),
            _ => throw new ArgumentOutOfRangeException(nameof(agent), agent, "Agente sem driver interativo.")
        };
        return media is null ? driver : new MediaPreparingSessionDriver(driver, media);
    }
}
