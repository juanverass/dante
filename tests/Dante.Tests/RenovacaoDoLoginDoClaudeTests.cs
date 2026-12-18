using System.Diagnostics;
using System.Text.Json.Nodes;
using Dante.Infrastructure.Agentes.Sandbox;

namespace Dante.Tests;

// AD-141: renovação preventiva do login do Claude no host pelo fluxo da CLI (`claude auth login` com o refresh token por
// variável). A CLI é simulada: nenhum login real é trocado.
[Collection("AmbienteDosAgentes")]
public sealed class RenovacaoDoLoginDoClaudeTests : IDisposable
{
    private const string Refresh = "refresh-secreto-de-teste";
    private readonly string home = Directory.CreateTempSubdirectory("dante-renova-").FullName;
    private string Origem => Path.Combine(home, ".claude", ".credentials.json");

    public RenovacaoDoLoginDoClaudeTests()
    {
        Directory.CreateDirectory(Path.Combine(home, ".claude"));
        Gravar("access-antigo", 1_000, Refresh);
    }

    public void Dispose() => Directory.Delete(home, true);

    [Fact]
    public async Task TrocaORefreshTokenPelaCliNoHostEConfereOLoginGravado()
    {
        if (!OperatingSystem.IsLinux()) return;
        ProcessStartInfo? recebido = null;
        var renovacao = new RenovacaoDoLoginDoClaude(executar: (inicio, _, _) =>
        {
            recebido = inicio;
            Gravar("access-novo", 9_000, "refresh-novo");
            return Task.FromResult(0);
        });
        Assert.Null(await renovacao.RenovarAsync("/usr/bin/claude", Origem, home, default));
        Assert.Equal(["auth", "login"], recebido!.ArgumentList);
        Assert.False(recebido.UseShellExecute);
        Assert.Equal(Refresh, recebido.Environment["CLAUDE_CODE_OAUTH_REFRESH_TOKEN"]);
        Assert.Equal("user:inference user:profile", recebido.Environment["CLAUDE_CODE_OAUTH_SCOPES"]);
        Assert.Equal(home, recebido.Environment["HOME"]);
        // Diretório padrão: CLAUDE_CONFIG_DIR mudaria onde a CLI procura a configuração global.
        Assert.False(recebido.Environment.ContainsKey("CLAUDE_CONFIG_DIR"));
        Assert.False(recebido.Environment.ContainsKey("CLAUDE_CODE_OAUTH_TOKEN"));
    }

