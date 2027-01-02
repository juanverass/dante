using System.Text.Json.Nodes;
using Dante.Application;
using Dante.Application.Agentes;
using Dante.Application.Contextos;
using Dante.Application.Execucoes;
using Dante.Application.Grupos;
using Dante.Domain.Agentes;
using Dante.Domain.Grupos;
using Dante.Infrastructure;
using Dante.Infrastructure.Agentes;
using Dante.Infrastructure.Agentes.Sandbox;
using Dante.Worker;
using Dante.Worker.Coordenacao;
using Dante.Worker.Sessions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Dante.Tests;

// #518 (AD-173): revisão confinada por um provider que não tem sandbox na própria CLI. Capacidade própria, autorizada pelo host,
// independente da escrita; sem ela, sem o sandbox ou sem a ponte do dante_coordenacao, nenhum processo começa.
[System.Runtime.Versioning.SupportedOSPlatform("linux")]
public sealed class RevisaoConfinadaDoClaudeTests
{
    internal static readonly ConfinamentoDeEscrita RevisaoAutorizada = new([], [AgentKind.Claude]);

    [Fact]
    public void RevisaoEEscritaSaoAutorizacoesIndependentes()
    {
        Assert.Null(RevisaoAutorizada.RecusaDaRevisaoConfinada(AgentKind.Claude));
        Assert.Equal(OrigemDoConfinamento.SandboxDeSo, RevisaoAutorizada.OrigemDaRevisao(AgentKind.Claude));
        Assert.Equal(ConfinamentoDeEscrita.RecusaDoClaude, RevisaoAutorizada.Recusa(AgentKind.Claude));
        Assert.Null(SandboxDeSoTests.ClaudeAutorizado.OrigemDaRevisao(AgentKind.Claude));
        // O Codex revisa sempre pela própria CLI, e nunca entra na lista do sandbox de SO.
        foreach (var confinamento in new[] { ConfinamentoDeEscrita.Padrao, RevisaoAutorizada })
            Assert.Equal(OrigemDoConfinamento.SandboxDaCli, confinamento.OrigemDaRevisao(AgentKind.Codex));
        Assert.Contains("AD-69", Assert.Throws<ArgumentException>(() => new ConfinamentoDeEscrita([], [AgentKind.Codex])).Message);
        Assert.Throws<ArgumentException>(() => new ConfinamentoDeEscrita([], [(AgentKind)99]));

        // O papel de revisor no cadastro e na resolução segue a mesma capacidade, e ainda exige declarar revisar.
        PassoDoRoteiro[] roteiro = [new(TipoDePassoDoRoteiro.Revisar, "rev")];
        var rev = new ParticipanteDoGrupo(Guid.NewGuid(), "rev", null, PodeEscrever: false);
        ConfiguracaoDoAgente Claude(params CapacidadeDoAgente[] capacidades) => new(AgentKind.Claude, AgentPermissionProfile.Plan,
            AgentPermissionProfile.Plan, false, capacidades: capacidades, repositorios: ["*"]);
        Assert.Null(ParticipacaoNoRoteiro.Recusa(rev, "claude-rev", Claude(CapacidadeDoAgente.Revisar), roteiro, RevisaoAutorizada));
        Assert.Contains("capacidade revisar", ParticipacaoNoRoteiro.Recusa(rev, "claude-rev", Claude(), roteiro, RevisaoAutorizada));
    }

