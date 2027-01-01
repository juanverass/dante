using Dante.Application.Comunicacao;
using Dante.Domain.Comunicacao;
using Dante.Infrastructure.Data.Comunicacao;
using Dante.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Dante.Infrastructure.Modulos.Comunicacao;

public sealed class ModeloDeMensagemRepository(ComunicacaoDbContext context)
    : Repository<ModeloDeMensagem>(context), IModeloDeMensagemRepository
{
    public Task<ModeloDeMensagem?> ObterPorNomeAsync(Guid idProjeto, string nome, CancellationToken cancellationToken = default) =>
        DbSet.SingleOrDefaultAsync(x => x.IdProjeto == idProjeto && x.Nome == nome, cancellationToken);

    // Sem rastreio: o EF materializa do banco em vez de devolver a instância já rastreada com o estado antigo.
    public Task<ModeloDeMensagem?> ObterEstadoGravadoAsync(Guid idProjeto, string nome, CancellationToken cancellationToken = default) =>
        DbSet.AsNoTracking().SingleOrDefaultAsync(x => x.IdProjeto == idProjeto && x.Nome == nome, cancellationToken);
}
