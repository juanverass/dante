using Dante.Application.Comum;

namespace Dante.Application.Conversas;

// Confirma as alterações do módulo conversas (AD-102), num contexto e numa transação só dele. Outro módulo é chamado por
// caso de uso idempotente, com chave de deduplicação, nunca dentro desta transação.
public interface IUnitOfWorkDaConversas : IUnitOfWork;