    [Fact]
    public void HostAutorizaARevisaoPorChavePropriaDesligadaPorPadrao()
    {
        Dictionary<string, string?> Base() => new()
        {
            ["SandboxDeSo:Habilitado"] = "true", ["SandboxDeSo:RaizDoEstado"] = "/tmp/d518-estado",
            ["SandboxDeSo:Bubblewrap"] = "/usr/bin/env", ["SandboxDeSo:Python"] = "/usr/bin/env",
            ["SandboxDeSo:Provedores:Claude:PrazoMaximoMinutos"] = "30", ["SandboxDeSo:EscritaAutorizada:0"] = "Claude"
        };
        ComposicaoDoSandboxDeSo Compor(Dictionary<string, string?> valores) => ComposicaoDoSandboxDeSo.DaConfiguracao(
            Configuracao(valores), "/home/u", ModoContencaoAgentes.Estrito, true, _ => true)!;

        // A configuração de hoje, só com a escrita, não passa a revisar.
        Assert.NotNull(Compor(Base()).Confinamento().RecusaDaRevisaoConfinada(AgentKind.Claude));
        var comRevisao = Base();
        comRevisao["SandboxDeSo:RevisaoAutorizada:0"] = "Claude";
        var confinamento = Compor(comRevisao).Confinamento();
        Assert.Null(confinamento.RecusaDaRevisaoConfinada(AgentKind.Claude));
        Assert.Null(confinamento.Recusa(AgentKind.Claude));

        foreach (var (valor, trecho) in new[] { ("Gemini", "RevisaoAutorizada: Gemini"), ("claude", "RevisaoAutorizada: claude"), ("Codex", "sem perfil") })
        {
            var invalida = Base();
            invalida["SandboxDeSo:RevisaoAutorizada:0"] = valor;
            Assert.Contains(trecho, Assert.Throws<ArgumentException>(() => Compor(invalida)).Message);
        }

        if (Environment.GetEnvironmentVariable("DANTE_AGENT_CONTAINMENT_MODE") is { Length: > 0 } modo && modo != "strict") return;
        // O Worker composto confere a mesma instância em todos os caminhos.
        using var provider = new ServiceCollection().AddLogging().AddApplication().AddInfrastructure(Configuracao(comRevisao))
            .AddWorker(Configuracao(comRevisao)).BuildServiceProvider();
        Assert.Equal(OrigemDoConfinamento.SandboxDeSo,
            provider.GetRequiredService<ConfinamentoDeEscrita>().OrigemDaRevisao(AgentKind.Claude));
    }

    [Fact]
    public async Task DriverRecusaSemAutorizacaoSandboxOuPonteAntesDeQualquerProcesso()
    {
        var comSandbox = new LancadorQueCaptura(suporta: true);
        var semSandbox = new LancadorQueCaptura(suporta: false);
        foreach (var (lancador, confinamento) in new[]
                 {
                     (semSandbox, RevisaoAutorizada), (comSandbox, ConfinamentoDeEscrita.Padrao),
                     // Autorizar a escrita não autoriza a revisão.
                     (comSandbox, SandboxDeSoTests.ClaudeAutorizado)
                 })
        {
            await using var driver = new ClaudeSessionDriver(lancador, confinamento: confinamento);
            Assert.Contains(ConfinamentoDeEscrita.RecusaDaRevisao, (await Assert.ThrowsAsync<AgentProtocolException>(() =>
                driver.StartAsync(Revisao(Coordenacao())))).Message);
        }
        foreach (var opcoes in new[]
                 {
                     Revisao(), Revisao(Coordenacao() with { Confinado = null }), Revisao(Coordenacao() with { Name = "dante_brain" }),
                     Revisao(Coordenacao(), Coordenacao() with { Name = "dante_brain" }),
                     Revisao(Coordenacao()) with { Profile = AgentPermissionProfile.Auto },
                     Revisao(Coordenacao()) with { IsGeneral = true }, Revisao(Coordenacao()) with { EscritaConfinada = true },
                     Revisao(Coordenacao()) with { AdditionalDirectories = ["/w/outra"] }
                 })
        {
            await using var driver = new ClaudeSessionDriver(comSandbox, confinamento: new ConfinamentoDeEscrita([AgentKind.Claude], [AgentKind.Claude]));
            await Assert.ThrowsAsync<AgentProtocolException>(() => driver.StartAsync(opcoes));
        }
        Assert.Empty(comSandbox.Pedidos);
        Assert.Empty(semSandbox.Pedidos);
    }

