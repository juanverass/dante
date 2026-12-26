using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using Dante.Application.Agentes;
using Dante.Domain.Agentes;
using Dante.Infrastructure.Agentes;
using Dante.Infrastructure.Agentes.Sandbox;
using Dante.ProcessProbe;
using Dante.Worker.Sessions;
using Microsoft.Extensions.Configuration;

namespace Dante.Tests;

// #341: regras do sandbox de SO que não dependem de bubblewrap nem de systemd (rodam no CI). A evidência real está em
// SandboxDeSoIntegracaoTests (DANTE_TEST_OS_SANDBOX=1) e LiveClaudeSandboxEvidenceTests (DANTE_LIVE_CLAUDE_SANDBOX=1).
[System.Runtime.Versioning.SupportedOSPlatform("linux")]
public sealed class SandboxDeSoTests : IDisposable
{
    private readonly string raiz = Path.Combine(Path.GetTempPath(), "dsbu-" + Guid.NewGuid().ToString("N")[..8]);

    public SandboxDeSoTests() => Directory.CreateDirectory(raiz);

    public void Dispose() => EstadoDoSandbox.RemoverSemSeguirLinks(raiz);

    // ---- configuração e perfis por provider

    [Fact]
    public void OpcoesValidasEPerfilDoClaudeSemSegredoNoAmbiente()
    {
        var opcoes = Opcoes();
        opcoes.Validar();
        var perfil = OpcoesSandboxDeSo.PerfilDoClaude("/home/u");
        Assert.Equal([new DestinoDeEgress("api.anthropic.com", 443)], perfil.Egress);
        Assert.Equal(TipoDeCredencialDoProvedor.ClaudeOAuthSemRenovacao, perfil.Credencial);
        Assert.Equal("/home/u/.claude/.credentials.json", perfil.OrigemDaCredencial);
        Assert.DoesNotContain(perfil.Ambiente.Keys, nome => nome.Contains("TOKEN", StringComparison.OrdinalIgnoreCase) ||
            nome.Contains("KEY", StringComparison.OrdinalIgnoreCase));
    }

    [Theory]
    [InlineData("relativa", "/usr/bin/python3")]
    [InlineData("/home/u/../e", "/usr/bin/python3")]
    [InlineData("/", "/usr/bin/python3")]
    [InlineData("/home", "/usr/bin/python3")]
    [InlineData("/home/u/.dante/sandbox", "/opt/python3")]
    [InlineData("/home/u/um-caminho-muito-longo-para-o-socket-unix-do-proxy-de-egress-do-sandbox-de-so", "/usr/bin/python3")]
    public void ConfiguracaoInvalidaRecusa(string raizDoEstado, string python) =>
        Assert.Throws<ArgumentException>(() => new OpcoesSandboxDeSo
        {
            RaizDoEstado = raizDoEstado, Python = python, HomeDoHost = "/home/u"
        }.Validar());

    [Theory]
    [InlineData("*.anthropic.com:443")]
    [InlineData("1.1.1.1:443")]
    [InlineData("api.anthropic.com:0")]
    [InlineData("api.anthropic.com:70000")]
    [InlineData("api.anthropic.com")]
    [InlineData("api anthropic.com:443")]
    [InlineData("localhost:443")]
    public void DestinoDeEgressSoNomeDnsExatoEPortaValida(string destino) =>
        Assert.Throws<ArgumentException>(() => DestinoDeEgress.Interpretar(destino));

    [Theory]
    [InlineData("PATH")]
    [InlineData("HOME")]
    [InlineData("HTTPS_PROXY")]
    [InlineData("ANTHROPIC_API_KEY")]
    [InlineData("Telegram__BotToken")]
    [InlineData("GH_TOKEN")]
    [InlineData("LD_PRELOAD")]
    [InlineData("DANTE_BRAIN_X")]
    [InlineData("CLAUDE_CODE_OAUTH_TOKEN")]
    [InlineData("NOME-INVALIDO")]
    public void PerfilNaoDefineVariavelReservadaOuDeCredencial(string nome)
    {
        var perfil = OpcoesSandboxDeSo.PerfilDoClaude("/home/u") with { Ambiente = new Dictionary<string, string> { [nome] = "x" } };
        Assert.Throws<ArgumentException>(perfil.Validar);
    }

    [Fact]
    public void LimitesECredencialDoPerfilSaoConferidos()
    {
        var claude = OpcoesSandboxDeSo.PerfilDoClaude("/home/u");
        Assert.Throws<ArgumentException>(() => (claude with { Limites = new LimitesDoSandbox(TimeSpan.Zero, 1L << 30, 64) }).Validar());
        Assert.Throws<ArgumentException>(() => (claude with { Limites = new LimitesDoSandbox(TimeSpan.FromHours(1), 1024, 64) }).Validar());
        Assert.Throws<ArgumentException>(() => (claude with { Limites = new LimitesDoSandbox(TimeSpan.FromHours(1), 1L << 30, 4) }).Validar());
        Assert.Throws<ArgumentException>(() => (claude with { OrigemDaCredencial = null }).Validar());
        Assert.Throws<ArgumentException>(() => (claude with { NomeDoExecutavel = "../claude" }).Validar());
        Assert.Equal(["RuntimeMaxSec=3600s", "MemoryMax=8589934592", "MemorySwapMax=0", "TasksMax=1024", "CollectMode=inactive-or-failed",
                "OOMPolicy=continue"],
            LimitesDoSandbox.Padrao.PropriedadesDoScope());
        Assert.All(LimitesDoSandbox.Padrao.PropriedadesDoScope(), propriedade => Assert.True(ContencaoSystemd.PropriedadeValida(propriedade)));
    }

    [Theory]
    [InlineData("KillMode=none")]
    [InlineData("OOMPolicy=kill")]
    [InlineData("MemoryMax=8G; rm -rf /")]
    [InlineData("TasksMax=infinity")]
    [InlineData("RuntimeMaxSec=${HOME}")]
    [InlineData("ExecStart=/bin/sh")]
    [InlineData("")]
    public void ScopeSoAceitaPropriedadesFixasDeLimite(string propriedade) =>
        Assert.False(ContencaoSystemd.PropriedadeValida(propriedade));

