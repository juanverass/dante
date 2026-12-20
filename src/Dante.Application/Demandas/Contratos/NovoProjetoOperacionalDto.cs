namespace Dante.Application.Demandas;

// Repositórios, grupos e agentes são opcionais individualmente; o projeto precisa de ao menos um grupo ou agente.
public sealed record NovoProjetoOperacionalDto(string Chave, string Nome)
{
    public IReadOnlyList<string> AliasesDeRepositorio { get; init; } = [];
    public IReadOnlyList<string> Grupos { get; init; } = [];
    public IReadOnlyList<string> Agentes { get; init; } = [];
    public Guid? IdEspacoDoBrain { get; init; }
    public Guid? IdProjetoDoBrain { get; init; }
}
