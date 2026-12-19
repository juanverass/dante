namespace Dante.Application.Execucoes;

// Validação que o host não conseguiu rodar (#469, AD-148).
public readonly record struct EsperaDaValidacaoDto(int Tentativas, DateTimeOffset? Proxima);

public sealed record RevalidacaoDto(Guid IdExecucao, string HashDoArtefato, WorktreePlanejada Worktree, int Tentativa);
