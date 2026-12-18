using Dante.Application.Catalogo;
using Dante.Infrastructure.Persistence;

namespace Dante.Infrastructure.Data.Catalogo;

public sealed class UnitOfWorkDaCatalogo(CatalogoDbContext context) : UnitOfWork(context), IUnitOfWorkDaCatalogo;