    [Fact]
    public async Task DriverAbreARevisaoEmLeituraSoComODanteCoordenacaoEIgnorandoORepositorio()
    {
        var lancador = new LancadorQueCaptura(suporta: true);
        await using (var driver = new ClaudeSessionDriver(lancador, confinamento: RevisaoAutorizada))
            await Assert.ThrowsAsync<AgentProcessStartException>(() => driver.StartAsync(Revisao(Coordenacao())));
        var pedido = Assert.Single(lancador.Pedidos);
        Assert.Equal((ModoDoSandbox.Leitura, (string?)null), (pedido.Sandbox!.Modo, pedido.Sandbox.Projeto));
        Assert.Equal([PedidoDeSandboxDeSo.FerramentaDaRevisao], pedido.Sandbox.Ferramentas.Select(canal => canal.Nome));
        Assert.Equal(ServidorMcpDeCoordenacao.Nome, PedidoDeSandboxDeSo.FerramentaDaRevisao);

        var argumentos = pedido.Arguments.ToList();
        string Valor(string opcao) => argumentos[argumentos.IndexOf(opcao) + 1];
        Assert.Contains("--restricted", argumentos);
        Assert.Contains("--strict-mcp-config", argumentos);
        Assert.Contains("--disable-slash-commands", argumentos);
        Assert.Equal("Read,Grep,Glob", Valor("--tools"));
        Assert.Equal("manual", Valor("--permission-mode"));
        Assert.Equal("mcp__dante_coordenacao__estado_da_execucao,mcp__dante_coordenacao__entregar_resultado", Valor("--allowedTools"));
        Assert.DoesNotContain("--add-dir", argumentos);
        var servidor = Assert.Single(JsonNode.Parse(Valor("--mcp-config"))!["mcpServers"]!.AsObject());
        Assert.Equal((ServidorMcpDeCoordenacao.Nome, "/usr/bin/bash"), (servidor.Key, (string)servidor.Value!["command"]!));
        Assert.Empty(servidor.Value["env"]!.AsObject());
        Assert.DoesNotContain(argumentos, a => a.Contains("segredo", StringComparison.Ordinal));
    }

    [Fact]
    public async Task SessaoDeRevisaoNaoTrocaDeModo()
    {
        await using var driver = new ClaudeSessionDriver(new SandboxDeSoTests.LancadorSimulandoSandbox(), confinamento: RevisaoAutorizada);
        await driver.StartAsync(Revisao(Coordenacao()));
        await Assert.ThrowsAsync<AgentModeRejectedException>(() => driver.ChangeModeAsync(AgentPermissionProfile.Auto));
    }

    [Fact]
    public async Task SandboxEmLeituraAceitaSoOCanalDaRevisao()
    {
        var raiz = Path.Combine(Path.GetTempPath(), "d518-" + Guid.NewGuid().ToString("N")[..8]);
        var sandbox = new SandboxDeSo(new OpcoesSandboxDeSo
        {
            // Sem Python: passar da regra das ferramentas para aqui, ainda sem estado nem processo.
            RaizDoEstado = Path.Combine(raiz, "e"), Bubblewrap = "/usr/bin/env", Python = "/usr/bin/python-inexistente-518",
            HomeDoHost = Path.Combine(raiz, "home"),
            Provedores = new Dictionary<AgentKind, PerfilDeSandboxDoProvedor> { [AgentKind.Claude] = OpcoesSandboxDeSo.PerfilDoClaude("/home/u") }
        }, new ResolvedorFixo("/usr/bin/true"), null, null, _ => Task.FromResult<IReadOnlyCollection<string>>([]));
        async Task<string> Recusa(ModoDoSandbox modo, params string[] nomes) => (await Assert.ThrowsAsync<AgentProcessStartException>(() =>
            sandbox.IniciarAsync(new AgentProcessRequest(AgentKind.Claude, raiz, [], Sandbox: new PedidoDeSandboxDeSo(modo)
            {
                Ferramentas = nomes.Select(nome => new CanalDeFerramentaDoSandbox(nome, new ServidorDeFerramentaDoSandbox("/usr/bin/cat", []))).ToArray()
            }), new System.Diagnostics.ProcessStartInfo(), CancellationToken.None))).Message;

        Assert.Contains("python-inexistente-518", await Recusa(ModoDoSandbox.Leitura, "dante_coordenacao"));
        foreach (var recusa in new[]
                 {
                     await Recusa(ModoDoSandbox.Escrita, "dante_coordenacao"), await Recusa(ModoDoSandbox.Leitura, "dante_brain"),
                     await Recusa(ModoDoSandbox.Leitura, "dante_coordenacao", "dante_brain")
                 })
            Assert.Contains("sozinho", recusa);
        Assert.False(Directory.Exists(raiz));
    }

