using Dante.Application.Catalogo;
using Dante.Domain.Catalogo;
using Dante.Infrastructure.Data.Catalogo;
using Dante.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Dante.Infrastructure.Modulos.Catalogo;

public sealed class AtivacaoDeVersaoDaSkillRepository(CatalogoDbContext context)
    : Repository<AtivacaoDeVersaoDaSkill>(context), IAtivacaoDeVersaoDaSkillRepository
{
    public async Task<IReadOnlyList<AtivacaoDeVersaoDaSkill>> ListarDaSkillAsync(Guid idSkill,
        CancellationToken cancellationToken = default) =>
        await DbSet.Where(x => x.IdSkill == idSkill).OrderBy(x => x.Em).ToListAsync(cancellationToken);
}
