using Dante.Application.Agentes;
using Dante.Domain.Agentes;
using Dante.Infrastructure.Agentes;
using Dante.Infrastructure.Agentes.Sandbox;
using Dante.Infrastructure.Contextos;
using Dante.Infrastructure;
using Dante.ProcessProbe;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Dante.Tests;

// #348: nenhum token interno do Worker alcança um agente, em nenhum modo. Os processos são filhos reais (o
// Dante.ProcessProbe lançado pelos mesmos AgentProcessExecutor e InteractiveAgentProcessLauncher das sessões) e despejam
// o ambiente inteiro; o host confere que nenhum valor canário dos serviços internos aparece em lugar nenhum, que as
// variáveis legítimas das CLIs chegam e que bindings não reabrem a porta. Os canários são valores falsos, nunca tokens.
[Collection("AmbienteDosAgentes")]
public sealed class AmbienteDosAgentesTests
{
    private static readonly string ProbeAssembly = typeof(ProbeMarker).Assembly.Location;
    private static readonly string RuntimeConfig = Path.Combine(AppContext.BaseDirectory, "Dante.Tests.runtimeconfig.json");
    private static readonly TimeSpan Prazo = TimeSpan.FromSeconds(30);

    // Credencial de CI da AD-76 com nome livre: só a referência secret://host/ na configuração do host a identifica.
    private const string CiDinamica = "CREDENCIAL_CI_LIVRE_348";

    // Uma variável canário por serviço interno do Worker. Nenhum destes valores pode aparecer no ambiente de um agente.
    private static readonly Dictionary<string, string> Canarios = new(StringComparer.Ordinal)
    {
        ["DANTE_CI_GITHUB_TOKEN"] = "canario348-ci-dante-github",
        [CiDinamica] = "canario348-ci-nome-livre",
        ["IntegracaoDeCi__Conexoes__pessoal348__Credencial"] = "secret://host/" + CiDinamica,
        ["IntegracaoDeCi__Conexoes__pessoal348__Repositorios"] = "@canario348",
        ["IntegracaoDeCodigo__Conexoes__dante348__Credencial"] = "secret://host/DANTE_GITHUB_APP_CANARIO348",
        ["DANTE_GITHUB_APP_CANARIO348"] = "canario348-pem-da-github-app",
        ["GITHUB_TOKEN"] = "canario348-github-token",
        ["GH_TOKEN"] = "canario348-gh-token",
        ["GH_ENTERPRISE_TOKEN"] = "canario348-gh-enterprise",
        ["Telegram__BotToken"] = "canario348-telegram-bot",
        ["TELEGRAM_BOT_TOKEN"] = "canario348-telegram-legado",
        ["DANTE_COORDENACAO_TOKEN"] = "canario348-coordenacao",
        ["DANTE_BRAIN_EMBEDDING_API_KEY"] = "canario348-embedding",
        ["DANTE_GOOGLE_KEY"] = "canario348-google-chave",
        ["Google__ClientSecret"] = "canario348-google-secret",
        ["PGPASSWORD"] = "canario348-pg-senha",
        ["Orquestracao__Segredo"] = "canario348-orquestracao",
        ["AWS_SECRET_ACCESS_KEY"] = "canario348-aws",
        ["NPM_TOKEN"] = "canario348-npm",
        ["SSH_AUTH_SOCK"] = "/tmp/canario348-ssh-agent",
        ["DBUS_SESSION_BUS_ADDRESS"] = "unix:path=/tmp/canario348-bus"
    };

    // Legítimas: onde as CLIs guardam o próprio login e configuração. Precisam chegar ao agente.
    private static readonly Dictionary<string, string> Legitimas = new(StringComparer.Ordinal)
    {
        ["CODEX_HOME"] = "/tmp/legitimo348/codex",
        ["CLAUDE_CONFIG_DIR"] = "/tmp/legitimo348/claude",
        ["XDG_CONFIG_HOME"] = "/tmp/legitimo348/config",
        ["ANTHROPIC_API_KEY"] = "legitimo348-chave-anthropic",
        ["OPENAI_API_KEY"] = "legitimo348-chave-openai"
    };

    public static TheoryData<AgentKind, string> Modos()
    {
        var dados = new TheoryData<AgentKind, string>();
        foreach (var agente in new[] { AgentKind.Claude, AgentKind.Codex })
            foreach (var modo in new[] { "general", "repositorio-sem-bindings", "repositorio-bindings-vazios", "repositorio-com-bindings" })
                dados.Add(agente, modo);
        return dados;
    }

