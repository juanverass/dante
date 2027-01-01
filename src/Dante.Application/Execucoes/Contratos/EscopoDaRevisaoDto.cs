namespace Dante.Application.Execucoes;

// O que uma sessão de revisão pode alcançar (#308, decisões D e E), fixado pelo orquestrador ao abrir a sessão e nunca
// informado pelo agente: a execução, a etapa de revisão em curso, a rodada e o hash do diff entregue ao revisor.
public sealed record EscopoDaRevisaoDto(Guid IdExecucao, string Codigo, Guid IdEtapa, int Rodada, string HashDoArtefato)
{
    // Contagens do canal para o diagnóstico de uma revisão sem veredito (#369); nunca decide nada.
    public RegistroDoCanalDaRevisao? Canal { get; init; }

    // Revisão fora de uma etapa do roteiro: a resolução do conflito na atualização de uma PR entregue (#423, AD-134). O estado e o
    // veredito são deste destino, fixado pelo orquestrador com a execução e o hash; nada vai ao ledger das etapas (IdEtapa é vazio).
    public DestinoDoVereditoDaAtualizacao? Destino { get; init; }
}
