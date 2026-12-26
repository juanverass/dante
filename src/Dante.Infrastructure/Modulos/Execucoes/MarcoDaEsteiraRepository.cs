using Dante.Application.Execucoes;
using Dante.Domain.Execucoes;
using Dante.Infrastructure.Data.Orquestracao;
using Dante.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Dante.Infrastructure.Modulos.Execucoes;

public sealed class MarcoDaEsteiraRepository(OrquestracaoDbContext context)
    : Repository<MarcoDaEsteira>(context), IMarcoDaEsteiraRepository
{
    public Task<MarcoDaEsteira?> UltimoAsync(TipoDeMarcoDaEsteira tipo, string? alias, Guid? idIssueDaEsteira,
        DateTimeOffset? ate = null, CancellationToken cancellationToken = default)
    {
        var consulta = DbSet.AsNoTracking().Where(m => m.Tipo == tipo);
        if (ate is { } limite)
        {
            var utc = limite.ToUniversalTime();
            consulta = consulta.Where(m => m.Quando <= utc);
        }
        if (alias is not null) consulta = consulta.Where(m => m.Alias == alias);
        if (idIssueDaEsteira is not null) consulta = consulta.Where(m => m.IdIssueDaEsteira == idIssueDaEsteira);
        return consulta.OrderByDescending(m => m.Quando).ThenByDescending(m => m.Id).FirstOrDefaultAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<MarcoDaEsteira>> UltimaSelecaoAsync(string alias, DateTimeOffset? ate = null,
        CancellationToken cancellationToken = default)
    {
        var doProjeto = DbSet.AsNoTracking().Where(m => m.Tipo == TipoDeMarcoDaEsteira.MotivoDaSelecao && m.Alias == alias);
        if (ate is { } limite)
        {
            var utc = limite.ToUniversalTime();
            doProjeto = doProjeto.Where(m => m.Quando <= utc);
        }
        var ultimo = await doProjeto.Select(m => (DateTimeOffset?)m.Quando).MaxAsync(cancellationToken);
        return ultimo is { } quando ? await doProjeto.Where(m => m.Quando == quando).ToListAsync(cancellationToken) : [];
    }

    public async Task<IReadOnlyList<MarcoDaEsteira>> UltimasSelecoesAsync(CancellationToken cancellationToken = default) =>
        await DbSet.FromSql($"""
            SELECT DISTINCT ON (m.alias) m.*, m.xmin FROM orquestracao.marcos_da_esteira m
            WHERE m.tipo = {(int)TipoDeMarcoDaEsteira.MotivoDaSelecao}
            ORDER BY m.alias, m.quando DESC, m.id DESC
            """).AsNoTracking().ToListAsync(cancellationToken);

    public Task<bool> ExisteCiVerdeAsync(string alias, int pullRequest, string head, CancellationToken cancellationToken = default)
    {
        var sha = head.ToLowerInvariant();
        return DbSet.AnyAsync(m => m.Tipo == TipoDeMarcoDaEsteira.CiVerde && m.Alias == alias && m.PullRequest == pullRequest &&
            m.Head == sha, cancellationToken);
    }
}
