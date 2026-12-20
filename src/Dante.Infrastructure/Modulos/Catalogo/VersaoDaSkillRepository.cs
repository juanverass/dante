using Dante.Application.Catalogo;
using Dante.Domain.Catalogo;
using Dante.Infrastructure.Data.Catalogo;
using Dante.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Dante.Infrastructure.Modulos.Catalogo;

public sealed class VersaoDaSkillRepository(CatalogoDbContext context)
    : Repository<VersaoDaSkill>(context), IVersaoDaSkillRepository
{
    public async Task<IReadOnlyList<VersaoDaSkill>> ListarDaSkillAsync(Guid idSkill, CancellationToken cancellationToken = default) =>
        await DbSet.Where(x => x.IdSkill == idSkill).OrderBy(x => x.Numero).ToListAsync(cancellationToken);
}
