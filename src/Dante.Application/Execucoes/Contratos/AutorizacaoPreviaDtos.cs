using Dante.Domain.Execucoes;

namespace Dante.Application.Execucoes;

// O que o dono quer autorizar (#369, AD-97). Política e versão dos grupos não são argumento: são lidas agora e presas pelo hash.
public sealed record NovaAutorizacaoPreviaDto(string Alias, IReadOnlyList<string> Grupos, IReadOnlyList<string> Acoes,
    int Paralelismo, int MaximoDeIssues, TimeSpan Validade, IReadOnlyList<int>? Issues = null,
    // Troca sem esvaziar a fila (#452, AD-143).
    Guid? Substitui = null, IReadOnlyList<int>? Refazer = null);

// Operação permanente (#480, AD-154): sem lista, total nem prazo. Havendo autorização em vigor no projeto, a proposta já a substitui.
public sealed record NovaOperacaoDto(string Alias, IReadOnlyList<string> Grupos, IReadOnlyList<string> Acoes, int Demandas, int Sessoes);

// Autorização por projeto (#419, AD-112): o projeto operacional pela chave, equipes e agentes pelo nome (a versão é a ativa agora, presa
// pelo hash), ações do catálogo sem repositório, modelos aprovados das de texto livre (hash), usos no total e por dia, e o prazo.
public sealed record NovaAutorizacaoDoProjetoDto(string Projeto, IReadOnlyList<string> Equipes, IReadOnlyList<string> Agentes,
    IReadOnlyList<string> Acoes, int MaximoDeUsos, int MaximoDeUsosPorDia, TimeSpan Validade, IReadOnlyList<string>? Modelos = null,
    IReadOnlyList<LimiteDePlanilhaDto>? Planilhas = null);

// Limite da escrita em planilha numa autorização por projeto (#430, AD-130): a planilha cadastrada (alias), o retângulo com a aba em que a
// escrita precisa caber e o máximo de células de cada pedido. Na consulta, o ID estável da planilha que o alias tinha na proposta: o
// limite vale só para ela.
public sealed record LimiteDePlanilhaDto(string Planilha, string Intervalo, int MaximoDeCelulas)
{
    public string? IdDaPlanilha { get; init; }
}

public sealed record IssueDaEsteiraDto(int Issue, string? Execucao, EstadoDaExecucao? EstadoDaExecucao,
    EstadoDaIssueDaEsteira Estado, string? Motivo, int? PullRequest, DateTimeOffset AtualizadaEm)
{
    // O último sinal do CI da PR lido pelo host (#497, AD-163); só mostra, nunca muda o estado. Nulo sem leitura.
    public Dante.Application.Esteira.SinalDoCiDaPr? Ci { get; init; }
    // A PR entregue ficou atrás da branch principal e a atualização dela espera o dono (#423, AD-134): o motivo, redigido.
    public string? PendenciaDaPr { get; init; }
}

// Na autorização por projeto, Alias, Paralelismo e HashDaPolitica são nulos, e Grupos são as equipes.
public sealed record AutorizacaoPreviaDto(Guid Id, string? Alias, EstadoDaAutorizacaoPrevia Estado, bool Vigente,
    IReadOnlyList<string> Grupos, IReadOnlyList<string> Acoes, IReadOnlyList<int> Issues, int? Paralelismo, int? MaximoDeIssues,
    string? HashDaPolitica, DateTimeOffset CriadaEm, DateTimeOffset? ValidaAte, string Hash, string? Motivo,
    IReadOnlyList<IssueDaEsteiraDto> IssuesAssumidas)
{
    public bool EhPermanente => ValidaAte is null;
    public int? Sessoes { get; init; }
    // Numa operação ainda proposta: o que ela assume ao ser confirmada, da autorização em vigor e das já encerradas do projeto.
    public IReadOnlyList<IssueDaEsteiraDto> Recebe { get; init; } = [];
    public Guid? Substitui { get; init; }
    // Entregues com PR ainda em revisão humana que ficaram em autorização encerrada do mesmo dono e projeto (#497, AD-163): só para
    // mostrar o sinal do CI; não são assumidas por esta autorização nem contam no limite dela.
    public IReadOnlyList<IssueDaEsteiraDto> EmRevisaoHerdadas { get; init; } = [];
    public IReadOnlyList<int> Refazer { get; init; } = [];
    // Autorização por projeto (#419, AD-112).
    public Guid? IdProjeto { get; init; }
    public IReadOnlyList<string> Agentes { get; init; } = [];
    public IReadOnlyList<string> Modelos { get; init; } = [];
    public int? MaximoDeUsos { get; init; }
    public int? MaximoDeUsosPorDia { get; init; }
    public IReadOnlyList<LimiteDePlanilhaDto> Planilhas { get; init; } = [];
    public int Usos { get; init; }
    public int UsosNasUltimas24Horas { get; init; }

    public string HashCurto => Hash[..AprovacaoDeAcaoDto.TamanhoDoHashCurto];
}