    [Fact]
    public async Task RegistroAbreARevisaoDoClaudeSoAutorizadaEComOCanalDoVeredito()
    {
        var contexto = JobExecutionContext.Repository("@dante", AppContext.BaseDirectory);
        async Task<(SessionResult Resultado, FakeSessionDriverFactory Drivers)> Abrir(AgentKind agente, ConfinamentoDeEscrita confinamento,
            params string[] servidores)
        {
            var drivers = new FakeSessionDriverFactory();
            await using var registro = new SessionRegistry(drivers, NullLogger<SessionRegistry>.Instance,
                toolServers: new Servidores(servidores), confinamento: confinamento);
            return (await registro.StartAsync(new SessionStartRequest(1, agente, contexto, Profile: AgentPermissionProfile.Plan,
                RegisteredAgent: Revisor(agente), Observer: new RecordingSessionSink())), drivers);
        }

        foreach (var confinamento in new[] { ConfinamentoDeEscrita.Padrao, SandboxDeSoTests.ClaudeAutorizado })
        {
            var (recusada, semDriver) = await Abrir(AgentKind.Claude, confinamento, ServidorMcpDeCoordenacao.Nome);
            Assert.Equal((false, ConfinamentoDeEscrita.RecusaDaRevisao), (recusada.Accepted, recusada.Error));
            Assert.Empty(semDriver.Created);
        }
        var (semCanal, drivers) = await Abrir(AgentKind.Claude, RevisaoAutorizada, "dante_brain");
        Assert.False(semCanal.Accepted);
        Assert.All(drivers.Created, driver => Assert.Null(driver.StartOptions));

        var (aberta, comCanal) = await Abrir(AgentKind.Claude, RevisaoAutorizada, "dante_brain", ServidorMcpDeCoordenacao.Nome);
        Assert.True(aberta.Accepted, aberta.Error);
        var opcoes = Assert.Single(comCanal.Created).StartOptions!;
        Assert.True(opcoes.LeituraConfinada);
        Assert.Equal([ServidorMcpDeCoordenacao.Nome], opcoes.ToolServers!.Select(servidor => servidor.Name));

        // O caminho do Codex não mudou: abre sem autorização do sandbox de SO e sem a conferência nova.
        Assert.True((await Abrir(AgentKind.Codex, ConfinamentoDeEscrita.Padrao)).Resultado.Accepted);
    }

