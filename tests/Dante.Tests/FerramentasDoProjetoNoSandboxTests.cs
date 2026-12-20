using Dante.Application.Agentes;
using Dante.Domain.Agentes;
using Dante.Infrastructure.Agentes;
using Dante.Infrastructure.Agentes.Sandbox;
using Dante.Infrastructure.Validacao;
using Dante.Worker.Sessions;
using Microsoft.Extensions.Configuration;

namespace Dante.Tests;

// #463 (AD-146): ferramentas de build por projeto na sessão de escrita, só leitura sob /base. Regras que não dependem de
// bubblewrap (rodam no CI); a evidência com bubblewrap real está em FerramentasDoProjetoNoSandboxRealTests.
[System.Runtime.Versioning.SupportedOSPlatform("linux")]
public sealed class FerramentasDoProjetoNoSandboxTests : IDisposable
{
    private const string Home = "/home/u";
    private const string Estado = "/home/u/.dante/sb";
    private readonly string raiz = Path.Combine(Path.GetTempPath(), "dsbp-" + Guid.NewGuid().ToString("N")[..8]);

    public FerramentasDoProjetoNoSandboxTests() => Directory.CreateDirectory(raiz);

    public void Dispose() => EstadoDoSandbox.RemoverSemSeguirLinks(raiz);

    // ---- configuração

    [Fact]
    public void SecaoDoProjetoViraFerramentasDoAliasESemSecaoNadaMuda()
    {
        var opcoes = OpcoesSandboxDeSo.DaConfiguracao(Configuracao(
            ("RaizDoEstado", Estado),
            ("Projetos:fitnessapp:Montagens:0:Origem", "/srv/esteira/fitnessapp/node"),
            ("Projetos:fitnessapp:Montagens:0:Destino", "/base/node"),
            ("Projetos:fitnessapp:Ambiente:npm_config_cache", "/tmp/npm"),
            ("Projetos:fitnessapp:Validacao", "/base/node/validar.sh tudo"),
            ("Projetos:dante:Montagens:0:Origem", "/srv/esteira/dante/dotnet"),
            ("Projetos:dante:Montagens:0:Destino", "/base/dotnet"),
            ("Projetos:dante:Validacao", "dotnet build Dante.sln")), Home);

        var node = opcoes.Projetos["@fitnessapp"];
        Assert.Equal([new MontagemDoProjeto("/srv/esteira/fitnessapp/node", "/base/node")], node.Montagens);
        Assert.Equal("/tmp/npm", node.Ambiente["npm_config_cache"]);
        Assert.Equal("/base/node/validar.sh tudo", node.Validacao);
        // Cada alias só acha a própria seção; alias sem seção não recebe nada.
        Assert.Same(node, opcoes.FerramentasDe("@FitnessApp"));
        Assert.Equal([new MontagemDoProjeto("/srv/esteira/dante/dotnet", "/base/dotnet")], opcoes.FerramentasDe("@dante")!.Montagens);
        Assert.Null(opcoes.FerramentasDe("@outro"));
        Assert.Null(opcoes.FerramentasDe(null));
        Assert.Empty(OpcoesSandboxDeSo.DaConfiguracao(Configuracao(("RaizDoEstado", Estado)), Home).Projetos);
    }

    [Theory]
    // Home, ancestral dela, raiz e diretório de primeiro nível.
    [InlineData("/home/u", "/base/node")]
    [InlineData("/home", "/base/node")]
    [InlineData("/", "/base/node")]
    [InlineData("/srv", "/base/node")]
    // Caminho relativo ou não normalizado.
    [InlineData("srv/node", "/base/node")]
    [InlineData("/srv/x/../node", "/base/node")]
    [InlineData("/srv/node/", "/base/node")]
    // Estado do sandbox (credencial e socket), dentro ou em volta.
    [InlineData("/home/u/.dante/sb/x", "/base/node")]
    [InlineData("/home/u/.dante", "/base/node")]
    // Destino fora de /base, a própria /base ou não normalizado.
    [InlineData("/srv/node", "/opt/node")]
    [InlineData("/srv/node", "/home/agente/node")]
    [InlineData("/srv/node", "/base")]
    [InlineData("/srv/node", "/base/")]
    [InlineData("/srv/node", "/base/../etc")]
    [InlineData("/srv/node", "/base/a/../../etc")]
    [InlineData("/srv/node", "base/node")]
    [InlineData("/srv/node", "")]
    public void MontagemForaDasRegrasRecusaAConfiguracao(string origem, string destino) =>
        Assert.Throws<ArgumentException>(() => Opcoes(Ferramentas(new MontagemDoProjeto(origem, destino))).Validar());

