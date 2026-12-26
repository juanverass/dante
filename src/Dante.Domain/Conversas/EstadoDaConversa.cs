namespace Dante.Domain.Conversas;

// Ativa recebe mensagens; Encerrada guarda o histórico e recusa mensagem nova. Excluir não é estado: apaga a conversa e o texto.
public enum EstadoDaConversa
{
    Ativa = 1,
    Encerrada = 2
}
