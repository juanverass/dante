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

    public async Task<IReadOnlyList<AutorizacaoPrevia>> ListarDoDonoAsync(string canal, long idDoDono, int limite,
        CancellationToken cancellationToken = default) =>
        await DbSet.Where(x => x.CanalDoDono == canal && x.IdDoDono == idDoDono).OrderByDescending(x => x.CriadaEm).Take(limite)
            .ToListAsync(cancellationToken);
}
