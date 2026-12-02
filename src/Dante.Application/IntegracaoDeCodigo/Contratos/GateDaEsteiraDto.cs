namespace Dante.Application.IntegracaoDeCodigo;

// Um gate do plano com a situação e o motivo, em texto do próprio D.A.N.T.E. (nunca texto do GitHub).
public sealed record GateDaEsteiraDto(GateDaEsteira Gate, SituacaoDoGateDaEsteira Situacao, string Motivo)
{
    public bool Bloqueia => Situacao is SituacaoDoGateDaEsteira.Bloqueado or SituacaoDoGateDaEsteira.NaoConfigurado
        or SituacaoDoGateDaEsteira.Indeterminado;
}