    [Fact]
    public async Task ProcessoRealRecebeArgumentosEAmbienteSemShell()
    {
        if (!OperatingSystem.IsLinux()) return;
        var cli = Path.Combine(home, "claude-falso");
        File.WriteAllText(cli, "#!/bin/sh\n" +
            "[ \"$1 $2\" = 'auth login' ] && [ \"$CLAUDE_CODE_OAUTH_REFRESH_TOKEN\" = '" + Refresh + "' ] || exit 3\n" +
            "printf '{\"claudeAiOauth\":{\"accessToken\":\"novo\",\"expiresAt\":5000,\"refreshToken\":\"r2\",\"scopes\":[\"a\"]}}' " +
            "> \"$HOME/.claude/.credentials.json\"\n");
        File.SetUnixFileMode(cli, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        Assert.Null(await new RenovacaoDoLoginDoClaude().RenovarAsync(cli, Origem, home, default));
        Assert.Contains("\"novo\"", File.ReadAllText(Origem));
    }

    [Fact]
    public async Task CredenciaisDoWorkerNaoChegamAoProcessoNemAoRegistro()
    {
        if (!OperatingSystem.IsLinux()) return;
        const string marca = "segredo-marcador-do-worker";
        // Os nomes que o Worker do homelab recebe por EnvironmentFile, e credenciais alternativas do Claude.
        string[] nomes = ["ConnectionStrings__Dante", "DANTE_GITHUB_APP_PILOTO", "DANTE_CI_PILOTO", "Telegram__BotToken", "PGPASSWORD",
            "GITHUB_TOKEN", "GH_TOKEN", "OPENAI_API_KEY", "ANTHROPIC_API_KEY", "ANTHROPIC_AUTH_TOKEN", "CLAUDE_CODE_OAUTH_TOKEN",
            "SEGREDO_SEM_NOME_CONHECIDO"];
        var anteriores = nomes.Append("HTTPS_PROXY").ToDictionary(n => n, Environment.GetEnvironmentVariable);
        var despejo = Path.Combine(home, "ambiente.txt");
        var cli = Path.Combine(home, "claude-falso");
        // Imprime o ambiente também nas saídas: nada delas pode voltar na mensagem.
        File.WriteAllText(cli, $"#!/bin/sh\nenv > '{despejo}'\nenv\nenv >&2\nexit 1\n");
        File.SetUnixFileMode(cli, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        string? falha;
        try
        {
            foreach (var nome in nomes) Environment.SetEnvironmentVariable(nome, $"{marca}-{nome}");
            Environment.SetEnvironmentVariable("HTTPS_PROXY", $"http://usuario:{marca}@proxy:3128");
            falha = await new RenovacaoDoLoginDoClaude().RenovarAsync(cli, Origem, home, default);
        }
        finally
        {
            foreach (var (nome, valor) in anteriores) Environment.SetEnvironmentVariable(nome, valor);
        }
        var recebido = File.ReadAllLines(despejo);
        Assert.DoesNotContain(recebido, linha => linha.Contains(marca, StringComparison.Ordinal));
        Assert.Contains("CLAUDE_CODE_OAUTH_REFRESH_TOKEN=" + Refresh, recebido);
        Assert.Contains("HOME=" + home, recebido);
        Assert.Contains(recebido, linha => linha.StartsWith("PATH=", StringComparison.Ordinal));
        Assert.Contains("saída 1", falha);
        Assert.DoesNotContain(marca, falha);
        Assert.DoesNotContain(Refresh, falha);
        // O refresh token é só do subprocesso.
        Assert.Null(Environment.GetEnvironmentVariable("CLAUDE_CODE_OAUTH_REFRESH_TOKEN"));
    }

    [Fact]
    public async Task SaidaSemLoginNovoEhFalhaSemExporORefreshToken()
    {
        if (!OperatingSystem.IsLinux()) return;
        foreach (var codigo in new[] { 0, 1 })
        {
            var falha = await new RenovacaoDoLoginDoClaude(executar: (_, _, _) => Task.FromResult(codigo))
                .RenovarAsync("/usr/bin/claude", Origem, home, default);
            Assert.NotNull(falha);
            Assert.DoesNotContain(Refresh, falha);
        }
        // Vencimento que não avança também não é renovação.
        var mesmoPrazo = await new RenovacaoDoLoginDoClaude(executar: (_, _, _) =>
        {
            Gravar("access-outro", 1_000, "r2");
            return Task.FromResult(0);
        }).RenovarAsync("/usr/bin/claude", Origem, home, default);
        Assert.NotNull(mesmoPrazo);
    }

    [Fact]
    public async Task SemRefreshTokenOuComOutroProcessoRenovandoNaoChamaACli()
    {
        if (!OperatingSystem.IsLinux()) return;
        var chamadas = 0;
        var renovacao = new RenovacaoDoLoginDoClaude(executar: (_, _, _) => Task.FromResult(++chamadas * 0));
        using (new FileStream(Path.Combine(home, ".claude", RenovacaoDoLoginDoClaude.ArquivoDeLock), FileMode.OpenOrCreate,
                   FileAccess.ReadWrite, FileShare.None))
            Assert.Contains("outro processo", await renovacao.RenovarAsync("/usr/bin/claude", Origem, home, default));
        Gravar("access-antigo", 1_000, null);
        Assert.Contains("refresh token", await renovacao.RenovarAsync("/usr/bin/claude", Origem, home, default));
        Assert.Equal(0, chamadas);
    }

    [Fact]
    public async Task OrigemForaDoPadraoApontaOConfigDirDaCli()
    {
        if (!OperatingSystem.IsLinux()) return;
        var outro = Path.Combine(home, "conta");
        Directory.CreateDirectory(outro);
        File.Move(Origem, Path.Combine(outro, ".credentials.json"));
        string? configDir = null;
        await new RenovacaoDoLoginDoClaude(executar: (inicio, _, _) =>
        {
            configDir = inicio.Environment["CLAUDE_CONFIG_DIR"];
            return Task.FromResult(1);
        }).RenovarAsync("/usr/bin/claude", Path.Combine(outro, ".credentials.json"), home, default);
        Assert.Equal(outro, configDir);
    }

    [Fact]
    public async Task PrazoEsgotadoEhFalhaENaoTravaAProxima()
    {
        if (!OperatingSystem.IsLinux()) return;
        var renovacao = new RenovacaoDoLoginDoClaude(executar: (_, _, _) => throw new TimeoutException());
        Assert.Contains("não renovou", await renovacao.RenovarAsync("/usr/bin/claude", Origem, home, default));
        Assert.Contains("não renovou", await renovacao.RenovarAsync("/usr/bin/claude", Origem, home, default));
    }

    private void Gravar(string access, long venceEm, string? refresh)
    {
        var oauth = new JsonObject
        {
            ["accessToken"] = access, ["expiresAt"] = venceEm, ["scopes"] = new JsonArray("user:inference", "user:profile")
        };
        if (refresh is not null) oauth["refreshToken"] = refresh;
        File.WriteAllText(Origem, new JsonObject { ["claudeAiOauth"] = oauth }.ToJsonString());
    }
}
