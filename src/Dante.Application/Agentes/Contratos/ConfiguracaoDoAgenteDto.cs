using Dante.Domain.Agentes;

namespace Dante.Application.Agentes;

// Entrada de uma configuração completa (criação). Modelo e esforço nulos usam o padrão do driver; o catálogo confere os
// dois ao salvar. Repositórios: aliases (@alias), "*" para qualquer um, vazio para só o workspace geral.
// Concessões (AD-116): skills (nome e hash da versão), conectores (nome e ferramentas) e escopo de memória, que exige a
// ferramenta Brain. Só guardadas e exibidas; nenhuma é aplicada a sessões nesta entrega.
public sealed record ConfiguracaoDoAgenteDto
{
    public AgentKind Driver { get; init; }
    public string? Modelo { get; init; }
    public string? Esforco { get; init; }
    public string? Instrucoes { get; init; }
    public IReadOnlyList<CapacidadeDoAgente> Capacidades { get; init; } = [];
    public AgentPermissionProfile PerfilPadrao { get; init; } = AgentPermissionProfile.Plan;
    public AgentPermissionProfile PerfilMaximo { get; init; } = AgentPermissionProfile.Plan;
    public bool PodeEscrever { get; init; }
    public IReadOnlyList<FerramentaDoDante> Ferramentas { get; init; } = [];
    public IReadOnlyList<string> Repositorios { get; init; } = [];
    public LimitesDoAgente Limites { get; init; } = LimitesDoAgente.Nenhum;
    public IReadOnlyList<SkillConcedida> Skills { get; init; } = [];
    public IReadOnlyList<ConectorConcedido> Conectores { get; init; } = [];
    public EscopoDeMemoria Memoria { get; init; } = EscopoDeMemoria.Nenhuma;
}
