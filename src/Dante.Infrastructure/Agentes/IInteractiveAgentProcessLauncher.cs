namespace Dante.Infrastructure.Agentes;

// Legado movido do Worker na #167: o nome em inglês fica até a migração explícita (AD-38).
public interface IInteractiveAgentProcessLauncher
{
    // Throws AgentProcessStartException when the process cannot start. redactOutput is applied to every
    // stdout/stderr line before it leaves the process wrapper.
    Task<InteractiveAgentProcess> StartAsync(
        AgentProcessRequest request,
        Func<string, string>? redactOutput = null,
        CancellationToken cancellationToken = default);

    // Atende pedidos com sandbox de SO para o provider (#341): há SandboxDeSo com perfil dele e contenção estrita.
    // Os drivers usam isto para recusar antes de qualquer processo uma sessão confinada que o lançador não atende.
    bool SuportaSandboxDeSo(Dante.Domain.Agentes.AgentKind agente) => false;

    // Atende a escrita isolada na área de trabalho (#414, AD-107) para o provider: o sandbox de SO, as áreas configuradas
    // e um perfil que entrega credencial ao agente. Perfil sem credencial (Nenhuma) é só para sondas locais, lançadas
    // direto pelo sandbox; a sessão de produção recusa antes de lançar a CLI.
    bool SuportaEscritaIsoladaNoSandbox(Dante.Domain.Agentes.AgentKind agente) => false;

    // Trecho do prompt do implementador com as ferramentas de build do projeto no sandbox (#463, AD-146): nulo quando o
    // lançador não atende sandbox para o provider ou o projeto não tem seção.
    string? InstrucoesDoProjetoNoSandbox(Dante.Domain.Agentes.AgentKind agente, string projeto) => null;
}
