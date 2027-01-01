namespace Dante.Application.IntegracaoDeCodigo;

// Planejamento Sombra da esteira (#359, Epic #334): independente de Telegram, provider e host. Lê a seleção da AD-80,
// o grupo Roteiro (AD-69) com a capacidade de escrita do host (AD-79), as cotas pela mesma leitura da continuidade
// (AD-84) e a identidade de CI (AD-77), e devolve um plano determinístico com os gates a–h. Não faz claim, não comenta,
// não muda label, não cria branch, worktree, PR ou execução, não grava no banco, não inicia agente nem workflow e não
// pede aprovação: sem App, política, grupo ou conexão, o gate fica não configurado, nunca satisfeito.
public interface IPlanoDaEsteiraAppService
{
    Task<PlanoDaEsteiraDto> PlanejarAsync(PedidoDoPlanoDaEsteiraDto pedido, CancellationToken cancellationToken = default);

    // A correção de uma PR devolvida pela revisão humana (#240, AD-165): os gates de agentes e mutações da escrita, sem a seleção da Issue
    // nova, com Claude implementando, Codex revisando e o roteiro terminando na aprovação do resultado. Nada é gravado, pedido ou iniciado.
    Task<PlanoDaEsteiraDto> PlanejarCorrecaoAsync(PedidoDoPlanoDaEsteiraDto pedido, CancellationToken cancellationToken = default);
}
