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

    public async Task<IReadOnlyList<IssueDaEsteira>> ListarDaCadeiaAsync(Guid idAutorizacao, CancellationToken cancellationToken = default) =>
        await DbSet.FromSql($"""
            WITH RECURSIVE cadeia AS (
                SELECT id, substitui FROM orquestracao.autorizacoes_previas WHERE id = {idAutorizacao}
                UNION
                SELECT p.id, p.substitui FROM orquestracao.autorizacoes_previas p JOIN cadeia c ON p.id = c.substitui)
            SELECT i.*, i.xmin FROM orquestracao.issues_da_esteira i JOIN cadeia c ON c.id = i.id_autorizacao
            """).ToListAsync(cancellationToken);

    public async Task<IReadOnlyList<IssueDaEsteira>> ListarDoProjetoAsync(string alias, CancellationToken cancellationToken = default) =>
        await DbSet.Where(x => x.Alias == alias).OrderBy(x => x.CriadaEm).ToListAsync(cancellationToken);

    public async Task<IReadOnlyList<IssueDaEsteira>> ListarEmAndamentoAsync(CancellationToken cancellationToken = default) =>
        await DbSet.Where(x => x.Estado == EstadoDaIssueDaEsteira.EmAndamento).OrderBy(x => x.CriadaEm).ToListAsync(cancellationToken);
}