    [Fact]
    public void ConfiguracaoPorProviderSemHardcodeDoPapel()
    {
        var opcoes = OpcoesSandboxDeSo.DaConfiguracao(Configuracao(
            ("RaizDoEstado", "/home/u/.dante/sb"),
            ("Provedores:Claude:PrazoMaximoMinutos", "30"),
            ("Provedores:Claude:MemoriaMaximaMiB", "2048"),
            ("Provedores:Codex:NomeDoExecutavel", "codex"),
            ("Provedores:Codex:Egress:0", "api.openai.com:443"),
            ("Provedores:Codex:Egress:1", "chatgpt.com:443")), "/home/u");
        Assert.Equal(TimeSpan.FromMinutes(30), opcoes.Provedores[AgentKind.Claude].Limites.PrazoMaximo);
        Assert.Equal(2048L * 1024 * 1024, opcoes.Provedores[AgentKind.Claude].Limites.MemoriaMaximaBytes);
        Assert.Equal([new DestinoDeEgress("api.anthropic.com", 443)], opcoes.Provedores[AgentKind.Claude].Egress);
        Assert.Equal(TipoDeCredencialDoProvedor.Nenhuma, opcoes.Provedores[AgentKind.Codex].Credencial);
        Assert.Equal(2, opcoes.Provedores[AgentKind.Codex].Egress.Count);
        // Sem seção, nenhum provider tem sandbox: nada roda nele por omissão.
        Assert.Empty(OpcoesSandboxDeSo.DaConfiguracao(Configuracao(), "/home/u").Provedores);

        Assert.Throws<ArgumentException>(() => OpcoesSandboxDeSo.DaConfiguracao(Configuracao(("Provedores:Gemini:NomeDoExecutavel", "g")), "/home/u"));
        Assert.Throws<ArgumentException>(() => OpcoesSandboxDeSo.DaConfiguracao(Configuracao(("Provedores:Claude:Egress:0", "*.x.com:443")), "/home/u"));
        Assert.Throws<ArgumentException>(() => OpcoesSandboxDeSo.DaConfiguracao(Configuracao(("Provedores:Claude:TarefasMaximas", "muitas")), "/home/u"));
        Assert.Throws<ArgumentException>(() => OpcoesSandboxDeSo.DaConfiguracao(Configuracao(("Provedores:Claude:Credencial", "TokenPessoal")), "/home/u"));
        Assert.Throws<ArgumentException>(() => OpcoesSandboxDeSo.DaConfiguracao(Configuracao(("Provedores:Codex:Egress:0", "api.openai.com:443")), "/home/u"));
    }

    // ---- argumentos do bubblewrap e ambiente

    [Fact]
    public void EscritaMontaSoAsRaizesGravaveisEGitSoLeituraAntesDoRemount()
    {
        var plano = Plano(ModoDoSandbox.Escrita, comRede: true);
        var a = MontagemDoBubblewrap.Argumentos(plano, ["--print", "${Telegram__BotToken}"]);

        Assert.Equal(["--unshare-all", "--unshare-user", "--disable-userns", "--new-session"], a.Take(4));
        // PDEATHSIG é por thread: com o .NET lançando de thread do pool, mataria o sandbox no meio da sessão.
        Assert.DoesNotContain("--die-with-parent", a);
        Assert.DoesNotContain("--share-net", a);
        Assert.DoesNotContain("--cap-add", a);
        Assert.True(Montagem(a, "--bind", "/w/principal/E1"));
        Assert.True(Montagem(a, "--bind", "/w/vinculado/E1"));
        Assert.True(Montagem(a, "--ro-bind-try", "/w/principal/E1/.git"));
        Assert.True(Montagem(a, "--ro-bind", "/repos/principal/.git"));
        Assert.True(Montagem(a, "--ro-bind", "/opt/dante/agente/claude", "/h/versions/2.1.332"));
        Assert.True(Montagem(a, "--bind", "/home/agente", "/e/id/home"));
        Assert.True(Montagem(a, "--ro-bind", "/run/dante-egress", "/e/id/egress"));
        // Git só leitura e remount depois de todas as montagens graváveis.
        Assert.True(Indice(a, "--ro-bind", "/repos/principal/.git") > Indice(a, "--bind", "/w/vinculado/E1"));
        var remount = a.ToList().IndexOf("--remount-ro");
        Assert.True(remount > a.ToList().LastIndexOf("--bind") && remount > a.ToList().LastIndexOf("--ro-bind"));
        Assert.Equal(["--remount-ro", "/home", "--remount-ro", "/run", "--remount-ro", "/"], a.Skip(remount).Take(6));
        // O agente recebe os argumentos literais depois do init fixo; nada de ambiente ou segredo no argv.
        Assert.Equal(["/opt/dante/agente/claude", "--print", "${Telegram__BotToken}"], a.TakeLast(3));
        Assert.Contains(MontagemDoBubblewrap.InitComRede, a);
        Assert.DoesNotContain(a, argumento => argumento.Contains("--setenv", StringComparison.Ordinal) ||
            argumento.Contains("TOKEN=", StringComparison.OrdinalIgnoreCase) || argumento.Contains("Password", StringComparison.Ordinal));
    }

    [Fact]
    public void LeituraNaoTemNenhumaMontagemGravavelAlemDoHomeESemRedeNaoTemPonte()
    {
        var a = MontagemDoBubblewrap.Argumentos(Plano(ModoDoSandbox.Leitura, comRede: false), []);
        Assert.True(Montagem(a, "--ro-bind", "/w/principal/E1"));
        Assert.False(Montagem(a, "--bind", "/w/principal/E1"));
        Assert.Equal(["/home/agente"], Pares(a, "--bind").Select(p => p.Destino));
        Assert.DoesNotContain("/run/dante-egress", a);
        Assert.DoesNotContain("/opt/dante/ponte", a);
        Assert.Contains(MontagemDoBubblewrap.InitSemRede, a);
    }

