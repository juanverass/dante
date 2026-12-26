using Dante.Application.Comum;
using Dante.Application.Execucoes;
using Dante.Domain.Conversas;

namespace Dante.Application.Conversas;

public interface IConversaRepository : IRepository<Conversa>
{
    // Tira a entidade da unidade de trabalho sem gravar: usado depois de uma gravação recusada.
    void Descartar(Conversa entidade);
    // Conversas de qualquer das identidades de canal do dono (AD-106), das mais recentes para as mais antigas; retrato de
    // leitura, sem rastreamento.
    Task<IReadOnlyList<Conversa>> ListarDoDonoAsync(IReadOnlyList<IdentidadeDeCanal> identidades,
        CancellationToken cancellationToken = default);
}
