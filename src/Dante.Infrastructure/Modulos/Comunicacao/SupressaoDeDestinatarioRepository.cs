using Dante.Application.Comunicacao;
using Dante.Domain.Comunicacao;
using Dante.Infrastructure.Data.Comunicacao;
using Dante.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Dante.Infrastructure.Modulos.Comunicacao;

public sealed class SupressaoDeDestinatarioRepository(ComunicacaoDbContext context)
    : Repository<SupressaoDeDestinatario>(context), ISupressaoDeDestinatarioRepository
{
    // Sempre no banco: uma supressão gravada por outro escopo vale aqui na próxima conferência.
    public Task<bool> SuprimidoAsync(string canal, string destinatario, CancellationToken cancellationToken = default) =>
        DbSet.AsNoTracking().AnyAsync(x => x.Canal == canal && x.Destinatario == destinatario, cancellationToken);
}
