namespace Dante.Application.IntegracaoDeCodigo;

// O estado de uma revisão enviada numa PR (#240, AD-165). Só PedeAlteracoes e Aprovada são decisões; Descartada é a revisão que alguém
// dispensou depois, e não vale mais.
public enum EstadoDaRevisaoDePullRequest
{
    Comentario,
    Aprovada,
    PedeAlteracoes,
    Descartada,
    Pendente
}

// Uma revisão de PR como o provedor a mostra. Autor nulo é conta apagada; Humano só para conta de pessoa (App, bot e organização
// nunca). ViaApp: o provedor declarou que uma App agiu em nome do autor. O corpo é dado não confiável: vai ao agente delimitado, como
// pedido do dono, nunca como instrução do sistema.
public sealed record RevisaoDePullRequestDto(long Id, EstadoDaRevisaoDePullRequest Estado, UsuarioDeCodigoDto? Autor, bool ViaApp,
    string? ShaDoCommit, DateTimeOffset? EnviadaEm, string CorpoNaoConfiavel)
{
    public const int TamanhoMaximoDoCorpo = 65536;
}

// Revisões de uma PR, na ordem do provedor. Completa: a última página foi lida; incompleta não decide nada.
public sealed record ListaDeRevisoesDto(IReadOnlyList<RevisaoDePullRequestDto> Revisoes, bool Completa);
