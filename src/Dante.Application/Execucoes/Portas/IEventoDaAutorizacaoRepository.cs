using Dante.Application.Comum;
using Dante.Domain.Execucoes;

namespace Dante.Application.Execucoes;

// Eventos das autorizações prévias (#480, AD-154): só acrescentados.
public interface IEventoDaAutorizacaoRepository : IRepository<EventoDaAutorizacao>;
