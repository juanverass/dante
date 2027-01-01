namespace Dante.Domain.Execucoes;

// Etapa de escrita de execução nova sem worktree reservada, pronta e da própria execução (AD-68, AD-71), nem área de
// trabalho pronta dela (#414, AD-107). Quem executa recusa antes de qualquer processo; o checkout principal nunca é usado
// como alternativa.
public sealed class EscritaSemWorktreeException : InvalidOperationException
{
    public EscritaSemWorktreeException(string? detalhe = null)
        : base("Execução nova não escreve sem worktree reservada e validada" + (detalhe is null ? "." : $": {detalhe}"))
    {
    }

    private EscritaSemWorktreeException(string mensagem, bool _) : base(mensagem)
    {
    }

    // Recusa da escrita sem repositório: a área de trabalho da execução existe, mas não serve para esta etapa.
    public static EscritaSemWorktreeException NaArea(string detalhe) =>
        new($"Execução nova não escreve sem worktree ou área de trabalho pronta: {detalhe}.", true);
}
