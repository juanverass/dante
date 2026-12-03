namespace Dante.Application.IntegracaoDeCodigo;

// Por que uma Issue nomeada pela lista não é candidata. Referencia, na exclusão, aponta a dependência quando houver.
public enum MotivoDaExclusaoDaCandidata
{
    MudouDuranteALeitura,
    LabelExigidaAusente,
    LabelBloqueante,
    StatusAmbiguo,
    NaoAutorizadaPorHumano,
    HistoricoIncompleto,
    DependenciasNaoDeclaradas,
    DependenciasAmbiguas,
    DependenciaExterna,
    DependenciasDemais,
    AutoDependencia,
    DependenciaNaoEncontrada,
    DependenciaNaoConcluida,
    NaoAvaliada,
    // #371 (AD-91): a última aplicação de uma label de autorização foi feita por uma GitHub App em nome do autorizador,
    // ou o provedor não informou se houve App. Nenhuma das duas é autorização da conta.
    AutorizacaoDelegadaPorApp,
    ProvenienciaDaAutorizacaoIndeterminada
}
