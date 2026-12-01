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
    NaoAvaliada
}
