using Dante.Domain.Automacao;

namespace Dante.Application.Automacao;

// Leitura de uma rotina. Versões e ativações vêm só no detalhe (ObterAsync), da mais recente para a mais antiga.
public sealed record RotinaDto
{
    public Guid Id { get; init; }
    public string Nome { get; init; } = "";
    public EstadoDaRotina Estado { get; init; }
    public int NumeroDaVersaoAtual { get; init; }
    public int? NumeroDaVersaoAtiva { get; init; }
    public bool Disparavel { get; init; }
    public DateTimeOffset CriadaEm { get; init; }
    public DateTimeOffset AtualizadaEm { get; init; }
    public VersaoDaRotinaDto? VersaoAtual { get; init; }
    public VersaoDaRotinaDto? VersaoAtiva { get; init; }
    public IReadOnlyList<VersaoDaRotinaDto> Versoes { get; init; } = [];
    public IReadOnlyList<AtivacaoDaRotinaDto> Ativacoes { get; init; } = [];
}
