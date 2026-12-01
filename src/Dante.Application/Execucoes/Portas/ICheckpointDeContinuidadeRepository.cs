using Dante.Application.Comum;
using Dante.Domain.Execucoes;

namespace Dante.Application.Execucoes;

// Checkpoints de handoff da continuidade por cota (#344): imutáveis (trigger), numerados por execução.
public interface ICheckpointDeContinuidadeRepository : IRepository<CheckpointDeContinuidade>
{
    Task<IReadOnlyList<CheckpointDeContinuidade>> ListarDaExecucaoAsync(Guid idExecucao,
        CancellationToken cancellationToken = default);
}
