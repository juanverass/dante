using Dante.Application.Automacao;
using Dante.Domain.Automacao;
using Dante.Infrastructure.Data.Automacao;
using Dante.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Dante.Infrastructure.Modulos.Automacao;

public sealed class AtivacaoDeVersaoDaRotinaRepository(AutomacaoDbContext context)
    : Repository<AtivacaoDeVersaoDaRotina>(context), IAtivacaoDeVersaoDaRotinaRepository
{
    public async Task<IReadOnlyList<AtivacaoDeVersaoDaRotina>> ListarDaRotinaAsync(Guid idRotina,
        CancellationToken cancellationToken = default) =>
        await DbSet.Where(x => x.IdRotina == idRotina).OrderBy(x => x.Em).ToListAsync(cancellationToken);
}
