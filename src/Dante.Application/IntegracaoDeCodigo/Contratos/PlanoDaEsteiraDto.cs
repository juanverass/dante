namespace Dante.Application.IntegracaoDeCodigo;

// Plano Sombra da esteira (#359): o que uma execução supervisionada faria com a Issue, sob quais gates e com quais
// agentes, montado só por leitura. É dado, não comando: nenhuma parte dele é executada, gravada ou enviada ao GitHub.
// * Selecao: o resultado inteiro da seleção da AD-80 (política, base lida, candidatas e exclusões com motivo);
// * Issue: a candidata do plano, com a identidade presa ao SHA base lido no GitHub; nula quando não há candidata;
// * Grupo, Agentes, Implementador e Revisor: o grupo Roteiro resolvido como uma execução nova o congelaria;
// * Etapas: a sequência prevista; Gates: os oito gates (a–h) com situação e motivo; Riscos: avisos fixos e do caso;
// * HashDaIdentidade: SHA-256 de tudo o que identifica o plano (repositório, Issue, SHA base, política, grupo e versões
//   dos agentes), sem instantes nem leituras de cota. Dois planos com o mesmo hash falam do mesmo objeto; qualquer
//   mudança em um desses fatos muda o hash.
public sealed record PlanoDaEsteiraDto
{
    public required PedidoDoPlanoDaEsteiraDto Pedido { get; init; }
    public required DateTimeOffset ObtidoEm { get; init; }
    public required SituacaoDoPlanoDaEsteira Situacao { get; init; }
    public required SelecaoDeCandidatasDto Selecao { get; init; }
    public IssueDoPlanoDto? Issue { get; init; }
    public string? Grupo { get; init; }
    public int? VersaoDoGrupo { get; init; }
    public string? HashDoGrupo { get; init; }
    public IReadOnlyList<AgenteDoPlanoDto> Agentes { get; init; } = [];
    public string? Implementador { get; init; }
    public string? Revisor { get; init; }
    public IReadOnlyList<EtapaPrevistaDto> Etapas { get; init; } = [];
    public IReadOnlyList<GateDaEsteiraDto> Gates { get; init; } = [];
    public IReadOnlyList<string> Riscos { get; init; } = [];
    public required string HashDaIdentidade { get; init; }

    // O modo Sombra é a única forma do plano: nada nele é efeito.
    public bool Sombra => true;

    public IReadOnlyList<GateDaEsteiraDto> Bloqueadores => Gates.Where(gate => gate.Bloqueia).ToArray();

    public GateDaEsteiraDto Gate(GateDaEsteira gate) => Gates.Single(item => item.Gate == gate);
}
