using Dante.Domain.Execucoes;

namespace Dante.Application.Execucoes;

// O que o dono quer autorizar (#369, AD-97). Política e versão dos grupos não são argumento: são lidas agora e presas pelo hash.
public sealed record NovaAutorizacaoPreviaDto(string Alias, IReadOnlyList<string> Grupos, IReadOnlyList<string> Acoes,
    int Paralelismo, int MaximoDeIssues, TimeSpan Validade, IReadOnlyList<int>? Issues = null,
    // Troca sem esvaziar a fila (#452, AD-143).
    Guid? Substitui = null, IReadOnlyList<int>? Refazer = null);

public sealed record IssueDaEsteiraDto(int Issue, string? Execucao, EstadoDaExecucao? EstadoDaExecucao,
    EstadoDaIssueDaEsteira Estado, string? Motivo, int? PullRequest, DateTimeOffset AtualizadaEm);

public sealed record AutorizacaoPreviaDto(Guid Id, string Alias, EstadoDaAutorizacaoPrevia Estado, bool Vigente,
    IReadOnlyList<string> Grupos, IReadOnlyList<string> Acoes, IReadOnlyList<int> Issues, int Paralelismo, int MaximoDeIssues,
    string HashDaPolitica, DateTimeOffset CriadaEm, DateTimeOffset ValidaAte, string Hash, string? Motivo,
    IReadOnlyList<IssueDaEsteiraDto> IssuesAssumidas)
{
    public Guid? Substitui { get; init; }
    public IReadOnlyList<int> Refazer { get; init; } = [];

    public string HashCurto => Hash[..AprovacaoDeAcaoDto.TamanhoDoHashCurto];
}
