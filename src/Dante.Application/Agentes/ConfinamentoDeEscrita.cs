using Dante.Domain.Agentes;

namespace Dante.Application.Agentes;

// De onde vem o confinamento que permite a um driver executar etapa de escrita (AD-79, #343).
// SandboxDaCli: a própria CLI confina por mecanismo do SO e o driver confere a política efetiva no início da sessão
// (Codex: workspace-write com as worktrees como únicas raízes graváveis, /tmp e TMPDIR excluídos, rede desligada e
// approvalPolicy never; o diretório Git comum fica só leitura, AD-71).
// SandboxDeSo: o host roda o processo inteiro da CLI no sandbox de SO da AD-78 (bubblewrap no scope estrito da AD-63);
// só existe quando o Worker compôs o sandbox por opt-in explícito e autorizou a escrita para aquele provider.
public enum OrigemDoConfinamento { SandboxDaCli, SandboxDeSo }

// Escrita é capacidade conferida pelo host, não atributo de provider, de papel nem de prompt (AD-79, que altera a
// AD-71 à luz da AD-78). Uma worktree não é sandbox: só escreve o driver com confinamento comprovado. A instância é a
// do Worker: Padrao (só o sandbox da própria CLI do Codex) quando nada foi composto; com o sandbox de SO composto, mais
// os providers que o host autorizou nele. A montagem da tarefa, o cadastro e a resolução do roteiro, o executor, o
// SessionRegistry e o driver conferem a mesma instância; o driver e o lançador ainda conferem o sandbox efetivo antes
// de qualquer processo, e a falta de qualquer peça recusa (fail-closed).
// Revisão confinada é outra capacidade, com autorização própria (#518, AD-173): o Codex a atende pelo sandbox somente leitura da
// própria CLI; outro provider, só pelo sandbox de SO em modo de leitura, com o dante_coordenacao pela ponte da AD-105, quando o
// host o autoriza na revisão. Autorizar a escrita não autoriza a revisão, nem o contrário. Ela nunca recebe escrita.
public sealed class ConfinamentoDeEscrita
{
    public const string RecusaDoClaude =
        "Escrita via Claude não está autorizada neste Worker: exige o sandbox de SO composto e a escrita autorizada pelo " +
        "host para o provider (AD-79). Use um agente com confinamento de escrita comprovado, ou uma tarefa de leitura.";

    public const string RecusaDaRevisao =
        "a revisão de um roteiro exige uma sessão confinada somente leitura: a da própria CLI do Codex, ou o sandbox de SO com " +
        "a revisão autorizada pelo host para o provider (SandboxDeSo:RevisaoAutorizada). Neste Worker, use um agente Codex.";

    private readonly HashSet<AgentKind> autorizadosNoSandboxDeSo;
    private readonly HashSet<AgentKind> autorizadosNaRevisao;

    // Nenhum provider autorizado no sandbox de SO: só o sandbox da própria CLI. É o que vale sem composição opt-in.
    public static ConfinamentoDeEscrita Padrao { get; } = new([]);

    public ConfinamentoDeEscrita(IEnumerable<AgentKind> autorizadosNoSandboxDeSo,
        IEnumerable<AgentKind>? autorizadosNaRevisao = null)
    {
        ArgumentNullException.ThrowIfNull(autorizadosNoSandboxDeSo);
        var autorizados = autorizadosNoSandboxDeSo.ToArray();
        if (autorizados.Any(driver => !Enum.IsDefined(driver)))
            throw new ArgumentException("Provider desconhecido na autorização de escrita.", nameof(autorizadosNoSandboxDeSo));
        // O Codex escreve pelo sandbox da própria CLI; o driver dele não roda a CLI no sandbox de SO (AD-78).
        if (autorizados.Contains(AgentKind.Codex))
            throw new ArgumentException("O Codex confina a escrita pela própria CLI (AD-71); não há escrita Codex pelo " +
                "sandbox de SO.", nameof(autorizadosNoSandboxDeSo));
        this.autorizadosNoSandboxDeSo = [.. autorizados];
        var revisores = (autorizadosNaRevisao ?? []).ToArray();
        if (revisores.Any(driver => !Enum.IsDefined(driver)))
            throw new ArgumentException("Provider desconhecido na autorização de revisão.", nameof(autorizadosNaRevisao));
        if (revisores.Contains(AgentKind.Codex))
            throw new ArgumentException("O Codex confina a revisão pela própria CLI (AD-69); não há revisão Codex pelo sandbox " +
                "de SO.", nameof(autorizadosNaRevisao));
        this.autorizadosNaRevisao = [.. revisores];
    }

    public IReadOnlyCollection<AgentKind> AutorizadosNoSandboxDeSo => autorizadosNoSandboxDeSo;

    public OrigemDoConfinamento? Origem(AgentKind driver) =>
        driver == AgentKind.Codex ? OrigemDoConfinamento.SandboxDaCli
        : autorizadosNoSandboxDeSo.Contains(driver) ? OrigemDoConfinamento.SandboxDeSo
        : null;

    public bool Suporta(AgentKind driver) => Origem(driver) is not null;

    public string? Recusa(AgentKind driver) => Origem(driver) is not null ? null : driver switch
    {
        AgentKind.Claude => RecusaDoClaude,
        _ => $"O driver {driver} não tem confinamento de escrita comprovado neste Worker."
    };

    public IReadOnlyCollection<AgentKind> AutorizadosNaRevisao => autorizadosNaRevisao;

    public OrigemDoConfinamento? OrigemDaRevisao(AgentKind driver) =>
        driver == AgentKind.Codex ? OrigemDoConfinamento.SandboxDaCli
        : autorizadosNaRevisao.Contains(driver) ? OrigemDoConfinamento.SandboxDeSo
        : null;

    public string? RecusaDaRevisaoConfinada(AgentKind driver) => OrigemDaRevisao(driver) is null ? RecusaDaRevisao : null;
}
