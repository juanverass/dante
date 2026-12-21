using Dante.Application.Contextos;
using Dante.Application.Execucoes;

namespace Dante.Application.Demandas;

// Execução de uma demanda por um agente (#406, AD-108), sem Git: pesquisa, análise, texto ou planejamento numa sessão só de
// leitura. A demanda é filtrada pelo dono (de outro dono é tratada como inexistente). Recusas exibíveis: de estado ou de
// acesso, InvalidOperationException; corrida de gravação, ConflitoDeConcorrenciaException. Cancelar continua em
// IDemandasAppService.CancelarAsync, que também encerra a tentativa em curso.
public interface IExecucaoDeDemandasAppService
{
    // Leitura que antecede o início: a demanda (Pronta ou AguardandoPessoa) destinada a um agente do projeto, com o agente
    // ativo, acesso ao repositório do projeto e driver capaz da sessão pedida. Nada é gravado.
    Task<PreparoDaDemandaDto> PrepararAsync(ProprietarioDaExecucao dono, string codigo,
        CancellationToken cancellationToken = default);

    // Confere de novo tudo de PrepararAsync e, numa só transação, cria a execução Tarefa com a versão congelada (a mesma do
    // preparo), a etapa de leitura retomável automaticamente, o evento de criação e o trabalho da fila, e leva a demanda a
    // EmExecucao. numero: reservado pelo chamador; contexto: o do alias do projeto (ou o workspace geral, sem repositório).
    Task<DemandaIniciadaDto> IniciarAsync(ProprietarioDaExecucao dono, string codigo, Guid idVersaoDoPreparo, long numero,
        JobExecutionContext contexto, IdentidadeDoProcessador? origem = null, CancellationToken cancellationToken = default);

    // O pedido de uma tentativa, só do banco, a cada tentativa (inclusive depois de um reinício). Recusa definitiva no
    // próprio DTO; banco ou catálogo indisponível propagam como exceção (transitória).
    Task<PedidoDaDemandaDto> ObterPedidoAsync(Guid idExecucao, CancellationToken cancellationToken = default);

    // O resultado mais recente gravado para a demanda; nulo sem resultado.
    Task<ResultadoDaDemandaDto?> ObterResultadoAsync(ProprietarioDaExecucao dono, string codigo,
        CancellationToken cancellationToken = default);
}