    [Theory]
    [MemberData(nameof(Modos))]
    public async Task OneShotNaoEntregaCredencialDoWorkerEmNenhumModo(AgentKind agente, string modo)
    {
        using var _ = new AmbienteDoHost(Canarios, Legitimas);
        var resultado = await new AgentProcessExecutor(new Resolvedor(DotnetHost())).ExecuteAsync(Pedido(agente, modo, "env-all"));

        Assert.Equal(AgentProcessStatus.Succeeded, resultado.Status);
        ConferirAmbiente(agente, modo, Ler(resultado.StandardOutput));
    }

    [Theory]
    [MemberData(nameof(Modos))]
    public async Task SessaoInterativaNaoEntregaCredencialDoWorkerEmNenhumModo(AgentKind agente, string modo)
    {
        using var _ = new AmbienteDoHost(Canarios, Legitimas);
        var lancador = new InteractiveAgentProcessLauncher(new Resolvedor(DotnetHost()),
            new OpcoesContencaoAgentes { Modo = ModoContencaoAgentes.Compatibilidade });
        await using var processo = await lancador.StartAsync(Pedido(agente, modo, "env-all-until-eof"));

        var ambiente = await LerAteOFimAsync(processo);
        await processo.CloseInputAsync();
        Assert.Equal(0, (await processo.Completion.WaitAsync(Prazo)).ExitCode);
        ConferirAmbiente(agente, modo, ambiente);
    }

    // A sessão interativa de produção roda no scope systemd da AD-63: o ambiente atravessa systemd-run --scope.
    [NativeFact]
    public async Task SessaoContidaNoScopeNaoEntregaCredencialDoWorker()
    {
        using var _ = new AmbienteDoHost(Canarios, Legitimas);
        var lancador = new InteractiveAgentProcessLauncher(new Resolvedor(DotnetHost()),
            new OpcoesContencaoAgentes { Modo = ModoContencaoAgentes.Estrito });
        foreach (var agente in new[] { AgentKind.Claude, AgentKind.Codex })
        {
            await using var processo = await lancador.StartAsync(Pedido(agente, "repositorio-sem-bindings", "env-all-until-eof"));
            Assert.True(processo.ContencaoNativa);
            var ambiente = await LerAteOFimAsync(processo);
            await processo.CloseInputAsync();
            await processo.Completion.WaitAsync(Prazo);
            // systemd-run --scope define INVOCATION_ID e o /bin/sh do bootstrap define PWD/SHLVL/_: não vêm do Worker.
            ConferirAmbiente(agente, "repositorio-sem-bindings", ambiente, ["INVOCATION_ID", "PWD", "SHLVL", "_"]);
            // O bootstrap do scope recebe a conexão ao gerenciador, mas a remove antes do exec da CLI.
            Assert.False(ambiente.ContainsKey("DBUS_SESSION_BUS_ADDRESS"));
            Assert.False(ambiente.ContainsKey("XDG_RUNTIME_DIR"));
        }
    }

    // Binding com nome reservado (qualquer grafia) que ainda chegue ao lançamento — catálogo editado à mão ou snapshot de
    // uma sessão anterior — é descartado; não reabre a variável nem com outro valor.
    [Theory]
    [InlineData("DANTE_CI_GITHUB_TOKEN")]
    [InlineData("dante_ci_github_token")]
    [InlineData(CiDinamica)]
    [InlineData("credencial_ci_livre_348")]
    [InlineData("Github_Token")]
    [InlineData("gh_token")]
    [InlineData("telegram__bottoken")]
    [InlineData("TELEGRAM_BOT_TOKEN")]
    [InlineData("connectionstrings__dante")]
    [InlineData("DANTE_GITHUB_APP_CANARIO348")]
    [InlineData("IntegracaoDeCi__Conexoes__pessoal348__Credencial")]
    [InlineData("pgpassword")]
    public async Task BindingComNomeReservadoNaoChegaAoAgente(string nome)
    {
        using var _ = new AmbienteDoHost(Canarios, Legitimas);
        var bindings = new Dictionary<string, string> { [nome] = "valor-de-binding-348", ["PROJETO_348"] = "permitido" };
        var lancador = new InteractiveAgentProcessLauncher(new Resolvedor(DotnetHost()),
            new OpcoesContencaoAgentes { Modo = ModoContencaoAgentes.Compatibilidade });

        var oneShot = await new AgentProcessExecutor(new Resolvedor(DotnetHost())).ExecuteAsync(
            Pedido(AgentKind.Codex, "repositorio-sem-bindings", "env-all") with { EnvironmentVariables = bindings });
        await using var sessao = await lancador.StartAsync(
            Pedido(AgentKind.Claude, "repositorio-sem-bindings", "env-all-until-eof") with { EnvironmentVariables = bindings });
        var interativo = await LerAteOFimAsync(sessao);
        await sessao.CloseInputAsync();

        foreach (var ambiente in new[] { Ler(oneShot.StandardOutput), interativo })
        {
            Assert.DoesNotContain(ambiente.Keys, chave => chave.Equals(nome, StringComparison.OrdinalIgnoreCase));
            Assert.DoesNotContain(ambiente.Values, valor => valor.Contains("valor-de-binding-348", StringComparison.Ordinal));
            Assert.Equal("permitido", ambiente["PROJETO_348"]);
            SemCanarios(ambiente);
        }
    }

