namespace Dante.Application.Execucoes;

// Espaço em disco para o trabalho das execuções (#469, AD-148): worktrees e estado da validação. Abaixo do mínimo do host, nada novo
// começa e nenhum resultado é julgado: build e Git falham por causa que não é do artefato.
public interface IEspacoDoHost
{
    // Nulo com espaço para começar; senão, o motivo exibível, sem caminho do host.
    string? Falta();

    // O disco acabou de fato, e o que falhou agora não diz nada sobre o artefato. Bem abaixo do mínimo para começar: o próprio build gasta a
    // diferença, e um erro real de compilação não pode virar espera sem fim.
    string? Esgotado();
}