    [Fact]
    public void ARegraDeCaminhoEAMesmaDaValidacao()
    {
        // O que a validação recusa, a sessão recusa; o que ela aceita, a sessão aceita (exceto a própria /base).
        foreach (var (origem, destino) in new[] { ("/home/u", "/base/x"), ("/home", "/base/x"), ("/srv", "/base/x"),
                     ("/srv/x", "/opt/x"), ("/srv/x", "/base/../x"), ("/srv/x/", "/base/x") })
        {
            var json = $$"""{"versao":1,"montagens":[{"origem":"{{origem}}","destino":"{{destino}}"}],"etapas":[{"nome":"a","comando":["/usr/bin/true"]}]}""";
            Assert.Throws<InvalidDataException>(() => ConfiguracaoDaValidacao.Ler(System.Text.Encoding.UTF8.GetBytes(json), Home));
            Assert.Throws<ArgumentException>(() => Opcoes(Ferramentas(new MontagemDoProjeto(origem, destino))).Validar());
        }
        Opcoes(Ferramentas(new MontagemDoProjeto("/home/u/bases/node", "/base/node"))).Validar();
    }

    [Fact]
    public void DestinoRepetidoOuAninhadoRecusa()
    {
        Assert.Throws<ArgumentException>(() => Opcoes(Ferramentas(new("/srv/a/x", "/base/x"), new("/srv/a/y", "/base/x"))).Validar());
        Assert.Throws<ArgumentException>(() => Opcoes(Ferramentas(new("/srv/a/x", "/base/x"), new("/srv/a/y", "/base/x/y"))).Validar());
        Opcoes(Ferramentas(new("/srv/a/x", "/base/x"), new("/srv/a/y", "/base/xy"))).Validar();
    }

    [Theory]
    // Dentro de um bind comum a toda sessão: a base privada ficaria visível para qualquer projeto.
    [InlineData("/usr/local/bases/b")]
    [InlineData("/usr/lib")]
    [InlineData("/etc/ssl/bases/b")]
    [InlineData("/srv/nuget/bases/node")]
    [InlineData("/srv/nuget")]
    // Em volta do cache NuGet global: a base deste projeto o exporia de novo sob /base.
    [InlineData("/srv")]
    public void OrigemSobrepostaAMontagemComumRecusa(string origem)
    {
        var opcoes = new OpcoesSandboxDeSo
        {
            RaizDoEstado = Estado, HomeDoHost = Home, CacheNuGet = "/srv/nuget",
            Projetos = new Dictionary<string, FerramentasDoProjeto> { ["@a"] = Ferramentas(new MontagemDoProjeto(origem, "/base/node")) }
        };
        Assert.Throws<ArgumentException>(opcoes.Validar);
        // O cache global continua como está, ao lado de uma base própria.
        new OpcoesSandboxDeSo
        {
            RaizDoEstado = Estado, HomeDoHost = Home, CacheNuGet = "/srv/nuget",
            Projetos = new Dictionary<string, FerramentasDoProjeto> { ["@a"] = Ferramentas(new MontagemDoProjeto("/srv/esteira/a/node", "/base/node")) }
        }.Validar();
    }

    [Theory]
    // A base de B dentro da de A, em volta dela ou igual: A veria a de B.
    [InlineData("/srv/esteira/a/node", "/srv/esteira/a/node/b")]
    [InlineData("/srv/esteira/a/node/b", "/srv/esteira/a")]
    [InlineData("/srv/esteira/node", "/srv/esteira/node")]
    public void BaseDeUmProjetoNaoSobrepoeADeOutro(string deA, string deB)
    {
        var opcoes = new OpcoesSandboxDeSo
        {
            RaizDoEstado = Estado, HomeDoHost = Home,
            Projetos = new Dictionary<string, FerramentasDoProjeto>
            {
                ["@a"] = Ferramentas(new MontagemDoProjeto(deA, "/base/node")),
                ["@b"] = Ferramentas(new MontagemDoProjeto(deB, "/base/node"))
            }
        };
        Assert.Contains("se sobrepõe", Assert.Throws<ArgumentException>(opcoes.Validar).Message);
    }

