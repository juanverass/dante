using Dante.Domain.Demandas;

namespace Dante.Application.Demandas;

public sealed record ProjetoOperacionalDto
{
    public Guid Id { get; init; }
    public string Chave { get; init; } = "";
    public string Nome { get; init; } = "";
    public EstadoDoProjetoOperacional Estado { get; init; }
    public IReadOnlyList<string> AliasesDeRepositorio { get; init; } = [];
    public IReadOnlyList<string> Grupos { get; init; } = [];
    public IReadOnlyList<string> Agentes { get; init; } = [];
    public Guid? IdEspacoDoBrain { get; init; }
    public Guid? IdProjetoDoBrain { get; init; }
    public DateTimeOffset CriadoEm { get; init; }
    public DateTimeOffset AtualizadoEm { get; init; }
}
