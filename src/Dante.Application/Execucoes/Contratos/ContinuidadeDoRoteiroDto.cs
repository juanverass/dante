using Dante.Domain.Execucoes;
using Dante.Domain.Grupos;

namespace Dante.Application.Execucoes;

// Estado da continuidade por cota de um Roteiro (#344) para consulta: política congelada na versão do grupo, quem é o
// implementador ativo, troca pendente, pausa e o checkpoint mais recente. Sem a política, o roteiro não tem continuidade.
public sealed record ContinuidadeDoRoteiroDto(PoliticaDeContinuidade Politica, string? PapelAtivo,
    EstadoDaContinuidade Estado, bool TrocaPendente, int Trocas, DateTimeOffset? AguardandoAte, string? Motivo,
    IReadOnlyList<CheckpointDeContinuidadeDto> Checkpoints)
{
    public CheckpointDeContinuidadeDto? UltimoCheckpoint => Checkpoints.Count == 0 ? null : Checkpoints[^1];
}