    [Fact]
    public void OrigensDoMesmoProjetoRepetidasOuAninhadasRecusam()
    {
        Assert.Throws<ArgumentException>(() => Opcoes(Ferramentas(new("/srv/a/x", "/base/x"), new("/srv/a/x", "/base/y"))).Validar());
        Assert.Throws<ArgumentException>(() => Opcoes(Ferramentas(new("/srv/a", "/base/x"), new("/srv/a/y", "/base/y"))).Validar());
        new OpcoesSandboxDeSo
        {
            RaizDoEstado = Estado, HomeDoHost = Home, CacheNuGet = "/srv/nuget",
            Projetos = new Dictionary<string, FerramentasDoProjeto>
            {
                ["@a"] = Ferramentas(new("/srv/esteira/a/node", "/base/node"), new("/srv/esteira/a/browsers", "/base/browsers")),
                ["@b"] = Ferramentas(new MontagemDoProjeto("/srv/esteira/b/node", "/base/node"))
            }
        }.Validar();
    }

    [Fact]
    public void NaAberturaABaseDentroDoQueASessaoJaMontaRecusa()
    {
        var home = Path.Combine(raiz, "home");
        var estado = Path.Combine(raiz, "e");
        var nuget = Path.Combine(raiz, "nuget");
        var base_ = Path.Combine(nuget, "node");
        Directory.CreateDirectory(base_);
        var falha = Assert.Throws<AgentProcessStartException>(() =>
            Ferramentas(new MontagemDoProjeto(base_, "/base/node")).Resolver("@a", home, estado, [nuget]));
        Assert.Contains("se sobrepõe", falha.Message);
        Assert.Contains("Sessão recusada", falha.Message);
    }

    [Theory]
    [InlineData("PATH")]
    [InlineData("HOME")]
    [InlineData("NUGET_PACKAGES")]
    [InlineData("HTTPS_PROXY")]
    [InlineData("LD_PRELOAD")]
    [InlineData("GIT_DIR")]
    [InlineData("DANTE_BRAIN_SENHA")]
    [InlineData("Telegram__BotToken")]
    [InlineData("ConnectionStrings__Dante")]
    [InlineData("GH_TOKEN")]
    [InlineData("ANTHROPIC_API_KEY")]
    [InlineData("NODE_OPTIONS")]
    [InlineData("MSBUILDDISABLENODEREUSE")]
    [InlineData("NOME-INVALIDO")]
    public void VariavelProibidaNaValidacaoOuNoSandboxRecusa(string nome) =>
        Assert.Throws<ArgumentException>(() => Opcoes(Ferramentas(new MontagemDoProjeto("/srv/a/node", "/base/node")) with
        {
            Ambiente = new Dictionary<string, string> { [nome] = "x" }
        }).Validar());

    [Theory]
    [InlineData("Projetos:FitnessApp:Validacao", "x")]
    [InlineData("Projetos:@fitness:Validacao", "x")]
    [InlineData("Projetos:fitness:Comando", "x")]
    [InlineData("Projetos:fitness:Montagens:0:Modo", "rw")]
    public void SecaoComChaveOuAliasDesconhecidoRecusa(string chave, string valor) =>
        Assert.Throws<ArgumentException>(() => OpcoesSandboxDeSo.DaConfiguracao(Configuracao(("RaizDoEstado", Estado), (chave, valor),
            ("Projetos:fitness:Montagens:0:Origem", "/srv/a/node"), ("Projetos:fitness:Montagens:0:Destino", "/base/node")), Home));

    [Fact]
    public void ProjetoSemComandoDeValidacaoOuSemMontagemRecusa()
    {
        Assert.Throws<ArgumentException>(() => Opcoes(Ferramentas(new MontagemDoProjeto("/srv/a/node", "/base/node")) with { Validacao = "" }).Validar());
        Assert.Throws<ArgumentException>(() => Opcoes(Ferramentas(new MontagemDoProjeto("/srv/a/node", "/base/node")) with { Validacao = "a\nb" }).Validar());
        Assert.Throws<ArgumentException>(() => Opcoes(Ferramentas()).Validar());
    }

    // ---- na abertura da sessão

