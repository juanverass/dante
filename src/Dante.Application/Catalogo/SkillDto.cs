using Dante.Domain.Catalogo;

namespace Dante.Application.Catalogo;

public sealed record SkillDto
{
    public Guid Id { get; init; }
    public string Nome { get; init; } = "";
    public EstadoDaSkill Estado { get; init; }
    public int NumeroDaVersaoAtual { get; init; }
    public int? NumeroDaVersaoAtiva { get; init; }
    public bool Disponivel { get; init; }
    public DateTimeOffset CriadaEm { get; init; }
    public DateTimeOffset AtualizadaEm { get; init; }
    public VersaoDaSkillDto? VersaoAtual { get; init; }
    public VersaoDaSkillDto? VersaoAtiva { get; init; }
    // Só no detalhe, da mais recente para a mais antiga.
    public IReadOnlyList<VersaoDaSkillDto> Versoes { get; init; } = [];
    public IReadOnlyList<AtivacaoDaSkillDto> Ativacoes { get; init; } = [];
}
