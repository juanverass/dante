using Dante.Application.Comunicacao;
using Dante.Infrastructure.Persistence;

namespace Dante.Infrastructure.Data.Comunicacao;

public sealed class UnitOfWorkDaComunicacao(ComunicacaoDbContext context) : UnitOfWork(context), IUnitOfWorkDaComunicacao;