    [Fact]
    public void OrigemAusenteOuComLinkRecusaASessaoComOMotivo()
    {
        var home = Path.Combine(raiz, "home");
        var estado = Path.Combine(raiz, "e");
        var base_ = Path.Combine(raiz, "bases", "node");
        Directory.CreateDirectory(base_);
        var ferramentas = Ferramentas(new MontagemDoProjeto(base_, "/base/node"));
        Assert.Equal([new MontagemDoProjeto(base_, "/base/node")], ferramentas.Resolver("@a", home, estado));

        var ausente = Assert.Throws<AgentProcessStartException>(() =>
            Ferramentas(new MontagemDoProjeto(base_ + "-ausente", "/base/node")).Resolver("@a", home, estado));
        Assert.Contains("Montagem /base/node do projeto @a", ausente.Message);
        Assert.Contains("inexistente", ausente.Message);

        var link = Path.Combine(raiz, "link");
        Directory.CreateSymbolicLink(link, Path.Combine(raiz, "bases"));
        var comLink = Assert.Throws<AgentProcessStartException>(() =>
            Ferramentas(new MontagemDoProjeto(Path.Combine(link, "node"), "/base/node")).Resolver("@a", home, estado));
        Assert.Contains("link simbólico", comLink.Message);

        var naHome = Assert.Throws<AgentProcessStartException>(() =>
            Ferramentas(new MontagemDoProjeto(home, "/base/node")).Resolver("@a", Path.Combine(home, "u"), estado));
        Assert.Contains("nunca a home", naHome.Message);
    }

    [Fact]
    public async Task ProjetoForaDaEscritaRecusaAntesDoProcesso()
    {
        var estado = Path.Combine(raiz, "e");
        var sandbox = new SandboxDeSo(new OpcoesSandboxDeSo
        {
            RaizDoEstado = estado, Bubblewrap = "/usr/bin/env", Python = "/usr/bin/env", HomeDoHost = Path.Combine(raiz, "home"),
            Provedores = new Dictionary<AgentKind, PerfilDeSandboxDoProvedor> { [AgentKind.Claude] = OpcoesSandboxDeSo.PerfilDoClaude("/home/u") }
        }, new ResolvedorFixo("/usr/bin/true"), null, null, _ => Task.FromResult<IReadOnlyCollection<string>>([]));
        foreach (var modo in new[] { ModoDoSandbox.Leitura, ModoDoSandbox.LeituraIsolada })
        {
            var recusa = await Assert.ThrowsAsync<AgentProcessStartException>(() => sandbox.IniciarAsync(
                new AgentProcessRequest(AgentKind.Claude, raiz, [], IsGeneral: modo == ModoDoSandbox.LeituraIsolada,
                    Sandbox: new PedidoDeSandboxDeSo(modo) { Projeto = "@a" }), new System.Diagnostics.ProcessStartInfo(), CancellationToken.None));
            Assert.Contains("só na sessão de escrita", recusa.Message);
        }
        Assert.False(Directory.Exists(estado) && Directory.EnumerateFileSystemEntries(estado).Any());
    }

    [Theory]
    // A base de @b dentro da raiz gravável de @a, a própria raiz ou em volta dela; @a com e sem seção própria.
    [InlineData("w/a/ferramentas", true)]
    [InlineData("w/a/ferramentas", false)]
    [InlineData("w/a", true)]
    [InlineData("w", false)]
    public async Task RaizDaSessaoSobreABaseDeOutroProjetoRecusa(string baseDeB, bool comSecaoPropria)
    {
        var trabalho = Path.Combine(raiz, "w", "a");
        Directory.CreateDirectory(Path.Combine(raiz, "w", "a", "ferramentas"));
        Directory.CreateDirectory(Path.Combine(raiz, "bases", "a"));
        var (sandbox, estado) = SandboxComProjetos(Path.Combine(raiz, baseDeB), comSecaoPropria ? Path.Combine(raiz, "bases", "a") : null);

        var recusa = await Assert.ThrowsAsync<AgentProcessStartException>(() => Escrever(sandbox, trabalho));
        Assert.Contains("se sobrepõe à base do projeto @b", recusa.Message);
        Assert.Contains(trabalho, recusa.Message);
        Assert.False(Directory.Exists(estado) && Directory.EnumerateFileSystemEntries(estado).Any());
    }