    [Fact]
    public void AmbienteDoSandboxFiltraORepositorioEFixaOQueEDoDante()
    {
        var perfil = OpcoesSandboxDeSo.PerfilDoClaude("/home/u");
        var ambiente = AmbienteDoSandbox.Montar(perfil, new Dictionary<string, string>
        {
            ["PROJETO"] = "ok", ["Telegram__BotToken"] = "x", ["GH_TOKEN"] = "x", ["GITHUB_TOKEN"] = "x", ["DANTE_BRAIN_X"] = "x",
            ["ConnectionStrings__Dante"] = "x", ["PGPASSWORD"] = "x", ["LD_PRELOAD"] = "x", ["GIT_DIR"] = "/x", ["SSH_AUTH_SOCK"] = "/x",
            ["ANTHROPIC_API_KEY"] = "x", ["PATH"] = "/malicioso", ["HOME"] = "/root", ["HTTPS_PROXY"] = "http://evil",
            ["CLAUDE_CONFIG_DIR"] = "/outro"
        }, comRede: true, comGit: true, comNuGet: true);

        Assert.Equal("ok", ambiente["PROJETO"]);
        Assert.DoesNotContain(ambiente.Values, valor => valor is "x" or "/x" or "/malicioso" or "/root" or "http://evil" or "/outro");
        Assert.Equal("/home/agente", ambiente["HOME"]);
        Assert.Equal("/opt/dante/agente:/usr/local/bin:/usr/bin:/bin", ambiente["PATH"]);
        Assert.Equal("http://127.0.0.1:3128", ambiente["HTTPS_PROXY"]);
        Assert.Equal("1", ambiente["GIT_CONFIG_NOSYSTEM"]);
        Assert.Equal("/home/agente/.nuget/packages", ambiente["NUGET_PACKAGES"]);
        Assert.Equal("/home/agente/.claude", ambiente["CLAUDE_CONFIG_DIR"]);
        var semRede = AmbienteDoSandbox.Montar(perfil, null, comRede: false, comGit: false, comNuGet: false);
        Assert.DoesNotContain(semRede.Keys, nome => nome.Contains("PROXY", StringComparison.OrdinalIgnoreCase));
    }

    // ---- caminhos

    [Fact]
    public void RaizDeTrabalhoNuncaESistemaHomeOuEstadoNemTemLink()
    {
        var home = Path.Combine(raiz, "home");
        var estado = Path.Combine(raiz, "estado");
        var trabalho = Path.Combine(raiz, "w", "E1");
        Directory.CreateDirectory(home);
        Directory.CreateDirectory(estado);
        Directory.CreateDirectory(trabalho);
        Assert.Equal(trabalho, CaminhosDoSandbox.RaizDeTrabalho(trabalho, home, estado));

        foreach (var invalida in new[] { "/", "/usr", "/home", "/tmp", home, raiz, estado, trabalho + "/../E1", "relativa", trabalho + "-inexistente" })
            Assert.Throws<AgentProcessStartException>(() => CaminhosDoSandbox.RaizDeTrabalho(invalida, home, estado));
        var link = Path.Combine(raiz, "link");
        Directory.CreateSymbolicLink(link, Path.Combine(raiz, "w"));
        Assert.Throws<AgentProcessStartException>(() => CaminhosDoSandbox.RaizDeTrabalho(Path.Combine(link, "E1"), home, estado));
    }

    [Fact]
    public void GitComumSoDeWorktreeESemCredencialNoConfig()
    {
        using var repositorios = new RepositorioGitDeTeste(Path.Combine(raiz, "g"));
        var principal = repositorios.Criar("principal");
        Assert.Throws<AgentProcessStartException>(() => CaminhosDoSandbox.DiretorioGitComum(principal.Caminho));
        var worktree = Path.Combine(raiz, "g", "wt");
        RepositorioGitDeTeste.Git(principal.Caminho, "worktree", "add", "-q", "-b", "dante/t/e1", worktree);
        Assert.Equal(Path.Combine(principal.Caminho, ".git"), CaminhosDoSandbox.DiretorioGitComum(worktree));
        Assert.Null(CaminhosDoSandbox.DiretorioGitComum(Path.Combine(raiz, "g")));

        foreach (var (chave, valor) in new[] { ("http.extraheader", "AUTHORIZATION: basic x"), ("credential.helper", "store"),
                     ("remote.origin.url", "https://usuario:segredo@github.com/x/y.git") })
        {
            RepositorioGitDeTeste.Git(principal.Caminho, "config", chave, valor);
            Assert.Throws<AgentProcessStartException>(() => CaminhosDoSandbox.DiretorioGitComum(worktree));
            RepositorioGitDeTeste.Git(principal.Caminho, "config", "--unset", chave);
        }
        RepositorioGitDeTeste.Git(principal.Caminho, "config", "remote.origin.url", "https://github.com/x/y.git");
        Assert.NotNull(CaminhosDoSandbox.DiretorioGitComum(worktree));
    }

    // ---- credencial mínima

