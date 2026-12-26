using Dante.Application.Comum;
using Dante.Domain.Conversas;

namespace Dante.Application.Conversas;

public interface IMensagemDaConversaRepository : IRepository<MensagemDaConversa>
{
    // Tira a entidade da unidade de trabalho sem gravar: usado depois de uma gravação recusada.
    void Descartar(MensagemDaConversa entidade);
    Task<MensagemDaConversa?> ObterPorChaveAsync(Guid idConversa, string chave, CancellationToken cancellationToken = default);
    Task<MensagemDaConversa?> ObterRespostaAsync(Guid idMensagemDoDono, CancellationToken cancellationToken = default);
    // As últimas mensagens da conversa, em ordem de sequência (a mais antiga primeiro); retrato de leitura.
    Task<IReadOnlyList<MensagemDaConversa>> ListarRecentesAsync(Guid idConversa, int maximo,
        CancellationToken cancellationToken = default);
    // Todas as mensagens da conversa, rastreadas, para remover junto com ela.
    Task<IReadOnlyList<MensagemDaConversa>> ListarParaRemoverAsync(Guid idConversa,
        CancellationToken cancellationToken = default);
}