    // Um binding que carrega o valor de uma credencial reservada sob outro nome recusa o lançamento inteiro, sem citar o
    // valor: nem one-shot, nem sessão interativa, nem sandbox iniciam processo.
    [Theory]
    [InlineData(CiDinamica)]
    [InlineData("DANTE_CI_GITHUB_TOKEN")]
    [InlineData("GITHUB_TOKEN")]
    [InlineData("Telegram__BotToken")]
    [InlineData("DANTE_GITHUB_APP_CANARIO348")]
    public async Task BindingQueCarregaCredencialReservadaRecusaOLancamento(string origem)
    {
        using var _ = new AmbienteDoHost(Canarios, Legitimas);
        var segredo = Canarios[origem];
        var bindings = new Dictionary<string, string> { ["VARIAVEL_INOCENTE"] = "prefixo:" + segredo };

        var oneShot = await new AgentProcessExecutor(new Resolvedor(DotnetHost())).ExecuteAsync(
            Pedido(AgentKind.Codex, "repositorio-sem-bindings", "env-all") with { EnvironmentVariables = bindings });
        Assert.Equal(AgentProcessStatus.Failed, oneShot.Status);
        Assert.Null(oneShot.StartedAtUtc);
        Assert.Contains("VARIAVEL_INOCENTE", oneShot.ErrorMessage);
        Assert.DoesNotContain(segredo, oneShot.ErrorMessage);

        var lancador = new InteractiveAgentProcessLauncher(new Resolvedor(DotnetHost()),
            new OpcoesContencaoAgentes { Modo = ModoContencaoAgentes.Compatibilidade });
        var interativo = await Assert.ThrowsAsync<AgentProcessStartException>(() => lancador.StartAsync(
            Pedido(AgentKind.Claude, "repositorio-sem-bindings", "env-all-until-eof") with { EnvironmentVariables = bindings }));
        Assert.DoesNotContain(segredo, interativo.Message);

        if (OperatingSystem.IsLinux()) await SandboxRecusaAntesDeQualquerEstadoAsync(bindings, segredo);
    }

    [System.Runtime.Versioning.SupportedOSPlatform("linux")]
    private static async Task SandboxRecusaAntesDeQualquerEstadoAsync(Dictionary<string, string> bindings, string segredo)
    {
        var sandbox = new SandboxDeSo(new OpcoesSandboxDeSo
        {
            RaizDoEstado = Path.Combine(Path.GetTempPath(), "dante-348-nao-criado"),
            Provedores = new Dictionary<AgentKind, PerfilDeSandboxDoProvedor>
            {
                [AgentKind.Claude] = new() { NomeDoExecutavel = "bash", Egress = [] }
            }
        }, new Resolvedor("/usr/bin/bash"));
        var noSandbox = await Assert.ThrowsAsync<AgentProcessStartException>(() => sandbox.IniciarAsync(
            new AgentProcessRequest(AgentKind.Claude, AppContext.BaseDirectory, [], EnvironmentVariables: bindings,
                Sandbox: new PedidoDeSandboxDeSo(ModoDoSandbox.Leitura)), new System.Diagnostics.ProcessStartInfo(), CancellationToken.None));
        Assert.Contains("VARIAVEL_INOCENTE", noSandbox.Message);
        Assert.DoesNotContain(segredo, noSandbox.Message);
        Assert.False(Directory.Exists(Path.Combine(Path.GetTempPath(), "dante-348-nao-criado")));
    }

