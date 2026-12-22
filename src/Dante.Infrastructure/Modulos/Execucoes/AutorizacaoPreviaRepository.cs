using Dante.Application.Execucoes;
using Dante.Domain.Execucoes;
using Dante.Infrastructure.Data.Orquestracao;
using Dante.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Dante.Infrastructure.Modulos.Execucoes;

public sealed class AutorizacaoPreviaRepository(OrquestracaoDbContext context)
    : Repository<AutorizacaoPrevia>(context), IAutorizacaoPreviaRepository
{
    public async Task<IReadOnlyList<AutorizacaoPrevia>> ListarAtivasAsync(CancellationToken cancellationToken = default) =>
        await DbSet.Where(x => x.Estado == EstadoDaAutorizacaoPrevia.Ativa).OrderBy(x => x.Alias).ToListAsync(cancellationToken);

    public async Task<IReadOnlyList<AutorizacaoPrevia>> ListarEmVigorAsync(CancellationToken cancellationToken = default) =>
        await DbSet.Where(x => x.Estado == EstadoDaAutorizacaoPrevia.Ativa || x.Estado == EstadoDaAutorizacaoPrevia.Pausada)
            .OrderBy(x => x.Alias).ToListAsync(cancellationToken);

    public async Task<AutorizacaoPrevia?> ObterParaAtualizarAsync(Guid id, CancellationToken cancellationToken = default)
    {
        if (Context.Database.CurrentTransaction is null)
            throw new InvalidOperationException("Travar a autorização exige uma transação.");
        return (await DbSet.FromSql($"SELECT *, xmin FROM orquestracao.autorizacoes_previas WHERE id = {id} FOR UPDATE")
            .ToListAsync(cancellationToken)).SingleOrDefault();
    }

    public Task<AutorizacaoPrevia?> ObterEmVigorAsync(string alias, CancellationToken cancellationToken = default) =>
        DbSet.SingleOrDefaultAsync(x => x.Alias == alias &&
            (x.Estado == EstadoDaAutorizacaoPrevia.Ativa || x.Estado == EstadoDaAutorizacaoPrevia.Pausada), cancellationToken);

    public async Task<IReadOnlyList<AutorizacaoPrevia>> ListarDoDonoAsync(IReadOnlyCollection<IdentidadeDeCanal> identidades,
        int limite, CancellationToken cancellationToken = default) =>
        await DbSet.Where(FiltroDeIdentidades.De<AutorizacaoPrevia>(identidades, x => x.CanalDoDono, x => x.IdDoDono)).OrderByDescending(x => x.CriadaEm).Take(limite)
            .ToListAsync(cancellationToken);
}
