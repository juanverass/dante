namespace Dante.Domain.Automacao;

// Limites congelados na versão (AD-118): execuções por dia (no dia local do fuso do gatilho), custo em vagas de cada
// execução e fim da validade (exclusivo; nulo = sem fim).
public sealed record LimitesDaRotina(int ExecucoesPorDia, int CustoEmVagas, DateTimeOffset? ValidaAte = null);
