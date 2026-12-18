using Dante.Application.Conversas;
using Dante.Infrastructure.Persistence;

namespace Dante.Infrastructure.Data.Conversas;

public sealed class UnitOfWorkDaConversas(ConversasDbContext context) : UnitOfWork(context), IUnitOfWorkDaConversas;
