using Dante.Application.Comunicacao;
using Dante.Domain.Comunicacao;
using Dante.Infrastructure.Data.Comunicacao;
using Dante.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Dante.Infrastructure.Modulos.Comunicacao;

public sealed class LimiteDeEnvioRepository(ComunicacaoDbContext context) : Repository<LimiteDeEnvio>(context), ILimiteDeEnvioRepository
{
    public Task<LimiteDeEnvio?> ObterDoProjetoAsync(Guid idProjeto, CancellationToken cancellationToken = default) =>
        DbSet.SingleOrDefaultAsync(x => x.IdProjeto == idProjeto, cancellationToken);
}
