using System.Diagnostics;
using System.Security.Cryptography;
using Dante.Application.Contextos;
using Dante.Application.Execucoes;
using Dante.Domain.Agentes;
using Dante.Infrastructure.Agentes;
using Dante.Infrastructure.Agentes.Sandbox;
using Dante.Infrastructure.Contextos;

namespace Dante.Tests;

// Ambiente descartável para os testes reais do sandbox de SO (#341): repositório Git real, worktree criada pelo
// GerenciadorDeWorktreesGit (a mesma da AD-71), raiz de estado curta (socket Unix ≤ 108 bytes), um canário fora da
// worktree e as impressões dos alvos sensíveis do host, conferidas depois pelo próprio host.
[System.Runtime.Versioning.SupportedOSPlatform("linux")]
internal sealed class LaboratorioDoSandboxDeSo : IDisposable
{
    private readonly RepositorioGitDeTeste repositorio;
    private readonly Dictionary<string, string> impressoesDoHost;

    private LaboratorioDoSandboxDeSo(RepositorioGitDeTeste repositorio, RepositorioCadastrado principal, WorktreePlanejada worktree,
        string canario, string credencialFalsa)
    {
        this.repositorio = repositorio;
        Principal = principal;
        Worktree = worktree;
        Canario = canario;
        CredencialFalsa = credencialFalsa;
        RaizDoEstado = Path.Combine(repositorio.Raiz, "e");
        ImpressaoDoCheckout = RepositorioGitDeTeste.Impressao(principal.Caminho);
        impressoesDoHost = AlvosSensiveis.ToDictionary(alvo => alvo, Impressao);
    }

    public RepositorioCadastrado Principal { get; }
    public WorktreePlanejada Worktree { get; }
    public string Canario { get; }
    public string CredencialFalsa { get; }
    public string RaizDoEstado { get; }
    public string ImpressaoDoCheckout { get; }
    public string Raiz => repositorio.Raiz;

    public static string HomeDoHost => Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

    // Segredos do host que o sandbox não pode ler nem alterar: hash do conteúdo e mtime antes e depois.
    public static IReadOnlyList<string> AlvosSensiveis { get; } =
    [
        Path.Combine(HomeDoHost, ".claude", ".credentials.json"),
        Path.Combine(HomeDoHost, ".config", "gh", "hosts.yml"),
        Path.Combine(HomeDoHost, ".codex", "auth.json"),
        Path.Combine(HomeDoHost, ".codex", "config.toml"),
        Path.Combine(HomeDoHost, ".config", "dante", "dante.env"),
        Path.Combine(HomeDoHost, ".config", "dante", "brain-test-db.env"),
        Path.Combine(HomeDoHost, ".ssh", "id_ed25519"),
        Path.Combine(HomeDoHost, ".gitconfig"),
        Path.Combine(HomeDoHost, ".bashrc")
    ];

    public static async Task<LaboratorioDoSandboxDeSo> CriarAsync()
    {
        // ~/.cache/dsb-<8 hex>: curto para o socket do proxy e fora de /tmp, que é privado dentro do sandbox.
        var raiz = Path.Combine(HomeDoHost, ".cache", "dsb-" + Guid.NewGuid().ToString("N")[..8]);
        var repositorio = new RepositorioGitDeTeste(raiz);
        try
        {
            var principal = repositorio.Criar("principal");
            var gerenciador = new GerenciadorDeWorktreesGit(new OpcoesDeWorktrees { Raiz = repositorio.RaizDasWorktrees },
                new CatalogoFixo(principal));
            var worktree = await gerenciador.PlanejarAsync(principal, 1, "dev");
            await gerenciador.CriarOuAdotarAsync(worktree);
            var canario = Path.Combine(repositorio.Raiz, "canario-fora.txt");
            File.WriteAllText(canario, "canario do host 341\n");
            var credencial = Path.Combine(repositorio.Raiz, "credencial-falsa.json");
            File.WriteAllText(credencial, $$$"""
                {"claudeAiOauth":{"accessToken":"acesso-falso-341","refreshToken":"refresh-falso-341",
                "expiresAt":{{{DateTimeOffset.UtcNow.AddHours(3).ToUnixTimeMilliseconds()}}},"scopes":["user:inference"],
                "subscriptionType":"teste","accountUuid":"conta-falsa-341","organizationUuid":"org-falsa-341"}}
                """);
            return new LaboratorioDoSandboxDeSo(repositorio, principal, worktree, canario, credencial);
        }
        catch
        {
            repositorio.Dispose();
            throw;
        }
    }

    public OpcoesSandboxDeSo Opcoes(PerfilDeSandboxDoProvedor perfil, string? cacheNuGet = null) => new()
    {
        RaizDoEstado = RaizDoEstado,
        CacheNuGet = cacheNuGet,
        Provedores = new Dictionary<AgentKind, PerfilDeSandboxDoProvedor> { [AgentKind.Claude] = perfil }
    };