    [Fact]
    public async Task RaizAdicionalOuGitComumSobreABaseDeOutroProjetoRecusa()
    {
        var trabalho = Path.Combine(raiz, "w", "a");
        Directory.CreateDirectory(trabalho);
        var adicional = Path.Combine(raiz, "w", "extra");
        Directory.CreateDirectory(Path.Combine(adicional, "b"));
        var (sandbox, _) = SandboxComProjetos(Path.Combine(adicional, "b"), null);
        var recusa = await Assert.ThrowsAsync<AgentProcessStartException>(() => Escrever(sandbox, trabalho, adicional));
        Assert.Contains($"O caminho {adicional} da sessão se sobrepõe à base do projeto @b", recusa.Message);

        // Worktree cujo Git comum guarda a base de @b: o Git montado só leitura a exporia.
        var comum = Path.Combine(raiz, "repo.git");
        var gitdir = Path.Combine(comum, "worktrees", "a");
        Directory.CreateDirectory(gitdir);
        Directory.CreateDirectory(Path.Combine(comum, "bases", "b"));
        File.WriteAllText(Path.Combine(gitdir, "commondir"), "../..");
        var worktree = Path.Combine(raiz, "wt");
        Directory.CreateDirectory(worktree);
        File.WriteAllText(Path.Combine(worktree, ".git"), "gitdir: " + gitdir);
        (sandbox, _) = SandboxComProjetos(Path.Combine(comum, "bases", "b"), null);
        recusa = await Assert.ThrowsAsync<AgentProcessStartException>(() => Escrever(sandbox, worktree));
        Assert.Contains($"O caminho {comum} da sessão se sobrepõe à base do projeto @b", recusa.Message);
    }

    [Fact]
    public async Task BaseDeOutroProjetoPorLinkDentroDaRaizRecusa()
    {
        // A origem declarada de @b passa por um link que leva à raiz de @a: compara-se também o caminho real.
        var trabalho = Path.Combine(raiz, "w", "a");
        Directory.CreateDirectory(Path.Combine(trabalho, "ferramentas"));
        var atalho = Path.Combine(raiz, "atalho");
        Directory.CreateSymbolicLink(atalho, trabalho);
        var (sandbox, _) = SandboxComProjetos(Path.Combine(atalho, "ferramentas"), null);
        var recusa = await Assert.ThrowsAsync<AgentProcessStartException>(() => Escrever(sandbox, trabalho));
        Assert.Contains("se sobrepõe à base do projeto @b", recusa.Message);
    }

    [Fact]
    public void BaseDeOutroProjetoForaDaSessaoNaoRecusa()
    {
        var opcoes = new OpcoesSandboxDeSo
        {
            RaizDoEstado = Estado, HomeDoHost = Home,
            Projetos = new Dictionary<string, FerramentasDoProjeto>
            {
                ["@a"] = Ferramentas(new MontagemDoProjeto("/srv/esteira/a/node", "/base/node")),
                ["@b"] = Ferramentas(new MontagemDoProjeto("/srv/esteira/b/node", "/base/node"))
            }
        };
        // Prefixo de nome não é ancestral; raízes ao lado das bases passam.
        Assert.Null(opcoes.BaseDeOutroProjetoSobreposta("@a", ["/srv/w/a", "/srv/esteira/b/nodex", "/srv/esteira/bb"]));
        Assert.Null(opcoes.BaseDeOutroProjetoSobreposta(null, ["/srv/w/a"]));
        // A própria base não conta aqui (as regras dela são as do Resolver); a do outro alias conta, com ou sem projeto na sessão.
        Assert.Null(opcoes.BaseDeOutroProjetoSobreposta("@A", ["/srv/esteira/a"]));
        Assert.Equal(("/srv/esteira/a", "@a"), opcoes.BaseDeOutroProjetoSobreposta("@b", ["/srv/esteira/a"]));
        Assert.Equal(("/srv/esteira/b/node/x", "@b"), opcoes.BaseDeOutroProjetoSobreposta(null, ["/srv/esteira/b/node/x"]));
    }

