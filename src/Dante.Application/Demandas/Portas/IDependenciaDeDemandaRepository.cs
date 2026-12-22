using Dante.Application.Comum;
using Dante.Domain.Demandas;

namespace Dante.Application.Demandas;

public interface IDependenciaDeDemandaRepository : IRepository<DependenciaDeDemanda>
{
    // Tira a entidade da unidade de trabalho sem gravar nada: a inclusão ou alteração ainda não salva deixa de existir, e a
    // próxima gravação do mesmo escopo não a repete. Usado depois de uma gravação recusada.
    void Descartar(DependenciaDeDemanda entidade);
    // Todas as arestas entre demandas do dono, para conferir ciclo.
    // As listas são retratos de leitura, sem rastreamento: não se atualizam e não desanexam o que o escopo já leu.
    Task<IReadOnlyList<DependenciaDeDemanda>> ListarDoDonoAsync(string canal, long idDoDono,
        CancellationToken cancellationToken = default);
    Task<IReadOnlyList<DependenciaDeDemanda>> ListarDaDemandaAsync(Guid idDemanda, CancellationToken cancellationToken = default);
}
