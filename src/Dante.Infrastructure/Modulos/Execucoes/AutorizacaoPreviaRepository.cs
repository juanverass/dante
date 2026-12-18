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

    public async Task<IReadOnlyList<AutorizacaoPrevia>> ListarDoDonoAsync(IReadOnlyCollection<IdentidadeDeCanal> identidades,
        int limite, CancellationToken cancellationToken = default) =>
        await DbSet.Where(FiltroDeIdentidades.De<AutorizacaoPrevia>(identidades, x => x.CanalDoDono, x => x.IdDoDono)).OrderByDescending(x => x.CriadaEm).Take(limite)
            .ToListAsync(cancellationToken);
}