    private (SandboxDeSo Sandbox, string Estado) SandboxComProjetos(string baseDeB, string? baseDeA)
    {
        var estado = Path.Combine(raiz, "e");
        var projetos = new Dictionary<string, FerramentasDoProjeto> { ["@b"] = Ferramentas(new MontagemDoProjeto(baseDeB, "/base/node")) };
        if (baseDeA is not null) projetos["@a"] = Ferramentas(new MontagemDoProjeto(baseDeA, "/base/node"));
        var opcoes = new OpcoesSandboxDeSo
        {
            RaizDoEstado = estado, Bubblewrap = "/usr/bin/env", Python = "/usr/bin/env", HomeDoHost = Path.Combine(raiz, "home"),
            Provedores = new Dictionary<AgentKind, PerfilDeSandboxDoProvedor> { [AgentKind.Claude] = OpcoesSandboxDeSo.PerfilDoClaude("/home/u") },
            Projetos = projetos
        };
        return (new SandboxDeSo(opcoes, new ResolvedorFixo("/usr/bin/true"), null, null,
            _ => Task.FromResult<IReadOnlyCollection<string>>([])), estado);
    }

    private static Task Escrever(SandboxDeSo sandbox, string trabalho, params string[] adicionais) => sandbox.IniciarAsync(
        new AgentProcessRequest(AgentKind.Claude, trabalho, [], IsGeneral: false,
            Sandbox: new PedidoDeSandboxDeSo(ModoDoSandbox.Escrita) { Projeto = "@a", RaizesAdicionais = adicionais }),
        new System.Diagnostics.ProcessStartInfo(), CancellationToken.None);

    // ---- argumentos e ambiente

    [Fact]
    public void SemFerramentasOsArgumentosSaoOsDeAntes()
    {
        string[] esperados =
        [
            "--unshare-all", "--unshare-user", "--disable-userns", "--new-session", "--ro-bind", "/usr", "/usr",
            "--symlink", "usr/bin", "/bin", "--symlink", "usr/sbin", "/sbin", "--symlink", "usr/lib", "/lib",
            "--symlink", "usr/lib64", "/lib64", "--proc", "/proc", "--dev", "/dev",
            "--tmpfs", "/tmp", "--tmpfs", "/run", "--tmpfs", "/home", "--dir", "/etc",
            "--ro-bind-try", "/etc/ssl", "/etc/ssl", "--ro-bind-try", "/etc/ca-certificates", "/etc/ca-certificates",
            "--ro-bind-try", "/etc/dotnet", "/etc/dotnet", "--ro-bind-try", "/etc/alternatives", "/etc/alternatives",
            "--ro-bind-try", "/etc/ld.so.cache", "/etc/ld.so.cache", "--ro-bind-try", "/etc/localtime", "/etc/localtime",
            "--ro-bind", "/e/id/etc/passwd", "/etc/passwd", "--ro-bind", "/e/id/etc/group", "/etc/group",
            "--ro-bind", "/e/id/etc/hosts", "/etc/hosts", "--ro-bind", "/e/id/etc/nsswitch.conf", "/etc/nsswitch.conf",
            "--bind", "/e/id/home", "/home/agente", "--ro-bind", "/h/claude", "/opt/dante/agente/claude",
            "--bind", "/w/principal/E1", "/w/principal/E1", "--ro-bind-try", "/w/principal/E1/.git", "/w/principal/E1/.git",
            "--ro-bind", "/repos/principal/.git", "/repos/principal/.git",
            "--ro-bind", "/srv/nuget", "/home/agente/.nuget/packages",
            "--remount-ro", "/home", "--remount-ro", "/run", "--remount-ro", "/", "--chdir", "/w/principal/E1", "--hostname", "sandbox",
            "--", "/usr/bin/bash", "-c", MontagemDoBubblewrap.InitSemRede, "dante-sandbox", "/opt/dante/agente/claude", "--print"
        ];
        Assert.Equal(esperados, MontagemDoBubblewrap.Argumentos(Plano(ModoDoSandbox.Escrita), ["--print"]));
        Assert.Equal(esperados, MontagemDoBubblewrap.Argumentos(Plano(ModoDoSandbox.Escrita) with { MontagensDoProjeto = [] }, ["--print"]));

        var perfil = OpcoesSandboxDeSo.PerfilDoClaude("/home/u");
        var repositorio = new Dictionary<string, string> { ["PROJETO"] = "ok" };
        Assert.Equal(AmbienteDoSandbox.Montar(perfil, repositorio, true, true, true),
            AmbienteDoSandbox.Montar(perfil, repositorio, true, true, true, doProjeto: null));
    }

