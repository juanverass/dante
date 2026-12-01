namespace Dante.Application.Execucoes;

// Worktree principal de uma execução no momento de um checkpoint de continuidade (#344): reserva, repositório, branch,
// SHA base e as alterações ainda não commitadas (hash canônico e arquivos relativos), sem conteúdo nem diretório.
public sealed record ResumoDaWorktreeDto(Guid IdReserva, string Alias, string Branch, string ShaBase, string? Hash,
    IReadOnlyList<string> Arquivos);