    [Fact]
    public async Task CanalDaRevisaoDoClaudeExigeOLedgerRespondendoEPreAutorizaSoOVeredito()
    {
        SessionStartRequest Pedido(AgentKind agente) => new(1, agente, JobExecutionContext.Repository("@dante", "/wt/dante/E7"),
            Profile: AgentPermissionProfile.Plan, RegisteredAgent: Revisor(agente), Observer: new RecordingSessionSink());
        FerramentasDeCoordenacao Provedor(Action<ServiceCollection> configurar)
        {
            var servicos = new ServiceCollection();
            configurar(servicos);
            return new FerramentasDeCoordenacao(servicos.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>(),
                NullLogger<FerramentasDeCoordenacao>.Instance);
        }
        // Sem serviços ou com o banco fora do ar, o Claude não recebe o canal, e o registro recusa a sessão antes da CLI.
        var foraDoAr = Falso<IFilaDeExecucoesAppService>.Criar((_, _) => throw new InvalidOperationException("conexão recusada")).Servico;
        using var semBanco = Provedor(s => s.AddSingleton<IRoteirosAppService>(new RoteirosFalso()).AddSingleton(foraDoAr)
            .AddSingleton<IGatewayDeFerramentas, GatewayDeFerramentas>());
        using var ferramentas = Provedor(_ => { });
        Assert.Empty(await semBanco.ForSessionAsync("C0", Pedido(AgentKind.Claude)));
        Assert.Empty(await ferramentas.ForSessionAsync("C1", Pedido(AgentKind.Claude)));
        using var completo = Provedor(s => s.AddSingleton<IRoteirosAppService>(new RoteirosFalso()).AddSingleton(LedgerRespondendo())
            .AddSingleton<IGatewayDeFerramentas, GatewayDeFerramentas>());
        var claude = Assert.Single(await completo.ForSessionAsync("C2", Pedido(AgentKind.Claude)));
        Assert.Equal([ServidorMcpDeCoordenacao.EntregarResultado], claude.PreAuthorizedTools!);
        completo.EndSession("C2");
        // O Codex recebe como antes: sem a conferência e sem pré-autorização.
        var codex = Assert.Single(await ferramentas.ForSessionAsync("X1", Pedido(AgentKind.Codex)));
        Assert.Empty(codex.PreAuthorizedTools!);
        ferramentas.EndSession("X1");
    }

    // ---- apoio

    private static IConfiguration Configuracao(Dictionary<string, string?> valores) =>
        new ConfigurationBuilder().AddInMemoryCollection(valores).Build();

    private static AgentSessionStartOptions Revisao(params AgentToolServer[] servidores) => new(AppContext.BaseDirectory,
        Profile: AgentPermissionProfile.Plan, ToolServers: servidores, LeituraConfinada: true);

    private static AgentToolServer Coordenacao() => new(ServidorMcpDeCoordenacao.Nome, "/usr/bin/dotnet",
        ["Dante.Worker.dll", "--mcp-coordenacao", "--pipe", "pipe-segredo"],
        new Dictionary<string, string> { [ServidorMcpDeCoordenacao.VariavelDoToken] = "token-segredo" },
        [ServidorMcpDeCoordenacao.EstadoDaExecucao], [ServidorMcpDeCoordenacao.EntregarResultado])
    {
        Confinado = new ServidorDeFerramentaDoSandbox("/usr/bin/dotnet", [])
    };

    internal static IFilaDeExecucoesAppService LedgerRespondendo() => Falso<IFilaDeExecucoesAppService>.Criar((metodo, _) =>
        metodo.Name == nameof(IFilaDeExecucoesAppService.CancelamentoSolicitadoAsync)
            ? Task.FromResult(false) : throw new NotSupportedException(metodo.Name)).Servico;

    internal static AgenteDaSessao Revisor(AgentKind driver, EscopoDaRevisaoDto? escopo = null) => new("rev", AgentesDominioTests.Versao(
        new ConfiguracaoDoAgente(driver, AgentPermissionProfile.Plan, AgentPermissionProfile.Plan, false,
            capacidades: [CapacidadeDoAgente.Revisar], repositorios: ["*"])))
    {
        TetoDaExecucao = AgentPermissionProfile.Plan, LeituraConfinada = true,
        EscopoDaRevisao = escopo ?? new EscopoDaRevisaoDto(Guid.NewGuid(), "E7", Guid.NewGuid(), 0, new string('a', 64))
    };

    private sealed class Servidores(string[] nomes) : IAgentToolServers
    {
        public Task<IReadOnlyList<AgentToolServer>> ForAsync(long ownerUserId, AgentKind agent, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<AgentToolServer>>(nomes.Select(nome => Coordenacao() with { Name = nome }).ToArray());
    }
}
