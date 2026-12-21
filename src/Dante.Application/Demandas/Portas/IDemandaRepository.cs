using Dante.Application.Comum;
using Dante.Domain.Demandas;

namespace Dante.Application.Demandas;

public interface IDemandaRepository : IRepository<Demanda>
{
    // Tira a entidade da unidade de trabalho sem gravar nada: a inclusão ou alteração ainda não salva deixa de existir, e a
    // próxima gravação do mesmo escopo não a repete. Usado depois de uma gravação recusada.
    void Descartar(Demanda entidade);
    // Próximo número da sequência persistente (D…); nunca se repete, e um número reservado sem gravação vira uma falta.
    Task<long> ReservarNumeroAsync(CancellationToken cancellationToken = default);
    // De qualquer dono: quem consulta confere o dono.
    Task<Demanda?> ObterPorNumeroAsync(long numero, CancellationToken cancellationToken = default);
    // Lido sem rastrear: depois de uma corrida perdida, a demanda vencedora não se mistura com a recusada.
    Task<Demanda?> ObterPorChaveDeDeduplicacaoAsync(Guid idProjeto, string chave, CancellationToken cancellationToken = default);
    // As listas são retratos de leitura, sem rastreamento: não se atualizam e não desanexam o que o escopo já leu.
    Task<IReadOnlyList<Demanda>> ListarDoDonoAsync(string canal, long idDoDono, Guid? idProjeto, EstadoDaDemanda? estado,
        CancellationToken cancellationToken = default);
    Task<IReadOnlyList<Demanda>> ListarPorIdsAsync(IReadOnlyCollection<Guid> ids, CancellationToken cancellationToken = default);
}
