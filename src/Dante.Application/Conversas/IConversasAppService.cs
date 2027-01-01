using Dante.Application.Execucoes;

namespace Dante.Application.Conversas;

// Conversas individuais persistentes com um agente registrado (#415, AD-122). Conversa de outro dono é tratada como
// inexistente. Recusas de entrada viram ArgumentException; de estado, InvalidOperationException; as mensagens podem ser
// mostradas ao usuário. Nenhum texto da conversa vai ao ledger de execuções nem ao Brain.
public interface IConversasAppService
{
    Task<ConversaDto> CriarAsync(ProprietarioDaExecucao dono, NovaConversaDto nova, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<ConversaDto>> ListarAsync(ProprietarioDaExecucao dono, CancellationToken cancellationToken = default);
    Task<ConversaDto?> ObterAsync(ProprietarioDaExecucao dono, Guid id, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<MensagemDaConversaDto>> ListarMensagensAsync(ProprietarioDaExecucao dono, Guid id, int maximo,
        CancellationToken cancellationToken = default);
    // Grava a mensagem do dono, uma vez por chave. Texto que pareça credencial é recusado antes de qualquer gravação.
    Task<MensagemRecebidaDto> ReceberAsync(ProprietarioDaExecucao dono, Guid id, string texto, string chave,
        CancellationToken cancellationToken = default);
    // A retomada para uma sessão nova: mensagens recentes antes da mensagem respondida, dentro do limite do resumo.
    Task<RetomadaDaConversaDto> ObterRetomadaAsync(ProprietarioDaExecucao dono, Guid id, Guid idMensagemRespondida,
        CancellationToken cancellationToken = default);
    // Grava a resposta completa do agente, uma vez por mensagem do dono; uma resposta já gravada é devolvida no lugar.
    // Resposta que pareça credencial é gravada como conteúdo protegido.
    Task<MensagemDaConversaDto> ResponderAsync(ProprietarioDaExecucao dono, Guid id, Guid idMensagemDoDono, string texto,
        CancellationToken cancellationToken = default);
    Task<ConversaDto> EncerrarAsync(ProprietarioDaExecucao dono, Guid id, CancellationToken cancellationToken = default);
    // Apaga a conversa e todo o texto dela.
    Task ExcluirAsync(ProprietarioDaExecucao dono, Guid id, CancellationToken cancellationToken = default);
}
