using Dante.Application.Automacao;
using Dante.Domain.Automacao;
using Dante.Infrastructure.Data.Automacao;
using Dante.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Dante.Infrastructure.Modulos.Automacao;

public sealed class VersaoDaRotinaRepository(AutomacaoDbContext context)
    : Repository<VersaoDaRotina>(context), IVersaoDaRotinaRepository
{
    public async Task<IReadOnlyList<VersaoDaRotina>> ListarDaRotinaAsync(Guid idRotina,
        CancellationToken cancellationToken = default) =>
        await DbSet.Where(x => x.IdRotina == idRotina).OrderBy(x => x.Numero).ToListAsync(cancellationToken);
}
