using Dante.Domain.Execucoes;

namespace Dante.Application.Execucoes;

// Avaliação da continuidade por cota num passo de escrita (#344), feita sem transação (leituras de cota e da worktree):
// a decisão, as leituras resumidas, a saturação que um erro real de limite registra e o resumo da worktree para o
// checkpoint. Aplicada depois, sob posse.
public sealed record AvaliacaoDaContinuidadeDto(Guid IdEtapa, string? PapelDaEtapa, DecisaoDeContinuidade Decisao,
    string Leituras, string? PapelSaturado, DateTimeOffset? SaturadoAte, string? ErroDeLimite, ResumoDaWorktreeDto? Worktree)
{
    // O passo segue com o mesmo papel e o trabalho continua: nada a trocar, pausar nem bloquear.
    public bool MantemOPasso => Decisao.Tipo == TipoDeDecisaoDeContinuidade.Executar && Decisao.Papel == PapelDaEtapa &&
        ErroDeLimite is null;
}
