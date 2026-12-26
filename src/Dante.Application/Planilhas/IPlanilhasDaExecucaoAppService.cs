using Dante.Application.Execucoes;
using Dante.Domain.Execucoes;

namespace Dante.Application.Planilhas;

// Planilhas em execuções automáticas pelo gateway (#430, AD-130). A execução é a de uma demanda de um projeto operacional ativo, e só as
// planilhas concedidas a esse projeto existem para ela: a de outro projeto recebe a mesma recusa da inexistente. Leitura livre dentro da
// concessão. A escrita nunca é direta: vira um pedido planilha.escrever no gateway, preso pelo hash ao instantâneo do que foi lido (a
// planilha pelo ID e o estado tipado das células). A autorização do projeto só o aprova quando limita explicitamente planilha, intervalo e
// quantidade e a escrita cabe nesses limites; senão, fica com o dono. Na execução, as células são relidas: se qualquer parte do estado
// mudou desde o pedido, ou a planilha não é mais a mesma, nada é escrito e o pedido é cancelado. As sessões interativas não passam por aqui.
public interface IPlanilhasDaExecucaoAppService
{
    // Nulo quando a execução pode usar planilhas; senão, o motivo. Sem banco ou sem projeto, a sessão é recusada por quem a abre.
    Task<string?> ConferirAsync(EscopoDePlanilhasDaExecucao escopo, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<PlanilhaCadastradaDto>> ListarAsync(EscopoDePlanilhasDaExecucao escopo, CancellationToken cancellationToken = default);

    Task<DescricaoDaPlanilhaDto> DescreverAsync(EscopoDePlanilhasDaExecucao escopo, string planilha,
        CancellationToken cancellationToken = default);

    Task<IntervaloDaPlanilhaDto> LerAsync(EscopoDePlanilhasDaExecucao escopo, string planilha, string intervalo, int? limiteDeCelulas = null,
        CancellationToken cancellationToken = default);

    Task<ResultadoDaBuscaNaPlanilhaDto> BuscarAsync(EscopoDePlanilhasDaExecucao escopo, string planilha, string termo, string? aba = null,
        string? intervalo = null, int? limite = null, CancellationToken cancellationToken = default);

    // Um retângulo exato, com a aba. O pedido leva o valor anterior de cada célula (pelo instantâneo) e o novo. Fórmula no alvo recusa.
    // Os valores esperados, quando informados (mesma forma, nulo é sem expectativa), precisam ser o que está na célula agora: divergência
    // recusa sem criar pedido.
    Task<PedidoDeEscritaNaPlanilhaDto> SolicitarEscritaAsync(EscopoDePlanilhasDaExecucao escopo, string planilha, string intervalo,
        IReadOnlyList<IReadOnlyList<ValorDeCelula>> valores, IReadOnlyList<IReadOnlyList<string?>>? valoresEsperados = null,
        CancellationToken cancellationToken = default);

    // O pedido como o dono o decide: o anterior (do instantâneo preso ao hash do pedido) e o novo de cada célula. Nulo se o pedido não
    // existe, é de outro dono ou de outra ação. Fora do projeto, da concessão ou do ID do pedido, nenhum valor: só o motivo.
    Task<PedidoDeEscritaParaODonoDto?> ConsultarPedidoAsync(ProprietarioDaExecucao dono, Guid idAprovacao,
        CancellationToken cancellationToken = default);

    // Consumidor da ação planilha.escrever: remonta (relendo as células) e executa pelo gateway. Nulo se o pedido não existe, é de outro
    // dono ou é de outra ação.
    Task<ExecucaoDeAcaoDto?> ExecutarAprovadaAsync(ProprietarioDaExecucao dono, Guid idAprovacao, CancellationToken cancellationToken = default);

    // Estado atual do intervalo de um pedido que ficou incerto, para o dono. Nulo fora do projeto, da concessão ou do ID do pedido, sem ler.
    Task<string?> ObservarAsync(AprovacaoDeAcao aprovacao, CancellationToken cancellationToken = default);
}