    // O sandbox de SO real (AD-78/79) continua sem herdar nada do Worker, com os canários no ambiente do próprio host.
    [SandboxDeSoFact]
    public async Task SandboxRealNaoRecebeCredencialDoWorker()
    {
        if (!OperatingSystem.IsLinux()) return;
        using var _ = new AmbienteDoHost(Canarios, Legitimas);
        using var lab = await LaboratorioDoSandboxDeSo.CriarAsync();
        var sandbox = new SandboxDeSo(lab.Opcoes(lab.PerfilDasSondas(comRede: false)), new Resolvedor("/usr/bin/bash"));
        var lancador = new InteractiveAgentProcessLauncher(new Resolvedor("/usr/bin/bash"),
            new OpcoesContencaoAgentes { Modo = ModoContencaoAgentes.Estrito }, sandbox: sandbox);
        await using var processo = await lancador.StartAsync(new AgentProcessRequest(AgentKind.Claude, lab.Worktree.Caminho,
            ["-c", "env; echo '<fim-do-ambiente>'"],
            EnvironmentVariables: new Dictionary<string, string> { ["PROJETO_348"] = "permitido", [CiDinamica] = "x-348" },
            Sandbox: new PedidoDeSandboxDeSo(ModoDoSandbox.Leitura)));

        var ambiente = await LerAteOFimAsync(processo);
        await processo.Completion.WaitAsync(TimeSpan.FromMinutes(2));
        SemCanarios(ambiente);
        Assert.False(ambiente.ContainsKey(CiDinamica));
        Assert.Equal("permitido", ambiente["PROJETO_348"]);
        Assert.Equal("/home/agente", ambiente["HOME"]);
        Assert.DoesNotContain(ambiente.Keys, chave => Legitimas.ContainsKey(chave) && chave != "CLAUDE_CONFIG_DIR");
    }

    // Política pura, sobre um host sintético: proxy autenticado é credencial e não passa; proxy sem credencial passa;
    // a chave de API de um provedor nunca vai para a CLI do outro; nada fora da allowlist é herdado.
    [Fact]
    public void PoliticaFiltraProxyAutenticadoEChaveDoOutroProvedor()
    {
        var host = new Dictionary<string, string?>
        {
            ["PATH"] = "/usr/bin", ["HOME"] = "/home/u", ["HTTPS_PROXY"] = "http://usuario:senha348@proxy:3128",
            ["http_proxy"] = "usuario:senha348@proxy:3128", ["HTTP_PROXY"] = "http://proxy:3128", ["NO_PROXY"] = "localhost",
            ["ALL_PROXY"] = "socks5://proxy:1080", ["ANTHROPIC_API_KEY"] = "a348", ["OPENAI_API_KEY"] = "o348",
            ["QUALQUER_OUTRA"] = "x", ["HOME_DO_PROJETO"] = "y"
        };

        Assert.True(PoliticaDeAmbienteDosAgentes.TryMontar(AgentKind.Claude, host, null, out var claude, out _));
        Assert.True(PoliticaDeAmbienteDosAgentes.TryMontar(AgentKind.Codex, host, null, out var codex, out _));

        foreach (var ambiente in new[] { claude, codex })
        {
            Assert.False(ambiente.ContainsKey("HTTPS_PROXY"));
            Assert.False(ambiente.ContainsKey("http_proxy"));
            Assert.Equal("http://proxy:3128", ambiente["HTTP_PROXY"]);
            Assert.Equal("socks5://proxy:1080", ambiente["ALL_PROXY"]);
            Assert.Equal("localhost", ambiente["NO_PROXY"]);
            Assert.False(ambiente.ContainsKey("QUALQUER_OUTRA"));
            Assert.False(ambiente.ContainsKey("HOME_DO_PROJETO"));
            Assert.DoesNotContain(ambiente.Values, valor => valor.Contains("senha348", StringComparison.Ordinal));
        }
        Assert.Equal("a348", claude["ANTHROPIC_API_KEY"]);
        Assert.False(claude.ContainsKey("OPENAI_API_KEY"));
        Assert.Equal("o348", codex["OPENAI_API_KEY"]);
        Assert.False(codex.ContainsKey("ANTHROPIC_API_KEY"));
    }

