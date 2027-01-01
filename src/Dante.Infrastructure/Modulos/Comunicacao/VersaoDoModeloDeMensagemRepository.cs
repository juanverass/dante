using Dante.Application.Comunicacao;
using Dante.Domain.Comunicacao;
using Dante.Infrastructure.Data.Comunicacao;
using Dante.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Dante.Infrastructure.Modulos.Comunicacao;

public sealed class VersaoDoModeloDeMensagemRepository(ComunicacaoDbContext context)
    : Repository<VersaoDoModeloDeMensagem>(context), IVersaoDoModeloDeMensagemRepository
{
    public Task<VersaoDoModeloDeMensagem?> ObterPorNumeroAsync(Guid idModelo, int numero, CancellationToken cancellationToken = default) =>
        DbSet.SingleOrDefaultAsync(x => x.IdModelo == idModelo && x.Numero == numero, cancellationToken);

    public Task<VersaoDoModeloDeMensagem?> ObterPorHashAsync(Guid idModelo, string hash, CancellationToken cancellationToken = default) =>
        DbSet.SingleOrDefaultAsync(x => x.IdModelo == idModelo && x.Hash == hash, cancellationToken);
}
