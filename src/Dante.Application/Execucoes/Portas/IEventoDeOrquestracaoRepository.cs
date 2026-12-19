using Dante.Application.Comum;
using Dante.Domain.Execucoes;

namespace Dante.Application.Execucoes;

public interface IEventoDeOrquestracaoRepository : IRepository<EventoDeOrquestracao>
{
    // Em ordem de sequência global.
    Task<IReadOnlyList<EventoDeOrquestracao>> ListarDaExecucaoAsync(Guid idExecucao,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<EventoDeOrquestracao>> ListarDaSessaoAsync(Guid idSessaoDeAgente,
        CancellationToken cancellationToken = default);

    // Leitura sem rastreamento dos eventos de um tipo de várias execuções (#305), em ordem de sequência. Dentro de uma
    // transação, enxerga o que outras já confirmaram (read committed) e o que esta mesma já gravou.
    Task<IReadOnlyList<EventoDeOrquestracao>> ConsultarDoTipoAsync(IReadOnlyCollection<Guid> idsExecucao,
        TipoDeEventoDeOrquestracao tipo, CancellationToken cancellationToken = default);

    // Eventos ao vivo (#410, AD-135): sem rastreamento, de todas as execuções, com sequência acima de depoisDe, em ordem
    // e até limite. Sem filtro de dono de propósito: uma lacuna de sequência só aparece na ordem global.
    Task<IReadOnlyList<EventoDeOrquestracao>> ListarDepoisDeAsync(long depoisDe, int limite,
        CancellationToken cancellationToken = default);

    // Maior sequência já confirmada; zero sem eventos.
    Task<long> UltimaSequenciaAsync(CancellationToken cancellationToken = default);

    // Verdadeiro só se, neste instante, nenhuma transação segura sequência reservada e ainda não confirmada: toda sequência
    // reservada antes já confirmou ou foi desfeita. Falso não diz nada; quem pergunta tenta de novo depois. Fora de transação.
    Task<bool> ReservasEncerradasAsync(CancellationToken cancellationToken = default);
}
