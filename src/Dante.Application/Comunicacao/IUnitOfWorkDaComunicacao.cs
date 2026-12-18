using Dante.Application.Comum;

namespace Dante.Application.Comunicacao;

// Confirma as alterações do módulo comunicacao (AD-102), num contexto e numa transação só dele. Outro módulo é chamado por
// caso de uso idempotente, com chave de deduplicação, nunca dentro desta transação.
public interface IUnitOfWorkDaComunicacao : IUnitOfWork;
