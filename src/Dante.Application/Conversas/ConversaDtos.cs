using Dante.Domain.Conversas;

namespace Dante.Application.Conversas;

// Conversa nova com um agente registrado; projeto opcional, pela chave do projeto operacional do dono.
public sealed record NovaConversaDto(string HandleDoAgente, string? ChaveDoProjeto = null);

public sealed record ConversaDto(Guid Id, string HandleDoAgente, Guid? IdProjeto, EstadoDaConversa Estado,
    long UltimaSequencia, DateTimeOffset CriadaEm, DateTimeOffset AtualizadaEm);

public sealed record MensagemDaConversaDto(Guid Id, long Sequencia, AutorDaMensagem Autor, string Texto,
    DateTimeOffset Instante);

// A mensagem do dono gravada, ou a já gravada com a mesma chave (Nova falso). Resposta preenchida: a mensagem já foi
// respondida e não deve gerar outra resposta.
public sealed record MensagemRecebidaDto(ConversaDto Conversa, MensagemDaConversaDto Mensagem, bool Nova,
    MensagemDaConversaDto? Resposta);

// O que uma sessão nova da conversa precisa: o agente da conversa, o dono gravado e o resumo das mensagens recentes,
// sem a mensagem que está sendo respondida.
public sealed record RetomadaDaConversaDto(ConversaDto Conversa, string CanalDoDono, long IdDoDono, Guid IdAgente,
    IReadOnlyList<MensagemDaConversaDto> Recentes);
