namespace Dante.Application.IntegracaoDeCodigo;

// Etapas que uma execução supervisionada percorreria, na ordem: o claim, o roteiro do grupo (AD-69) e as mutações
// protegidas (AD-82/83) com o CI do head entre a PR e a revisão. O merge não é etapa: é sempre decisão humana.
public enum TipoDeEtapaPrevista
{
    ReivindicarIssue,
    Implementar,
    Revisar,
    Corrigir,
    AprovacaoHumanaDoRoteiro,
    PublicarBranch,
    AbrirPullRequest,
    CiManualNoHead,
    ComentarRevisao,
    EncaminharParaRevisao
}
