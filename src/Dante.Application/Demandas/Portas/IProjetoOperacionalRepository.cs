using Dante.Application.Comum;
using Dante.Domain.Demandas;

namespace Dante.Application.Demandas;

public interface IProjetoOperacionalRepository : IRepository<ProjetoOperacional>
{
    // Tira a entidade da unidade de trabalho sem gravar nada: a inclusão ou alteração ainda não salva deixa de existir, e a
    // próxima gravação do mesmo escopo não a repete. Usado depois de uma gravação recusada.
    void Descartar(ProjetoOperacional entidade);
    // Inclui arquivados e projetos de qualquer dono: a chave é única entre todos. Quem consulta confere o dono.
    Task<ProjetoOperacional?> ObterPorChaveAsync(string chave, CancellationToken cancellationToken = default);
    // As listas são retratos de leitura, sem rastreamento: não se atualizam e não desanexam o que o escopo já leu.
    Task<IReadOnlyList<ProjetoOperacional>> ListarDoDonoAsync(string canal, long idDoDono, bool incluirArquivados,
        CancellationToken cancellationToken = default);
    Task<IReadOnlyList<ProjetoOperacional>> ListarPorIdsAsync(IReadOnlyCollection<Guid> ids,
        CancellationToken cancellationToken = default);
    // Demandas fora de Concluida e Cancelada.
    Task<int> ContarDemandasAbertasAsync(Guid idProjeto, CancellationToken cancellationToken = default);
}
