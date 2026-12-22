using Dante.Application.Execucoes;
using Dante.Domain.Demandas;

namespace Dante.Application.Demandas;

// Cadastro e consulta de demandas persistentes (AD-103), sempre filtrados pelo dono: demanda ou projeto de outro dono é
// tratado como inexistente. Mesmas famílias de recusa do cadastro de projetos. Objetivo, título, critérios ou referência
// que pareçam conter credencial são recusados antes de qualquer gravação. Executar demandas está fora deste caso de uso.
public interface IDemandasAppService
{
    // A mesma chave de deduplicação no mesmo projeto devolve a demanda existente (Criada = false), inclusive quando duas
    // gravações concorrentes disputam a chave.
    Task<CriacaoDeDemandaDto> CriarAsync(ProprietarioDaExecucao dono, NovaDemandaDto nova,
        CancellationToken cancellationToken = default);
    // codigo: D123 ou 123.
    Task<DemandaDto?> ObterAsync(ProprietarioDaExecucao dono, string codigo, CancellationToken cancellationToken = default);
    // Da mais prioritária para a menos; dentro da prioridade, por número.
    Task<IReadOnlyList<DemandaDto>> ListarAsync(ProprietarioDaExecucao dono, string? chaveDoProjeto = null,
        EstadoDaDemanda? estado = null, CancellationToken cancellationToken = default);
    Task<DemandaDto> MarcarProntaAsync(ProprietarioDaExecucao dono, string codigo, CancellationToken cancellationToken = default);
    Task<DemandaDto> VoltarParaRascunhoAsync(ProprietarioDaExecucao dono, string codigo,
        CancellationToken cancellationToken = default);
    // Em execução (#406, AD-108): antes, o pedido de cancelamento da tentativa aberta, com autor e motivo; quem tem a posse
    // encerra a sessão. Sem a fila de execuções composta, recusa sem mudar nada.
    Task<DemandaDto> CancelarAsync(ProprietarioDaExecucao dono, string codigo, string? motivo,
        CancellationToken cancellationToken = default);
    // Recusa dependência de outro dono, de projeto arquivado, cancelada, repetida ou que feche um ciclo.
    Task<DemandaDto> AdicionarDependenciaAsync(ProprietarioDaExecucao dono, string codigo, string codigoDaDependencia,
        CancellationToken cancellationToken = default);
}
