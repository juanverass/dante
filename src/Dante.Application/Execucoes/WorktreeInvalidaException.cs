namespace Dante.Application.Execucoes;

// Recusa de validação ou de criação de worktree (AD-71): nada é entregue ao agente e nada é apagado.
// A causa técnica, quando houver, fica como InnerException para o diagnóstico, fora da mensagem exibida (#458).
public sealed class WorktreeInvalidaException(string motivo, Exception? causa = null) : InvalidOperationException(motivo, causa);
