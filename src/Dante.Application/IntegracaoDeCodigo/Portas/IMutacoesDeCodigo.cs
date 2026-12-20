namespace Dante.Application.IntegracaoDeCodigo;

// Porta de escrita no provedor de código (#350), separada da porta somente leitura (IProvedorDeCodigo, AD-80). Só
// comandos tipados do conjunto fechado; nenhum método aceita caminho, método HTTP ou payload livres. Quem chama é o caso
// de uso das mutações, de dentro da execução de uma ação aprovada pelo gateway da AD-72; agente nenhum alcança esta
// porta.
//
// Cada adapter, nesta ordem e antes de qualquer escrita:
// 1. confere a autorização: o pedido do ledger está EmExecucao, é desta operação, tem o hash e o comando é exatamente
//    o payload aprovado (IConferenciaDeMutacaoAutorizada); sem conferência, nada é escrito (fail-closed);
// 2. confere a conexão, o alias, o cadastro e que a conexão libera esta operação de escrita;
// 3. pede ao provedor uma credencial de curta duração com exatamente as permissões da operação, só deste repositório,
//    nunca a de leitura nem uma reaproveitada, e a descarta ao terminar;
// 4. relê o estado atual e decide: já aplicado, aplicar ou recusar.
// Escrita sem resposta conclusiva é seguida de releitura; o desfecho é o estado relido, ou Incerta quando nem a
// releitura responde. Escrita nunca é repetida às cegas.
public interface IMutacoesDeCodigo
{
    Task<DesfechoDaMutacaoDeCodigo> ExecutarAsync(ComandoDeMutacaoDeCodigo comando, CancellationToken cancellationToken = default);

    // Estado atual do alvo de um comando, só por leitura, para relatar uma ação que ficou Incerta. Nulo se ilegível.
    Task<string?> ObservarAsync(ComandoDeMutacaoDeCodigo comando, CancellationToken cancellationToken = default);

    // Só por leitura: o alvo está agora exatamente como o comando o deixaria (#454, AD-144). Só a publicação e o avanço de branch
    // (#416) se confirmam assim; as outras são falso. Nulo se a leitura falhou.
    Task<bool?> EfeitoConfirmadoAsync(ComandoDeMutacaoDeCodigo comando, CancellationToken cancellationToken = default);
}
