using Dante.Application.Conversas;
using Dante.Application.Execucoes;
using Dante.Domain.Conversas;
using Dante.Infrastructure.Data.Conversas;
using Dante.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Dante.Infrastructure.Modulos.Conversas;

public sealed class ConversaRepository(ConversasDbContext context) : Repository<Conversa>(context), IConversaRepository
{
    // A linha atual, mesmo num escopo que já leu a conversa: a sequência vem do banco.
    public override Task<Conversa?> ObterPorIdAsync(Guid id, CancellationToken cancellationToken = default) =>
        Atuais().SingleOrDefaultAsync(x => x.Id == id, cancellationToken);

    public async Task<IReadOnlyList<Conversa>> ListarDoDonoAsync(IReadOnlyList<IdentidadeDeCanal> identidades,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(identidades);
        var lista = new List<Conversa>();
        foreach (var identidade in identidades)
            lista.AddRange(await Listagem()
                .Where(x => x.CanalDoDono == identidade.Canal && x.IdDoDono == identidade.IdDoUsuario)
                .ToListAsync(cancellationToken));
        return [.. lista.DistinctBy(x => x.Id).OrderByDescending(x => x.AtualizadaEm)];
    }
}