    [Fact]
    public void FerramentasEntramSoLeituraAntesDoRemountESoNaEscrita()
    {
        var plano = Plano(ModoDoSandbox.Escrita) with
        {
            MontagensDoProjeto = [new("/srv/esteira/a/node", "/base/node"), new("/srv/esteira/a/browsers", "/base/browsers")]
        };
        var a = MontagemDoBubblewrap.Argumentos(plano, []).ToList();
        var node = Indice(a, "/base/node");
        Assert.True(node > 0);
        Assert.Equal(["--ro-bind", "/srv/esteira/a/node", "/base/node"], a.Skip(node).Take(3));
        Assert.Equal(["--ro-bind", "/srv/esteira/a/browsers", "/base/browsers"], a.Skip(Indice(a, "/base/browsers")).Take(3));
        Assert.True(node < a.IndexOf("--remount-ro"));
        Assert.DoesNotContain(Enumerable.Range(0, a.Count - 2), i => a[i] == "--bind" && a[i + 2].StartsWith("/base", StringComparison.Ordinal));

        Assert.Throws<AgentProcessStartException>(() => MontagemDoBubblewrap.Argumentos(plano with { Modo = ModoDoSandbox.Leitura }, []));
        Assert.Throws<AgentProcessStartException>(() => MontagemDoBubblewrap.Argumentos(plano with
        {
            MontagensDoProjeto = [new("/srv/esteira/a/node", "/home/agente/.bashrc")]
        }, []));
    }

    [Fact]
    public void AmbienteDoProjetoEntraSemPassarPorCimaDoPerfilNemDoDante()
    {
        var perfil = OpcoesSandboxDeSo.PerfilDoClaude("/home/u");
        var ambiente = AmbienteDoSandbox.Montar(perfil, new Dictionary<string, string> { ["NODE_ENV"] = "do-repositorio" },
            comRede: false, comGit: true, comNuGet: false, doProjeto: new Dictionary<string, string>
            {
                ["NODE_ENV"] = "test", ["npm_config_offline"] = "true", ["DISABLE_TELEMETRY"] = "0", ["PATH"] = "/base/node/bin",
                ["LD_PRELOAD"] = "/base/x.so"
            });
        Assert.Equal("test", ambiente["NODE_ENV"]);
        Assert.Equal("true", ambiente["npm_config_offline"]);
        Assert.Equal("1", ambiente["DISABLE_TELEMETRY"]);
        Assert.Equal("/opt/dante/agente:/usr/local/bin:/usr/bin:/bin", ambiente["PATH"]);
        Assert.False(ambiente.ContainsKey("LD_PRELOAD"));
    }

    // ---- driver do Claude e prompt

    [Fact]
    public async Task DriverPedeAsFerramentasDoProjetoDaEscritaEDizComoValidar()
    {
        var lancador = new LancadorComFerramentas(new Dictionary<string, string> { ["@a"] = "Ferramentas em /base/node. Valide com: /base/node/validar.sh tudo" });
        var autorizado = new ConfinamentoDeEscrita([AgentKind.Claude]);
        await using (var driver = new ClaudeSessionDriver(lancador, confinamento: autorizado))
            await Assert.ThrowsAsync<AgentProcessStartException>(() => driver.StartAsync(new AgentSessionStartOptions(raiz,
                Profile: AgentPermissionProfile.Auto, ContextInstructions: "Contrato do repositório.", EscritaConfinada: true, Projeto: "@a")));
        var pedido = lancador.Pedidos[^1];
        Assert.Equal("@a", pedido.Sandbox!.Projeto);
        var prompt = pedido.Arguments[pedido.Arguments.ToList().IndexOf("--append-system-prompt") + 1];
        Assert.Contains("Contrato do repositório.", prompt);
        Assert.Contains("Valide com: /base/node/validar.sh tudo", prompt);

        // Projeto sem seção: pedido com o alias, mas nada no prompt (o sandbox também não monta nada).
        await using (var driver = new ClaudeSessionDriver(lancador, confinamento: autorizado))
            await Assert.ThrowsAsync<AgentProcessStartException>(() => driver.StartAsync(new AgentSessionStartOptions(raiz,
                Profile: AgentPermissionProfile.Auto, EscritaConfinada: true, Projeto: "@b")));
        Assert.DoesNotContain(lancador.Pedidos[^1].Arguments, argumento => argumento.Contains("/base/", StringComparison.Ordinal));

        // Fora da escrita confinada o alias não chega ao sandbox nem ao prompt.
        await using (var comum = new ClaudeSessionDriver(lancador))
            await Assert.ThrowsAsync<AgentProcessStartException>(() => comum.StartAsync(new AgentSessionStartOptions(raiz, Projeto: "@a")));
        Assert.Null(lancador.Pedidos[^1].Sandbox);
        Assert.DoesNotContain(lancador.Pedidos[^1].Arguments, argumento => argumento.Contains("/base/", StringComparison.Ordinal));
    }