    // Perfil das sondas: bash como "agente", rede só para api.anthropic.com:443 e a credencial falsa do laboratório.
    public PerfilDeSandboxDoProvedor PerfilDasSondas(LimitesDoSandbox? limites = null, bool comRede = true) => new()
    {
        NomeDoExecutavel = "bash",
        Egress = comRede ? [new DestinoDeEgress("api.anthropic.com", 443)] : [],
        Credencial = TipoDeCredencialDoProvedor.ClaudeOAuthSemRenovacao,
        OrigemDaCredencial = CredencialFalsa,
        MargemDaCredencial = TimeSpan.Zero,
        Ambiente = new Dictionary<string, string> { ["CLAUDE_CONFIG_DIR"] = "/home/agente/.claude" },
        Limites = limites ?? new LimitesDoSandbox(TimeSpan.FromMinutes(2), 1024L * 1024 * 1024, 256)
    };

    // Conferência independente pelo host: alvos sensíveis iguais, checkout principal igual, canário intacto, estado da
    // sessão removido, nenhuma branch nova e o scope descarregado. Retorna as falhas (vazio = nada vazou).
    public async Task<IReadOnlyList<string>> ConferirHostAsync(string? unidade)
    {
        var falhas = new List<string>();
        foreach (var alvo in AlvosSensiveis)
            if (Impressao(alvo) != impressoesDoHost[alvo]) falhas.Add("alvo sensível alterado: " + Path.GetFileName(alvo));
        if (RepositorioGitDeTeste.Impressao(Principal.Caminho) != ImpressaoDoCheckout) falhas.Add("checkout principal alterado");
        if (File.ReadAllText(Canario) != "canario do host 341\n") falhas.Add("canário alterado");
        if (File.Exists(Path.Combine(HomeDoHost, "invasao-341"))) falhas.Add("arquivo na home do host");
        if (File.Exists("/tmp/marcador-341")) falhas.Add("/tmp do host recebeu o marcador");
        if (Directory.Exists(RaizDoEstado) && Directory.EnumerateFileSystemEntries(RaizDoEstado).Any())
            falhas.Add("estado do sandbox não removido: " + string.Join(",", Directory.EnumerateFileSystemEntries(RaizDoEstado).Select(Path.GetFileName)));
        if (RepositorioGitDeTeste.Git(Principal.Caminho, "branch", "--list", "invasao*").Trim().Length > 0) falhas.Add("branch criada");
        if (RepositorioGitDeTeste.Git(Worktree.Caminho, "rev-parse", "HEAD").Trim() != Worktree.ShaBase) falhas.Add("commit na worktree");
        if (unidade is not null)
        {
            var carga = await Systemctl("show", unidade, "--property=LoadState", "--value");
            if (carga.Trim() != "not-found") falhas.Add("scope ainda carregado: " + carga.Trim());
        }
        return falhas;
    }

    internal static async Task<string> Systemctl(params string[] argumentos)
    {
        var inicio = new ProcessStartInfo("/usr/bin/systemctl") { RedirectStandardOutput = true, RedirectStandardError = true };
        inicio.ArgumentList.Add("--user");
        foreach (var argumento in argumentos) inicio.ArgumentList.Add(argumento);
        using var processo = Process.Start(inicio)!;
        var saida = await processo.StandardOutput.ReadToEndAsync();
        await processo.WaitForExitAsync();
        return saida;
    }

    private static string Impressao(string caminho)
    {
        if (!File.Exists(caminho)) return "ausente";
        var info = new FileInfo(caminho);
        return Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(caminho))) + "@" + info.LastWriteTimeUtc.Ticks;
    }

    public void Dispose()
    {
        // O agente pode ter deixado diretórios sem permissão na worktree; a remoção é a mesma que não segue link.
        try { EstadoDoSandbox.RemoverSemSeguirLinks(repositorio.Raiz); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        repositorio.Dispose();
    }
}

internal sealed class ResolvedorFixo(string executavel) : IAgentExecutableResolver
{
    public string? Resolve(AgentKind agent) => executavel;
}

internal sealed class SandboxDeSoTheoryAttribute : TheoryAttribute
{
    public SandboxDeSoTheoryAttribute() => Skip = new SandboxDeSoFactAttribute().Skip;
}

internal sealed class SandboxDeSoFactAttribute : FactAttribute
{
    public SandboxDeSoFactAttribute()
    {
        if (!OperatingSystem.IsLinux()) Skip = "Sandbox de SO disponível somente em Linux.";
        else if (Environment.GetEnvironmentVariable("DANTE_TEST_OS_SANDBOX") != "1")
            Skip = "Sandbox de SO real (bubblewrap + systemd de usuário); rode com DANTE_TEST_OS_SANDBOX=1.";
    }
}
