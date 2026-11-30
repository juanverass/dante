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
// Revisão confinada é outra capacidade: só o sandbox somente leitura da própria CLI (Codex) a atende, porque a revisão
// precisa do dante_coordenacao, que roda fora de qualquer sandbox de SO (AD-78). Ela nunca recebe escrita.
public sealed class ConfinamentoDeEscrita
{
    public const string RecusaDoClaude =
        "Escrita via Claude não está autorizada neste Worker: exige o sandbox de SO composto e a escrita autorizada pelo " +
        "host para o provider (AD-79). Use um agente com confinamento de escrita comprovado, ou uma tarefa de leitura.";

    public const string RecusaDaRevisao =
        "a revisão de um roteiro roda numa sessão com sandbox somente leitura da própria CLI, hoje só a do Codex; " +
        "use um agente Codex.";

    private readonly HashSet<AgentKind> autorizadosNoSandboxDeSo;

    // Nenhum provider autorizado no sandbox de SO: só o sandbox da própria CLI. É o que vale sem composição opt-in.
    public static ConfinamentoDeEscrita Padrao { get; } = new([]);

    public ConfinamentoDeEscrita(IEnumerable<AgentKind> autorizadosNoSandboxDeSo)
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

    public static string? RecusaDaRevisaoConfinada(AgentKind driver) => driver == AgentKind.Codex ? null : RecusaDaRevisao;
}
