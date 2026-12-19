using Dante.Application.Automacao;
using Dante.Domain.Automacao;
using Dante.Infrastructure.Data.Automacao;
using Dante.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Dante.Infrastructure.Modulos.Automacao;

public sealed class RotinaRepository(AutomacaoDbContext context) : Repository<Rotina>(context), IRotinaRepository
{
    public Task<Rotina?> ObterPorNomeAsync(string nome, CancellationToken cancellationToken = default) =>
        DbSet.SingleOrDefaultAsync(x => x.Nome == nome, cancellationToken);

    public async Task<IReadOnlyList<Rotina>> ListarAsync(bool incluirArquivadas, CancellationToken cancellationToken = default) =>
        await DbSet.Where(x => incluirArquivadas || x.Estado != EstadoDaRotina.Arquivada).OrderBy(x => x.Nome)
            .ToListAsync(cancellationToken);
}
