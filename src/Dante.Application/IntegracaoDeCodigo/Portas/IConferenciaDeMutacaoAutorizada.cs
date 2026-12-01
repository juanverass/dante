namespace Dante.Application.IntegracaoDeCodigo;

// Conferência, pelo adapter de escrita, de que um comando é a execução corrente de uma ação aprovada (#350): o pedido
// existe no ledger, está EmExecucao, é da ação da operação, tem o hash da autorização, o alvo é o alias do repositório e
// cada parâmetro do comando é o do payload gravado. É a barreira contra quem chame a porta de escrita por fora do gateway.
public interface IConferenciaDeMutacaoAutorizada
{
    // Nulo quando confere; senão, o motivo (sem dado sensível).
    Task<string?> ConferirAsync(ComandoDeMutacaoDeCodigo comando, CancellationToken cancellationToken = default);
}
