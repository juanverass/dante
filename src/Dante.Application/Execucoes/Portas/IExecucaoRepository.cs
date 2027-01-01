using Dante.Application.Comum;
using Dante.Domain.Execucoes;

namespace Dante.Application.Execucoes;

public interface IExecucaoRepository : IRepository<Execucao>
{
    // Próximo número da sequência persistente, sempre acima de acimaDe; nunca se repete, nem depois de reiniciar.
    Task<long> ReservarNumeroAsync(long acimaDe = 0, CancellationToken cancellationToken = default);
    Task<Execucao?> ObterPorNumeroAsync(long numero, CancellationToken cancellationToken = default);

    // Leitura sem rastreamento (#305): não entra na unidade de trabalho nem fixa valores antigos no contexto.
    Task<Execucao?> ConsultarPorNumeroAsync(long numero, CancellationToken cancellationToken = default);

    // Carrega rastreada e trava a linha (FOR UPDATE) até o fim da transação corrente, que precisa existir. Quem também
    // trava o trabalho da execução trava o trabalho primeiro, na mesma ordem das gravações sob posse.
    Task<Execucao?> ObterParaAtualizarAsync(Guid id, CancellationToken cancellationToken = default);

    // Delegação (#309): trava os ancestrais da raiz até o pai e só então a própria execução, todos FOR UPDATE até o fim
    // da transação corrente. É a ordem única entre pai e filha: quem grava a subordinada e precisa da origem nunca trava
    // a filha antes do pai. Quem também trava o trabalho trava o trabalho antes, como em ObterParaAtualizarAsync.
    Task<Execucao?> TravarComAncestraisAsync(Guid id, CancellationToken cancellationToken = default);

    // Do proprietário, sem rastreamento, da mais recente para a mais antiga: todas as não terminais e até
    // limiteDeEncerradas das terminais. Com identidades ligadas (#402), as de qualquer uma delas.
    Task<IReadOnlyList<Execucao>> ListarDoProprietarioAsync(IReadOnlyCollection<IdentidadeDeCanal> identidades,
        int limiteDeEncerradas, CancellationToken cancellationToken = default);

    // Tentativas de uma demanda (#406, AD-108): as execuções raiz ligadas a ela, sem rastreamento, da mais antiga para a
    // mais recente.
    Task<IReadOnlyList<Execucao>> ListarDaDemandaAsync(Guid idDemanda, CancellationToken cancellationToken = default);

    // Execuções em AguardandoAprovacao com o motivo dado e sem pedido conector.executar aberto (pendente, aprovado ou em execução),
    // fora as excluídas, mais antigas primeiro, até o limite (#426, AD-125: a varredura que retoma a tentativa da demanda cujo último
    // pedido de conector já terminou). O filtro vem antes do limite: esperas ainda abertas não escondem as prontas. Sem rastreamento.
    Task<IReadOnlyList<Guid>> ListarAguardandoAprovacaoAsync(string motivo, IReadOnlyCollection<Guid> excluidas, int limite,
        CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<Guid>>([]);
}