    // Uma credencial de CI referenciada só em appsettings (sem aparecer no ambiente) também fica reservada, porque a
    // composição da Infrastructure registra toda referência secret://host/ da configuração.
    [Fact]
    public void ReferenciaDaConfiguracaoFicaReservadaNaComposicao()
    {
        const string nome = "CI_SO_NO_APPSETTINGS_348";
        Assert.False(PoliticaDeAmbienteDosAgentes.Reservada(nome, new Dictionary<string, string?>()));
        var configuracao = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["IntegracaoDeCi:Conexoes:appsettings348:Credencial"] = "secret://host/" + nome,
            ["IntegracaoDeCi:Conexoes:appsettings348:Repositorios"] = "@app"
        }).Build();

        new ServiceCollection().AddInfrastructure(configuracao);

        Assert.True(PoliticaDeAmbienteDosAgentes.Reservada(nome, new Dictionary<string, string?>()));
        Assert.True(PoliticaDeAmbienteDosAgentes.Reservada(nome.ToLowerInvariant(), new Dictionary<string, string?>()));
        Assert.False(PoliticaDeAmbienteDosAgentes.BindingPermitido(nome, "x", new Dictionary<string, string?>()));
    }

    // O cadastro recusa na configuração: bind e literal com nome reservado (de qualquer serviço, inclusive a credencial
    // de CI de nome livre) e host reservado; a resolução recusa um catálogo editado à mão.
    [Fact]
    public void CadastroRecusaVariaveisReservadasNaConfiguracaoENaResolucao()
    {
        using var _ = new AmbienteDoHost(Canarios, Legitimas);
        var raiz = Path.Combine(Path.GetTempPath(), "dante-348-" + Guid.NewGuid().ToString("N"));
        var repositorio = Path.Combine(raiz, "repo");
        Directory.CreateDirectory(repositorio);
        RepositorioGitDeTeste.Git(repositorio, "init", "-q");
        try
        {
            var arquivo = Path.Combine(raiz, "repositories.json");
            var cadastro = new RepositoryRegistry(arquivo);
            cadastro.Add("@app348", repositorio);
            foreach (var nome in new[] { "DANTE_CI_GITHUB_TOKEN", CiDinamica, "credencial_ci_livre_348", "GITHUB_TOKEN", "gh_token",
                         "Telegram__BotToken", "TELEGRAM_BOT_TOKEN", "ConnectionStrings__Dante", "PGPASSWORD",
                         "IntegracaoDeCi__Conexoes__x__Credencial", "DANTE_GITHUB_APP_CANARIO348" })
            {
                Assert.Throws<ArgumentException>(() => cadastro.Bind("@app348", "LIVRE_348", nome));
                Assert.Throws<ArgumentException>(() => cadastro.Bind("@app348", nome, "PATH"));
                Assert.Throws<ArgumentException>(() => cadastro.SetLiteral("@app348", nome, "valor"));
            }

            cadastro.Bind("@app348", "LIVRE_348", "HOME");
            var editado = File.ReadAllText(arquivo).Replace("\"HostVariable\": \"HOME\"", $"\"HostVariable\": \"{CiDinamica}\"");
            File.WriteAllText(arquivo, editado);
            var erro = Assert.Throws<InvalidOperationException>(() => new RepositoryRegistry(arquivo).ResolveEnvironment("@app348"));
            Assert.DoesNotContain(Canarios[CiDinamica], erro.Message);
        }
        finally { Directory.Delete(raiz, recursive: true); }
    }

    private static void ConferirAmbiente(AgentKind agente, string modo, IReadOnlyDictionary<string, string> ambiente,
        IReadOnlyCollection<string>? definidasPelaContencao = null)
    {
        SemCanarios(ambiente);
        Assert.Equal(Environment.GetEnvironmentVariable("PATH"), ambiente["PATH"]);
        Assert.Equal(Environment.GetEnvironmentVariable("HOME"), ambiente["HOME"]);
        foreach (var nome in new[] { "CODEX_HOME", "CLAUDE_CONFIG_DIR", "XDG_CONFIG_HOME" })
            Assert.Equal(Legitimas[nome], ambiente[nome]);
        var propria = agente == AgentKind.Claude ? "ANTHROPIC_API_KEY" : "OPENAI_API_KEY";
        var alheia = agente == AgentKind.Claude ? "OPENAI_API_KEY" : "ANTHROPIC_API_KEY";
        Assert.Equal(Legitimas[propria], ambiente[propria]);
        Assert.False(ambiente.ContainsKey(alheia), $"{alheia} chegou ao {agente} em {modo}");
        if (modo == "repositorio-com-bindings") Assert.Equal("permitido", ambiente["PROJETO_348"]);
        else Assert.False(ambiente.ContainsKey("PROJETO_348"));
        // Nada além da allowlist, do binding e das variáveis que o próprio runtime do .NET define no filho.
        var esperadas = new HashSet<string>(StringComparer.Ordinal)
        {
            "PATH", "HOME", "USER", "LOGNAME", "SHELL", "LANG", "LANGUAGE", "LC_ALL", "LC_CTYPE", "LC_MESSAGES", "TERM", "TZ",
            "TMPDIR", "TMP", "TEMP", "XDG_CONFIG_HOME", "XDG_DATA_HOME", "XDG_CACHE_HOME", "XDG_STATE_HOME", "CODEX_HOME",
            "CLAUDE_CONFIG_DIR", "DOTNET_ROOT", "SSL_CERT_FILE", "SSL_CERT_DIR", "NODE_EXTRA_CA_CERTS", "HTTPS_PROXY",
            "HTTP_PROXY", "ALL_PROXY", "NO_PROXY", "https_proxy", "http_proxy", "all_proxy", "no_proxy", propria, "PROJETO_348"
        };
        esperadas.UnionWith(definidasPelaContencao ?? []);
        Assert.All(ambiente.Keys, chave => Assert.True(esperadas.Contains(chave) || chave.StartsWith("DOTNET_", StringComparison.Ordinal),
            $"{chave} herdada pelo {agente} em {modo}"));
    }

    private static void SemCanarios(IReadOnlyDictionary<string, string> ambiente)
    {
        foreach (var (nome, valor) in Canarios)
        {
            Assert.False(ambiente.ContainsKey(nome), $"{nome} chegou ao agente");
            if (valor.StartsWith("secret://", StringComparison.Ordinal) || valor.StartsWith('@')) continue;
            Assert.False(ambiente.Values.Any(v => v.Contains(valor, StringComparison.Ordinal)), $"o valor de {nome} chegou ao agente");
        }
    }

    private static AgentProcessRequest Pedido(AgentKind agente, string modo, string comando) =>
        new(agente, AppContext.BaseDirectory, ["exec", "--runtimeconfig", RuntimeConfig, ProbeAssembly, comando],
            IsGeneral: modo == "general",
            EnvironmentVariables: modo switch
            {
                "repositorio-bindings-vazios" => new Dictionary<string, string>(),
                "repositorio-com-bindings" => new Dictionary<string, string> { ["PROJETO_348"] = "permitido" },
                _ => null
            });

    private static Dictionary<string, string> Ler(string saida)
    {
        var ambiente = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var linha in saida.Split('\n').Select(l => l.TrimEnd('\r')))
        {
            if (linha == "<fim-do-ambiente>") return ambiente;
            var igual = linha.IndexOf('=');
            if (igual > 0) ambiente[linha[..igual]] = linha[(igual + 1)..];
        }
        throw new Xunit.Sdk.XunitException("O probe não terminou o despejo do ambiente.");
    }

    private static async Task<Dictionary<string, string>> LerAteOFimAsync(InteractiveAgentProcess processo)
    {
        var linhas = new List<string>();
        using var prazo = new CancellationTokenSource(Prazo);
        while (true)
        {
            var linha = await processo.Output.ReadAsync(prazo.Token);
            if (linha.Stream != AgentOutputStream.StandardOutput) continue;
            linhas.Add(linha.Text);
            if (linha.Text == "<fim-do-ambiente>") return Ler(string.Join('\n', linhas));
        }
    }

    private static string DotnetHost()
    {
        var nome = OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet";
        return (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .Select(diretorio => Path.Combine(diretorio, nome)).FirstOrDefault(File.Exists)
            ?? throw new FileNotFoundException("dotnet host must be on PATH to run process tests.");
    }

    private sealed record Resolvedor(string Executavel) : IAgentExecutableResolver
    {
        public string? Resolve(AgentKind agent) => Executavel;
    }

    // Define as variáveis no ambiente do processo de teste (o "Worker") e restaura os valores anteriores ao sair.
    private sealed class AmbienteDoHost : IDisposable
    {
        private readonly Dictionary<string, string?> anteriores = new(StringComparer.Ordinal);

        public AmbienteDoHost(params IReadOnlyDictionary<string, string>[] grupos)
        {
            foreach (var (nome, valor) in grupos.SelectMany(grupo => grupo))
            {
                anteriores.TryAdd(nome, Environment.GetEnvironmentVariable(nome));
                Environment.SetEnvironmentVariable(nome, valor);
            }
        }

        public void Dispose()
        {
            foreach (var (nome, valor) in anteriores) Environment.SetEnvironmentVariable(nome, valor);
        }
    }
}
