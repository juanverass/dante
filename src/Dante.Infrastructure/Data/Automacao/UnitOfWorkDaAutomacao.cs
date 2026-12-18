using Dante.Application.Automacao;
using Dante.Infrastructure.Persistence;

namespace Dante.Infrastructure.Data.Automacao;

public sealed class UnitOfWorkDaAutomacao(AutomacaoDbContext context) : UnitOfWork(context), IUnitOfWorkDaAutomacao;
