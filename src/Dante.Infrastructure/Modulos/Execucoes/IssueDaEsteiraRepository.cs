using Dante.Application.Execucoes;
using Dante.Domain.Execucoes;
using Dante.Infrastructure.Data.Orquestracao;
using Dante.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Dante.Infrastructure.Modulos.Execucoes;

public sealed class IssueDaEsteiraRepository(OrquestracaoDbContext context)
    : Repository<IssueDaEsteira>(context), IIssueDaEsteiraRepository
{
    public Task<IssueDaEsteira?> ObterDaExecucaoAsync(Guid idExecucao, CancellationToken cancellationToken = default) =>
        DbSet.SingleOrDefaultAsync(x => x.IdExecucao == idExecucao, cancellationToken);

    public async Task<IReadOnlyList<IssueDaEsteira>> ListarDaAutorizacaoAsync(Guid idAutorizacao,
        CancellationToken cancellationToken = default) =>
        await DbSet.Where(x => x.IdAutorizacao == idAutorizacao).OrderBy(x => x.CriadaEm).ToListAsync(cancellationToken);

    public async Task<IReadOnlyList<IssueDaEsteira>> ListarEmAndamentoAsync(CancellationToken cancellationToken = default) =>
        await DbSet.Where(x => x.Estado == EstadoDaIssueDaEsteira.EmAndamento).OrderBy(x => x.CriadaEm).ToListAsync(cancellationToken);
}
