using Dante.Application.Agentes;
using Dante.Domain.Agentes;
using Dante.Domain.Execucoes;

namespace Dante.Application.Execucoes;

// Uma troca de revisor gravada: quem saiu, quem assumiu e por quê.
public sealed record TrocaDeRevisorDto(string De, AgentKind? ProviderDe, string Para, AgentKind ProviderPara, string Motivo, DateTimeOffset? ResetEm);

// Continuidade por cota dos passos de escrita de um Roteiro (#344, AD-84). Neutra de provider: a mesma regra vale para
// qualquer implementador da política congelada na versão do grupo. Só fala com o executor do roteiro; a interface lê o
// estado pelo IRoteirosAppService.
// * AvaliarAsync roda sem transação (as cotas são lidas na hora, em processo efêmero da própria ferramenta do agente,
//   AD-31; a worktree, só com comandos de leitura) e não grava nada;
// * AplicarAsync grava sob a posse do trabalho (AD-67), numa transação: estado, checkpoint, eventos, a etapa que
//   continua e o trabalho dela. Quando o passo não segue com o mesmo papel, o trabalho atual termina na mesma
//   transação: nunca há dois trabalhos (nem dois implementadores) ativos no mesmo roteiro;
// * ObservarAsync é a leitura durante o passo: marca a troca pendente sem interromper o turno.
public interface IContinuidadeDoRoteiroAppService
{
    // Nulo quando a etapa não é um passo de escrita de um roteiro com política de continuidade. erroDeLimite: o turno
    // terminou com erro real de limite do provider; o papel da etapa é registrado como saturado sem esperar leitura.
    Task<AvaliacaoDaContinuidadeDto?> AvaliarAsync(Guid idEtapa, ConfinamentoDeEscrita confinamento, string? erroDeLimite,
        CancellationToken cancellationToken = default);

    Task<AplicacaoDaContinuidadeDto> AplicarAsync(PosseDoTrabalho posse, AvaliacaoDaContinuidadeDto avaliacao,
        CancellationToken cancellationToken = default);

    // Leitura da cota do implementador ativo durante o passo. Devolve o motivo quando a troca acabou de ficar pendente;
    // nulo quando nada mudou (abaixo do limiar, já pendente, leitura indisponível ou sem política).
    Task<string?> ObservarAsync(PosseDoTrabalho posse, Guid idEtapa, CancellationToken cancellationToken = default);

    // Checkpoint que entrega esta etapa a quem a continua (troca ou retomada), para o resumo do prompt; nulo se a etapa
    // não é continuação.
    Task<CheckpointDeContinuidadeDto?> ObterCheckpointDaContinuacaoAsync(Guid idEtapa,
        CancellationToken cancellationToken = default);

    // Revisores em ordem de preferência (#518, AD-173): quem revisa agora esta etapa de revisão ainda sem sessão, com a cota de cada conta
    // lida em contas. Nulo sem a lista na política. Não grava nada.
    Task<DecisaoDoRevisor?> DecidirRevisorAsync(Guid idEtapa, ConfinamentoDeEscrita confinamento, ControleDeContas contas,
        CancellationToken cancellationToken = default);

    // Grava a troca sob posse, numa transação: a etapa que não começou é ignorada, outra igual nasce com o papel e o agente que assumem, e o
    // trabalho dela entra na fila no lugar do atual. Não consome rodada nem tentativa.
    Task<TrocaDeRevisorDto> TrocarRevisorAsync(PosseDoTrabalho posse, Guid idEtapa, string papel, string motivo, DateTimeOffset? resetEm,
        CancellationToken cancellationToken = default);
}
