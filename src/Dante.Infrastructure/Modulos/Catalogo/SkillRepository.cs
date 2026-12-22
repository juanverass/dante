using Dante.Application.Catalogo;
using Dante.Domain.Catalogo;
using Dante.Infrastructure.Data.Catalogo;
using Dante.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Dante.Infrastructure.Modulos.Catalogo;

public sealed class SkillRepository(CatalogoDbContext context) : Repository<Skill>(context), ISkillRepository
{
    public Task<Skill?> ObterPorNomeAsync(string nome, CancellationToken cancellationToken = default) =>
        DbSet.SingleOrDefaultAsync(x => x.Nome == nome, cancellationToken);

    // Sem rastreio: o EF materializa do banco em vez de devolver a instância já rastreada com o estado antigo.
    public Task<Skill?> ObterEstadoGravadoPorNomeAsync(string nome, CancellationToken cancellationToken = default) =>
        DbSet.AsNoTracking().SingleOrDefaultAsync(x => x.Nome == nome, cancellationToken);

    public async Task<IReadOnlyList<Skill>> ListarAsync(CancellationToken cancellationToken = default) =>
        await DbSet.OrderBy(x => x.Nome).ToListAsync(cancellationToken);
}