    [Fact]
    public void LancadorSoDescreveFerramentasQuandoAtendeOSandbox()
    {
        var opcoes = Opcoes(Ferramentas(new MontagemDoProjeto("/srv/a/node", "/base/node")));
        var sandbox = new SandboxDeSo(opcoes, new ResolvedorFixo("/usr/bin/true"));
        Assert.Contains("/base/node", sandbox.InstrucoesDoProjeto("@a"));
        Assert.Contains("Antes de terminar, valide a entrega na worktree com: /base/node/validar.sh tudo", sandbox.InstrucoesDoProjeto("@a"));
        Assert.DoesNotContain("/srv/a/node", sandbox.InstrucoesDoProjeto("@a"));
        Assert.Null(sandbox.InstrucoesDoProjeto("@b"));
        var estrito = new InteractiveAgentProcessLauncher(new ResolvedorFixo("/usr/bin/true"),
            new OpcoesContencaoAgentes { Modo = ModoContencaoAgentes.Estrito }, sandbox: sandbox);
        Assert.NotNull(estrito.InstrucoesDoProjetoNoSandbox(AgentKind.Claude, "@a"));
        Assert.Null(estrito.InstrucoesDoProjetoNoSandbox(AgentKind.Codex, "@a"));
        var compatibilidade = new InteractiveAgentProcessLauncher(new ResolvedorFixo("/usr/bin/true"),
            new OpcoesContencaoAgentes { Modo = ModoContencaoAgentes.Compatibilidade }, sandbox: sandbox);
        Assert.Null(compatibilidade.InstrucoesDoProjetoNoSandbox(AgentKind.Claude, "@a"));
    }

    private static FerramentasDoProjeto Ferramentas(params MontagemDoProjeto[] montagens) =>
        new() { Montagens = montagens, Validacao = "/base/node/validar.sh tudo" };

    private static OpcoesSandboxDeSo Opcoes(FerramentasDoProjeto ferramentas) => new()
    {
        RaizDoEstado = Estado, HomeDoHost = Home,
        Provedores = new Dictionary<AgentKind, PerfilDeSandboxDoProvedor> { [AgentKind.Claude] = OpcoesSandboxDeSo.PerfilDoClaude(Home) },
        Projetos = new Dictionary<string, FerramentasDoProjeto> { ["@a"] = ferramentas }
    };

    private static PlanoDoSandbox Plano(ModoDoSandbox modo) => new("/h/claude", "claude", modo, "/w/principal/E1", [],
        ["/repos/principal/.git"], "/e/id", ComRede: false, CacheNuGet: "/srv/nuget", DiretorioDoPostgreSql: null);

    private static int Indice(List<string> a, string destino)
    {
        for (var i = 0; i + 2 < a.Count; i++)
            if (a[i] == "--ro-bind" && a[i + 2] == destino) return i;
        return -1;
    }

    private static IConfiguration Configuracao(params (string Chave, string Valor)[] valores) =>
        new ConfigurationBuilder().AddInMemoryCollection(valores.Select(v => KeyValuePair.Create(v.Chave, (string?)v.Valor))).Build();

    private sealed class LancadorComFerramentas(IReadOnlyDictionary<string, string> instrucoes) : IInteractiveAgentProcessLauncher
    {
        public List<AgentProcessRequest> Pedidos { get; } = [];
        public bool SuportaSandboxDeSo(AgentKind agente) => agente == AgentKind.Claude;
        public string? InstrucoesDoProjetoNoSandbox(AgentKind agente, string projeto) => instrucoes.GetValueOrDefault(projeto);
        public Task<InteractiveAgentProcess> StartAsync(AgentProcessRequest request, Func<string, string>? redactOutput = null,
            CancellationToken cancellationToken = default)
        {
            Pedidos.Add(request);
            throw new AgentProcessStartException("capturado");
        }
    }
}
