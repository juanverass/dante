using Dante.Application.Conversas;
using Dante.Domain.Conversas;
using Dante.Infrastructure.Data.Conversas;
using Dante.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Dante.Infrastructure.Modulos.Conversas;

public sealed class MensagemDaConversaRepository(ConversasDbContext context)
    : Repository<MensagemDaConversa>(context), IMensagemDaConversaRepository
{
    public Task<MensagemDaConversa?> ObterPorChaveAsync(Guid idConversa, string chave,
        CancellationToken cancellationToken = default) =>
        Listagem().SingleOrDefaultAsync(x => x.IdConversa == idConversa && x.ChaveDeIdempotencia == chave, cancellationToken);

    public Task<MensagemDaConversa?> ObterRespostaAsync(Guid idMensagemDoDono, CancellationToken cancellationToken = default) =>
        Listagem().SingleOrDefaultAsync(x => x.IdRespondida == idMensagemDoDono, cancellationToken);

    public async Task<IReadOnlyList<MensagemDaConversa>> ListarRecentesAsync(Guid idConversa, int maximo,
        CancellationToken cancellationToken = default)
    {
        var recentes = await Listagem().Where(x => x.IdConversa == idConversa).OrderByDescending(x => x.Sequencia)
            .Take(maximo).ToListAsync(cancellationToken);
        recentes.Reverse();
        return recentes;
    }

    public async Task<IReadOnlyList<MensagemDaConversa>> ListarParaRemoverAsync(Guid idConversa,
        CancellationToken cancellationToken = default) =>
        await DbSet.Where(x => x.IdConversa == idConversa).ToListAsync(cancellationToken);
}
