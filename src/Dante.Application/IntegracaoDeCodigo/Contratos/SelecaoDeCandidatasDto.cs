namespace Dante.Application.IntegracaoDeCodigo;

// Resultado de uma seleção de candidatas (#346). Candidatas vêm em ordem determinística (número da Issue, crescente).
// Proxima só existe numa seleção Concluida: lista incompleta, histórico incompleto ou falha nunca indicam trabalho.
// Nada aqui faz claim, comenta, muda label ou inicia agente.
public sealed record SelecaoDeCandidatasDto
{
    public required string Alias { get; init; }
    public required SituacaoDaSelecao Situacao { get; init; }
    public required DateTimeOffset ObtidaEm { get; init; }
    public MotivoDaFalhaDeCodigo? MotivoDaFalha { get; init; }
    public string? Mensagem { get; init; }
    public TimeSpan? RepetirApos { get; init; }
    public RepositorioNoProvedorDto? Base { get; init; }
    public int? VersaoDaPolitica { get; init; }
    public string? HashDaPolitica { get; init; }
    public IReadOnlyList<CandidataDaEsteiraDto> Candidatas { get; init; } = [];
    public IReadOnlyList<ExclusaoDaCandidataDto> Excluidas { get; init; } = [];
    // Issues abertas e autorizadas que só esperam dependência, com todas as dependências declaradas (#464): quanto cada candidata
    // destrava. Vem das mesmas leituras dos gates, sem nenhuma a mais.
    public IReadOnlyDictionary<int, IReadOnlyList<int>> Bloqueadas { get; init; } = new Dictionary<int, IReadOnlyList<int>>();
    // Dependências lidas e não encontradas na mesma seleção, Issues listadas não encontradas na releitura e Issues excluídas pela
    // própria declaração de dependências (sem declaração utilizável, externa, demais, autodependência, ambígua):
    // impedem, direta ou indiretamente, quem depende delas.
    public IReadOnlyList<int> Ilegiveis { get; init; } = [];

    public CandidataDaEsteiraDto? Proxima => Situacao == SituacaoDaSelecao.Concluida ? Candidatas.FirstOrDefault() : null;
}
