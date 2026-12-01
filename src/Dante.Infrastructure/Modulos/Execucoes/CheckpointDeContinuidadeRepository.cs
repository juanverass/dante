using Dante.Application.Execucoes;
using Dante.Domain.Execucoes;
using Dante.Infrastructure.Data.Orquestracao;
using Dante.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Dante.Infrastructure.Modulos.Execucoes;

public sealed class CheckpointDeContinuidadeRepository(OrquestracaoDbContext context)
    : Repository<CheckpointDeContinuidade>(context), ICheckpointDeContinuidadeRepository
{
    public async Task<IReadOnlyList<CheckpointDeContinuidade>> ListarDaExecucaoAsync(Guid idExecucao,
        CancellationToken cancellationToken = default) =>
        await DbSet.Where(x => x.IdExecucao == idExecucao).OrderBy(x => x.Numero).ToListAsync(cancellationToken);
}
