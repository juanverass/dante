using Dante.Application.Execucoes;
using Dante.Domain.Execucoes;
using Dante.Infrastructure.Data.Orquestracao;
using Dante.Infrastructure.Persistence;

namespace Dante.Infrastructure.Modulos.Execucoes;

public sealed class EventoDaAutorizacaoRepository(OrquestracaoDbContext context)
    : Repository<EventoDaAutorizacao>(context), IEventoDaAutorizacaoRepository;