    [Fact]
    public void CredencialDoClaudeLevaSoOAccessTokenEMetadados()
    {
        var origem = Credencial(DateTimeOffset.UtcNow.AddHours(3));
        var home = Path.Combine(raiz, "home");
        Directory.CreateDirectory(home);
        var perfil = OpcoesSandboxDeSo.PerfilDoClaude("/home/u") with { OrigemDaCredencial = origem };

        var vence = CredencialMinima.Gravar(perfil, home, DateTimeOffset.UtcNow);

        var arquivo = Path.Combine(home, ".claude", ".credentials.json");
        var oauth = JsonNode.Parse(File.ReadAllText(arquivo))!["claudeAiOauth"]!.AsObject();
        Assert.Equal(["accessToken", "expiresAt", "scopes", "subscriptionType", "rateLimitTier"], oauth.Select(p => p.Key));
        Assert.Equal("acesso-341", (string)oauth["accessToken"]!);
        Assert.DoesNotContain("refresh", File.ReadAllText(arquivo), StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("conta-341", File.ReadAllText(arquivo));
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(arquivo));
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute, File.GetUnixFileMode(Path.Combine(home, ".claude")));
        Assert.NotNull(vence);
        // Arquivo existente (ou link plantado) nunca é sobrescrito nem seguido.
        Assert.Throws<IOException>(() => CredencialMinima.Gravar(perfil, home, DateTimeOffset.UtcNow));
    }

    [Fact]
    public void CredencialQueVenceAntesDaSessaoOuMalformadaRecusaSemExporToken()
    {
        var agora = DateTimeOffset.UtcNow;
        var curta = Credencial(agora.AddMinutes(30));
        var erro = Assert.Throws<CredencialDoSandboxInsuficienteException>(() => CredencialMinima.DoClaude(curta, agora, TimeSpan.FromMinutes(65)));
        Assert.Contains("Renove o login no host", erro.Message);
        Assert.DoesNotContain("acesso-341", erro.Message);
        Assert.Throws<CredencialDoSandboxInsuficienteException>(() => CredencialMinima.DoClaude(Credencial(agora.AddHours(-1)), agora, TimeSpan.Zero));

        var semToken = Path.Combine(raiz, "sem-token.json");
        File.WriteAllText(semToken, """{"claudeAiOauth":{"refreshToken":"r","expiresAt":99999999999999}}""");
        Assert.Throws<CredencialDoSandboxInsuficienteException>(() => CredencialMinima.DoClaude(semToken, agora, TimeSpan.Zero));
        var invalida = Path.Combine(raiz, "invalida.json");
        File.WriteAllText(invalida, "{nao e json");
        Assert.Throws<CredencialDoSandboxInsuficienteException>(() => CredencialMinima.DoClaude(invalida, agora, TimeSpan.Zero));
        Assert.Throws<CredencialDoSandboxInsuficienteException>(() => CredencialMinima.DoClaude(Path.Combine(raiz, "ausente.json"), agora, TimeSpan.Zero));
        var link = Path.Combine(raiz, "link.json");
        File.CreateSymbolicLink(link, Credencial(agora.AddHours(3)));
        Assert.Throws<CredencialDoSandboxInsuficienteException>(() => CredencialMinima.DoClaude(link, agora, TimeSpan.Zero));
    }

    // ---- proxy de egress

    [Theory]
    [InlineData("CONNECT api.anthropic.com:443 HTTP/1.1\r\nHost: x\r\n\r\n", true, "api.anthropic.com:443")]
    [InlineData("CONNECT API.Anthropic.COM:443 HTTP/1.1\r\n\r\n", true, "api.anthropic.com:443")]
    [InlineData("CONNECT api.anthropic.com:80 HTTP/1.1\r\n\r\n", false, "api.anthropic.com:80")]
    [InlineData("CONNECT github.com:443 HTTP/1.1\r\n\r\n", false, "github.com:443")]
    [InlineData("CONNECT evil.api.anthropic.com:443 HTTP/1.1\r\n\r\n", false, "evil.api.anthropic.com:443")]
    [InlineData("CONNECT 160.79.104.10:443 HTTP/1.1\r\n\r\n", false, "160.79.104.10:443")]
    [InlineData("GET http://api.anthropic.com/ HTTP/1.1\r\n\r\n", false, "-")]
    [InlineData("CONNECT api.anthropic.com:443\r\n\r\n", false, "-")]
    [InlineData("lixo", false, "-")]
    public async Task ProxyDecideSoPelaAllowlistExata(string pedido, bool permitido, string destino)
    {
        await using var proxy = ProxyDeEgress.Iniciar(Path.Combine(raiz, "p.sock"), [new DestinoDeEgress("api.anthropic.com", 443)]);
        var decisao = proxy.Avaliar(pedido);
        Assert.Equal((permitido, destino), (decisao.Permitido, decisao.Destino));
    }

    [Fact]
    public async Task ProxyTunelaOPermitidoNegaORestoENaoRegistraCabecalhos()
    {
        var socket = Path.Combine(raiz, "egress.sock");
        var conexoes = new List<string>();
        await using var proxy = ProxyDeEgress.Iniciar(socket, [new DestinoDeEgress("api.anthropic.com", 443)], conectar: (host, porta, _) =>
        {
            lock (conexoes) conexoes.Add($"{host}:{porta}");
            return Task.FromResult<Stream>(new Eco());
        });
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(socket));

        var (resposta, eco) = await PedirAsync(socket,
            "CONNECT api.anthropic.com:443 HTTP/1.1\r\nProxy-Authorization: Basic c2VncmVkbw==\r\n\r\n", "ola");
        Assert.StartsWith("HTTP/1.1 200", resposta);
        Assert.Equal("ola", eco);
        Assert.StartsWith("HTTP/1.1 403", (await PedirAsync(socket, "CONNECT github.com:443 HTTP/1.1\r\n\r\n", null)).Resposta);
        Assert.StartsWith("HTTP/1.1 403", (await PedirAsync(socket, "GET http://api.anthropic.com/ HTTP/1.1\r\nCookie: s=1\r\n\r\n", null)).Resposta);

        Assert.Equal(["api.anthropic.com:443"], conexoes);
        var decisoes = proxy.Decisoes;
        Assert.Equal(3, decisoes.Count);
        Assert.DoesNotContain(decisoes, d => (d.Destino + d.Motivo).Contains("c2VncmVkbw", StringComparison.Ordinal) ||
            (d.Destino + d.Motivo).Contains("Cookie", StringComparison.Ordinal));
        await proxy.DisposeAsync();
        Assert.False(File.Exists(socket));
    }

    // ---- estado efêmero

    [Fact]
    public void EstadoNasceSoDoDonoERemocaoNaoSegueLinks()
    {
        var raizDoEstado = Path.Combine(raiz, "e");
        var fora = Path.Combine(raiz, "fora");
        Directory.CreateDirectory(Path.Combine(fora, "sub"));
        File.WriteAllText(Path.Combine(fora, "segredo.txt"), "intacto");
        using var estado = EstadoDoSandbox.Criar(raizDoEstado, 1000, 1000);
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute, File.GetUnixFileMode(estado.Caminho));
        Assert.Contains("agente:x:1000:1000:", File.ReadAllText(Path.Combine(estado.Caminho, "etc", "passwd")));
        Assert.Equal(PonteDeEgress.Script, File.ReadAllText(Path.Combine(estado.Caminho, "ponte", "ponte.py")));
        Assert.Matches("^dante-agent-[0-9a-f]{32}\\.scope$", estado.Unidade);

        // O que um agente deixaria: links para fora (arquivo e diretório) e um diretório sem permissão nenhuma.
        File.CreateSymbolicLink(Path.Combine(estado.Home, "link-arquivo"), Path.Combine(fora, "segredo.txt"));
        Directory.CreateSymbolicLink(Path.Combine(estado.Home, "link-dir"), fora);
        Directory.CreateDirectory(Path.Combine(estado.Home, "trancado", "sub"));
        File.WriteAllText(Path.Combine(estado.Home, "trancado", "sub", "f"), "x");
        File.SetUnixFileMode(Path.Combine(estado.Home, "trancado"), UnixFileMode.None);

        estado.Remover();

        Assert.False(Directory.Exists(estado.Caminho));
        Assert.False(File.Exists(Path.Combine(raizDoEstado, estado.Id + ".trava")));
        Assert.Equal("intacto", File.ReadAllText(Path.Combine(fora, "segredo.txt")));
        Assert.True(Directory.Exists(Path.Combine(fora, "sub")));
    }

    [Fact]
    public void LimpezaDeOrfaosPreservaSessaoVivaEScopeCarregado()
    {
        var raizDoEstado = Path.Combine(raiz, "e");
        using var viva = EstadoDoSandbox.Criar(raizDoEstado, 1000, 1000);
        var comScope = Guid.NewGuid().ToString("N");
        var orfao = Guid.NewGuid().ToString("N");
        Directory.CreateDirectory(Path.Combine(raizDoEstado, comScope, "home"));
        Directory.CreateDirectory(Path.Combine(raizDoEstado, orfao, "home"));
        Directory.CreateDirectory(Path.Combine(raizDoEstado, "nao-e-sessao"));

        var (removidos, mantidos) = EstadoDoSandbox.LimparOrfaos(raizDoEstado, unidade => unidade == $"dante-agent-{comScope}.scope");

        Assert.Equal([orfao], removidos);
        Assert.Equal(new[] { viva.Id, comScope }.Order(), mantidos.Order());
        Assert.True(Directory.Exists(viva.Caminho));
        Assert.True(Directory.Exists(Path.Combine(raizDoEstado, comScope)));
        Assert.True(Directory.Exists(Path.Combine(raizDoEstado, "nao-e-sessao")));
        viva.Remover();
    }

    // ---- nenhuma porta executa um pedido de sandbox sem ele

    [Fact]
    public async Task PedidoComSandboxNuncaRodaSemSandbox()
    {
        var pedido = new AgentProcessRequest(AgentKind.Claude, raiz, ["--version"], Sandbox: new PedidoDeSandboxDeSo(ModoDoSandbox.Escrita));
        var resolvedor = new ResolvedorFixo("/usr/bin/true");
        Assert.False(AgentProcessStartInfo.TryCreate(pedido, resolvedor, out _, out var erro));
        Assert.Contains("sandbox", erro);
        Assert.Equal(AgentProcessStatus.Failed, (await new AgentProcessExecutor(resolvedor).ExecuteAsync(pedido)).Status);

        var semSandbox = new InteractiveAgentProcessLauncher(resolvedor, new OpcoesContencaoAgentes { Modo = ModoContencaoAgentes.Estrito });
        Assert.False(semSandbox.SuportaSandboxDeSo(AgentKind.Claude));
        await Assert.ThrowsAsync<AgentProcessStartException>(() => semSandbox.StartAsync(pedido));

        var sandbox = new SandboxDeSo(Opcoes(), resolvedor);
        var compatibilidade = new InteractiveAgentProcessLauncher(resolvedor,
            new OpcoesContencaoAgentes { Modo = ModoContencaoAgentes.Compatibilidade }, sandbox: sandbox);
        Assert.False(compatibilidade.SuportaSandboxDeSo(AgentKind.Claude));
        Assert.Contains("estrita", (await Assert.ThrowsAsync<AgentProcessStartException>(() => compatibilidade.StartAsync(pedido))).Message);

        var estrito = new InteractiveAgentProcessLauncher(resolvedor, new OpcoesContencaoAgentes { Modo = ModoContencaoAgentes.Estrito }, sandbox: sandbox);
        Assert.True(estrito.SuportaSandboxDeSo(AgentKind.Claude));
        Assert.False(estrito.SuportaSandboxDeSo(AgentKind.Codex));
    }

    [Fact]
    public async Task SandboxRecusaAntesDoProcessoEDesfazOEstado()
    {
        using var repositorios = new RepositorioGitDeTeste(Path.Combine(raiz, "g"));
        var principal = repositorios.Criar("principal");
        var worktree = Path.Combine(raiz, "g", "wt");
        RepositorioGitDeTeste.Git(principal.Caminho, "worktree", "add", "-q", "-b", "dante/t/e1", worktree);
        var raizDoEstado = Path.Combine(raiz, "e");
        // /usr/bin/env existe em qualquer host: as recusas abaixo acontecem antes de chamar o bubblewrap.
        SandboxDeSo Sandbox(PerfilDeSandboxDoProvedor perfil) => new(new OpcoesSandboxDeSo
        {
            RaizDoEstado = raizDoEstado, Bubblewrap = "/usr/bin/env", Python = "/usr/bin/env", HomeDoHost = Path.Combine(raiz, "home"),
            Provedores = new Dictionary<AgentKind, PerfilDeSandboxDoProvedor> { [AgentKind.Claude] = perfil }
        }, new ResolvedorFixo("/usr/bin/true"), null, null, _ => Task.FromResult<IReadOnlyCollection<string>>([]));
        var vencida = OpcoesSandboxDeSo.PerfilDoClaude("/home/u") with { OrigemDaCredencial = Credencial(DateTimeOffset.UtcNow.AddMinutes(10)) };
        var modelo = new System.Diagnostics.ProcessStartInfo();
        Task Iniciar(SandboxDeSo s, AgentProcessRequest r) => s.IniciarAsync(r, modelo, CancellationToken.None);
        var escrita = new PedidoDeSandboxDeSo(ModoDoSandbox.Escrita);

        var credencial = await Assert.ThrowsAsync<AgentProcessStartException>(() => Iniciar(Sandbox(vencida),
            new AgentProcessRequest(AgentKind.Claude, worktree, [], Sandbox: escrita)));
        Assert.Contains("Renove o login no host", credencial.Message);
        Assert.Empty(Directory.EnumerateFileSystemEntries(raizDoEstado));

        var valida = vencida with { OrigemDaCredencial = Credencial(DateTimeOffset.UtcNow.AddHours(3)) };
        await Assert.ThrowsAsync<AgentProcessStartException>(() => Iniciar(Sandbox(valida),
            new AgentProcessRequest(AgentKind.Codex, worktree, [], Sandbox: escrita)));
        await Assert.ThrowsAsync<AgentProcessStartException>(() => Iniciar(Sandbox(valida),
            new AgentProcessRequest(AgentKind.Claude, worktree, [], IsGeneral: true, Sandbox: escrita)));
        await Assert.ThrowsAsync<AgentProcessStartException>(() => Iniciar(Sandbox(valida),
            new AgentProcessRequest(AgentKind.Claude, principal.Caminho, [], Sandbox: escrita)));
        await Assert.ThrowsAsync<AgentProcessStartException>(() => Iniciar(Sandbox(valida),
            new AgentProcessRequest(AgentKind.Claude, worktree, [], Sandbox: escrita with { RaizesAdicionais = [worktree] })));
        await Assert.ThrowsAsync<AgentProcessStartException>(() => Iniciar(Sandbox(valida),
            new AgentProcessRequest(AgentKind.Claude, worktree, [], Sandbox: escrita with { ComCacheNuGet = true })));
        Assert.Empty(Directory.EnumerateFileSystemEntries(raizDoEstado));
    }

    // #511 (AD-168): o vencimento da credencial do host, sem o token, é o que diz à espera por credencial recusada que o login mudou.
    [Fact]
    public void VencimentoAtualLeSoOVencimentoDaCredencialDoHost()
    {
        SandboxDeSo Sandbox(PerfilDeSandboxDoProvedor perfil) => new(new OpcoesSandboxDeSo
        {
            RaizDoEstado = Path.Combine(raiz, "e"), Bubblewrap = "/usr/bin/env", Python = "/usr/bin/env", HomeDoHost = Path.Combine(raiz, "home"),
            Provedores = new Dictionary<AgentKind, PerfilDeSandboxDoProvedor> { [AgentKind.Claude] = perfil }
        }, new ResolvedorFixo("/usr/bin/true"), null, null, _ => Task.FromResult<IReadOnlyCollection<string>>([]));
        var vence = DateTimeOffset.FromUnixTimeMilliseconds(DateTimeOffset.UtcNow.AddHours(3).ToUnixTimeMilliseconds());
        var perfil = OpcoesSandboxDeSo.PerfilDoClaude("/home/u") with { OrigemDaCredencial = Credencial(vence) };

        Assert.Equal(vence, Sandbox(perfil).VencimentoAtual(AgentKind.Claude));
        // Mesmo vencida, a credencial tem vencimento; ausente, não; e a conta sem credencial do host não tem.
        var vencida = DateTimeOffset.FromUnixTimeMilliseconds(DateTimeOffset.UtcNow.AddHours(-1).ToUnixTimeMilliseconds());
        Assert.Equal(vencida, Sandbox(perfil with { OrigemDaCredencial = Credencial(vencida) }).VencimentoAtual(AgentKind.Claude));
        Assert.Null(Sandbox(perfil with { OrigemDaCredencial = Path.Combine(raiz, "ausente.json") }).VencimentoAtual(AgentKind.Claude));
        Assert.Null(Sandbox(perfil).VencimentoAtual(AgentKind.Codex));
    }

    // #511 (AD-168): a marca do login do host muda quando o login é renovado ou trocado e nunca carrega o conteúdo da credencial. Claude:
    // o vencimento; Codex: o instante e o tamanho do arquivo de login regravado, também sem vencimento legível.
    [Fact]
    public void MarcaDoLoginMudaComONovoLoginSemLevarACredencial()
    {
        var home = Path.Combine(raiz, "home-marca");
        var opcoes = new OpcoesSandboxDeSo
        {
            RaizDoEstado = Path.Combine(raiz, "e"), Bubblewrap = "/usr/bin/env", Python = "/usr/bin/env", HomeDoHost = home,
            Provedores = new Dictionary<AgentKind, PerfilDeSandboxDoProvedor>
            {
                [AgentKind.Claude] = OpcoesSandboxDeSo.PerfilDoClaude("/home/u") with
                {
                    OrigemDaCredencial = Credencial(DateTimeOffset.FromUnixTimeMilliseconds(
                        DateTimeOffset.UtcNow.AddHours(3).ToUnixTimeMilliseconds()))
                }
            }
        };
        var sandbox = new SandboxDeSo(opcoes, new ResolvedorFixo("/usr/bin/true"), null, null,
            _ => Task.FromResult<IReadOnlyCollection<string>>([]));
        Assert.NotNull(sandbox.MarcaDoLogin(AgentKind.Claude));

        Assert.Equal(Path.Combine(home, ".codex", "auth.json"), SandboxDeSo.ArquivoDoLoginDoCodex(home, null));
        Assert.Equal(Path.Combine(raiz, "ch", "auth.json"), SandboxDeSo.ArquivoDoLoginDoCodex(home, Path.Combine(raiz, "ch")));
        var arquivo = SandboxDeSo.ArquivoDoLoginDoCodex(home, null);
        Assert.Null(SandboxDeSo.MarcaDoArquivo(arquivo));
        Directory.CreateDirectory(Path.GetDirectoryName(arquivo)!);
        const string segredo = "eyJ-SEGREDO-511";
        File.WriteAllText(arquivo, $"{{\"tokens\":{{\"access_token\":\"{segredo}\"}}}}");
        File.SetLastWriteTimeUtc(arquivo, DateTime.UtcNow.AddMinutes(-10));
        var antes = Assert.IsType<string>(SandboxDeSo.MarcaDoArquivo(arquivo));
        Assert.DoesNotContain(segredo, antes);
        Assert.Equal(antes, SandboxDeSo.MarcaDoArquivo(arquivo));
        // `codex login` regrava o arquivo: outra marca.
        File.WriteAllText(arquivo, $"{{\"tokens\":{{\"access_token\":\"{segredo}-novo\"}}}}");
        Assert.NotEqual(antes, SandboxDeSo.MarcaDoArquivo(arquivo));
    }

    // ---- driver do Claude: escrita confinada só pelo sandbox

    [Fact]
    public async Task DriverDoClaudePedeSandboxDeEscritaSemAprovacaoInterativaNemFerramentas()
    {
        var lancador = new LancadorQueCaptura();
        // Sem a autorização do host (AD-79), nem um lançador que atende sandbox abre a sessão de escrita.
        await using (var semAutorizacao = new ClaudeSessionDriver(lancador))
            Assert.Equal(ConfinamentoDeEscrita.RecusaDoClaude, (await Assert.ThrowsAsync<AgentProtocolException>(() =>
                semAutorizacao.StartAsync(new AgentSessionStartOptions(raiz, Profile: AgentPermissionProfile.Auto,
                    EscritaConfinada: true)))).Message);
        Assert.Empty(lancador.Pedidos);
        await using (var driver = new ClaudeSessionDriver(lancador, confinamento: ClaudeAutorizado))
        {
            await Assert.ThrowsAsync<AgentProcessStartException>(() => driver.StartAsync(new AgentSessionStartOptions(raiz,
                Profile: AgentPermissionProfile.Auto, AdditionalDirectories: ["/w/vinculado"], EscritaConfinada: true)));
        }
        var pedido = Assert.Single(lancador.Pedidos);
        Assert.Equal(new PedidoDeSandboxDeSo(ModoDoSandbox.Escrita, ["/w/vinculado"]).Modo, pedido.Sandbox!.Modo);
        Assert.Equal(["/w/vinculado"], pedido.Sandbox.RaizesAdicionais);
        Assert.Contains("bypassPermissions", pedido.Arguments);
        Assert.Contains("--strict-mcp-config", pedido.Arguments);
        Assert.DoesNotContain("--permission-prompt-tool", pedido.Arguments);
        Assert.DoesNotContain("--mcp-config", pedido.Arguments);

        foreach (var opcoes in new[]
                 {
                     new AgentSessionStartOptions(raiz, Profile: AgentPermissionProfile.Plan, EscritaConfinada: true),
                     new AgentSessionStartOptions(raiz, IsGeneral: true, Profile: AgentPermissionProfile.Auto, EscritaConfinada: true),
                     new AgentSessionStartOptions(raiz, Profile: AgentPermissionProfile.Auto, EscritaConfinada: true,
                         ToolServers: [new AgentToolServer("x", "/bin/x", [], new Dictionary<string, string>(), [])])
                 })
        {
            await using var driver = new ClaudeSessionDriver(lancador, confinamento: ClaudeAutorizado);
            await Assert.ThrowsAsync<AgentProtocolException>(() => driver.StartAsync(opcoes));
        }
        Assert.Single(lancador.Pedidos);

        // Sessão comum continua igual: sem sandbox e com aprovação pelo host.
        await using (var comum = new ClaudeSessionDriver(lancador))
            await Assert.ThrowsAsync<AgentProcessStartException>(() => comum.StartAsync(new AgentSessionStartOptions(raiz)));
        Assert.Null(lancador.Pedidos[^1].Sandbox);
        Assert.Contains("--permission-prompt-tool", lancador.Pedidos[^1].Arguments);
        Assert.DoesNotContain("bypassPermissions", lancador.Pedidos[^1].Arguments);
    }

    [Fact]
    public async Task SessaoDeEscritaConfinadaDoClaudeNaoTrocaDeModo()
    {
        var lancador = new LancadorSimulandoSandbox();
        await using var driver = new ClaudeSessionDriver(lancador, confinamento: ClaudeAutorizado);
        await driver.StartAsync(new AgentSessionStartOptions(AppContext.BaseDirectory, Profile: AgentPermissionProfile.Auto, EscritaConfinada: true));
        await Assert.ThrowsAsync<AgentModeRejectedException>(() => driver.ChangeModeAsync(AgentPermissionProfile.Manual));
        Assert.NotNull(Assert.Single(lancador.Pedidos).Sandbox);
    }

    // O host autorizou a escrita do Claude pelo sandbox de SO (AD-79); só o que a composição opt-in do Worker produz.
    internal static readonly ConfinamentoDeEscrita ClaudeAutorizado = new([AgentKind.Claude]);

    private OpcoesSandboxDeSo Opcoes() => new()
    {
        RaizDoEstado = Path.Combine(raiz, "e"), HomeDoHost = Path.Combine(raiz, "home"),
        Provedores = new Dictionary<AgentKind, PerfilDeSandboxDoProvedor> { [AgentKind.Claude] = OpcoesSandboxDeSo.PerfilDoClaude("/home/u") }
    };

    private static PlanoDoSandbox Plano(ModoDoSandbox modo, bool comRede) => new("/h/versions/2.1.332", "claude", modo,
        "/w/principal/E1", ["/w/vinculado/E1"], ["/repos/principal/.git"], "/e/id", comRede, null, null);

    private static IEnumerable<(string Opcao, string Origem, string Destino)> Pares(IReadOnlyList<string> a, string opcao)
    {
        for (var i = 0; i + 2 < a.Count; i++)
            if (a[i] == opcao) yield return (a[i], a[i + 1], a[i + 2]);
    }

    private static bool Montagem(IReadOnlyList<string> a, string opcao, string destino, string? origem = null) =>
        Pares(a, opcao).Any(p => p.Destino == destino && (origem is null || p.Origem == origem));

    private static int Indice(IReadOnlyList<string> a, string opcao, string destino)
    {
        for (var i = 0; i + 2 < a.Count; i++)
            if (a[i] == opcao && a[i + 2] == destino) return i;
        return -1;
    }

    private string Credencial(DateTimeOffset vence)
    {
        var caminho = Path.Combine(raiz, "cred-" + Guid.NewGuid().ToString("N")[..6] + ".json");
        File.WriteAllText(caminho, new JsonObject
        {
            ["claudeAiOauth"] = new JsonObject
            {
                ["accessToken"] = "acesso-341", ["refreshToken"] = "refresh-341", ["expiresAt"] = vence.ToUnixTimeMilliseconds(),
                ["refreshTokenExpiresAt"] = vence.AddDays(30).ToUnixTimeMilliseconds(), ["scopes"] = new JsonArray("user:inference"),
                ["subscriptionType"] = "max", ["rateLimitTier"] = "t", ["accountUuid"] = "conta-341", ["organizationUuid"] = "org-341"
            }
        }.ToJsonString());
        return caminho;
    }

    private static IConfiguration Configuracao(params (string Chave, string Valor)[] valores) =>
        new ConfigurationBuilder().AddInMemoryCollection(valores.Select(v => KeyValuePair.Create(v.Chave, (string?)v.Valor))).Build();

    private static async Task<(string Resposta, string? Eco)> PedirAsync(string socket, string pedido, string? enviar)
    {
        using var cliente = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        await cliente.ConnectAsync(new UnixDomainSocketEndPoint(socket));
        await using var fluxo = new NetworkStream(cliente);
        await fluxo.WriteAsync(Encoding.Latin1.GetBytes(pedido));
        var resposta = await ProxyDeEgress.LerPedidoAsync(fluxo, CancellationToken.None);
        if (enviar is null) return (resposta, null);
        await fluxo.WriteAsync(Encoding.UTF8.GetBytes(enviar));
        var buffer = new byte[enviar.Length];
        await fluxo.ReadExactlyAsync(buffer);
        return (resposta, Encoding.UTF8.GetString(buffer));
    }

    // Destino falso do túnel: devolve o que recebe.
    private sealed class Eco : Stream
    {
        private readonly System.Threading.Channels.Channel<byte[]> fila = System.Threading.Channels.Channel.CreateUnbounded<byte[]>();
        private byte[] atual = [];
        private int posicao;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (posicao == atual.Length)
            {
                if (!await fila.Reader.WaitToReadAsync(cancellationToken)) return 0;
                atual = await fila.Reader.ReadAsync(cancellationToken);
                posicao = 0;
            }
            var n = Math.Min(buffer.Length, atual.Length - posicao);
            atual.AsMemory(posicao, n).CopyTo(buffer);
            posicao += n;
            return n;
        }
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            fila.Writer.TryWrite(buffer.ToArray());
            return ValueTask.CompletedTask;
        }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        protected override void Dispose(bool disposing) { fila.Writer.TryComplete(); base.Dispose(disposing); }
    }

    // Lançador que atende sandbox e só registra o pedido (nenhum processo).
    private sealed class LancadorQueCaptura : IInteractiveAgentProcessLauncher
    {
        public List<AgentProcessRequest> Pedidos { get; } = [];
        public bool SuportaSandboxDeSo(AgentKind agente) => agente == AgentKind.Claude;
        public Task<InteractiveAgentProcess> StartAsync(AgentProcessRequest request, Func<string, string>? redactOutput = null,
            CancellationToken cancellationToken = default)
        {
            Pedidos.Add(request);
            throw new AgentProcessStartException("capturado");
        }
    }

    // Simula o sandbox rodando o FakeClaude (Dante.ProcessProbe) sem ele: só para exercitar o protocolo da sessão confinada.
    internal sealed class LancadorSimulandoSandbox : IInteractiveAgentProcessLauncher
    {
        private static readonly string Probe = typeof(ProbeMarker).Assembly.Location;
        private static readonly string Runtime = Path.Combine(AppContext.BaseDirectory, "Dante.Tests.runtimeconfig.json");
        private readonly InteractiveAgentProcessLauncher interno = new(new ResolvedorFixo(Dotnet()),
            new OpcoesContencaoAgentes { Modo = ModoContencaoAgentes.Compatibilidade });
        public List<AgentProcessRequest> Pedidos { get; } = [];
        public bool SuportaSandboxDeSo(AgentKind agente) => true;
        public Task<InteractiveAgentProcess> StartAsync(AgentProcessRequest request, Func<string, string>? redactOutput = null,
            CancellationToken cancellationToken = default)
        {
            Pedidos.Add(request);
            return interno.StartAsync(request with
            {
                Sandbox = null, Arguments = ["exec", "--runtimeconfig", Runtime, Probe, "fake-claude", .. request.Arguments]
            }, redactOutput, cancellationToken);
        }

        private static string Dotnet() => (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator)
            .Select(diretorio => Path.Combine(diretorio, "dotnet")).First(File.Exists);
    }
}
