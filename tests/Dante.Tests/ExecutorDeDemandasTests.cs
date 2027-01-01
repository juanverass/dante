using Dante.Application;
using Dante.Application.Agentes;
using Dante.Application.Contextos;
using Dante.Application.Demandas;
using Dante.Application.Execucoes;
using Dante.Domain.Agentes;
using Dante.Domain.Execucoes;
using Dante.Worker.Execucoes;
using Dante.Worker.Jobs;
using Dante.Worker.Sessions;
using Dante.Worker.Telegram;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Dante.Tests;

// #406 (AD-108): o executor de Tarefa com uma demanda, sem banco. Um executor recém-criado (nenhum pedido em memória, como
// depois de um reinício) monta o pedido pelo caso de uso, abre a sessão reservada em plan (de leitura isolada sem
// repositório) e grava a entrega com a etapa; a recusa do pedido falha a etapa sem abrir sessão.
public sealed class ExecutorDeDemandasTests : IAsyncLifetime
{
    private readonly CadastroDeAgentesEmMemoria cadastro = new();
    private readonly FilaQueRegistra fila = new();
    private readonly PedidosFixos pedidos = new();
    private readonly FakeSessionDriverFactory drivers = new();
    private readonly string raiz = Path.Combine(Path.GetTempPath(), "dante-executor-demanda-" + Guid.NewGuid().ToString("N"));
    private ServiceProvider provider = null!;
    private SessionRegistry sessoes = null!;
    private VersaoDoAgenteDto versao = null!;

    public async Task InitializeAsync()
    {
        Directory.CreateDirectory(raiz);
        var services = new ServiceCollection().AddApplication();
        services.AddSingleton<IAgenteRepository>(cadastro);
        services.AddSingleton<IVersaoDoAgenteRepository>(cadastro);
        services.AddSingleton<IUnitOfWorkDaOrquestracao>(cadastro);
        services.AddSingleton<IAgentModelCatalog>(new CatalogoDeModelosFixo());
        services.AddSingleton<IFilaDeExecucoesAppService>(fila);
        services.AddSingleton<IExecucaoDeDemandasAppService>(pedidos);
        provider = services.BuildServiceProvider();
        var agentes = provider.GetRequiredService<ICadastroDeAgentesAppService>();
        await agentes.CriarAsync(new NovoAgenteDto("pesquisador", new ConfiguracaoDoAgenteDto
        {
            Driver = AgentKind.Claude, Modelo = "opus", Capacidades = [CapacidadeDoAgente.Pesquisar], Repositorios = ["@dante"]
        }, 1));
        versao = (await agentes.ResolverAsync("pesquisador")).Versao!;
        sessoes = new SessionRegistry(drivers, NullLogger<SessionRegistry>.Instance);
    }

    public async Task DisposeAsync()
    {
        await sessoes.DisposeAsync();
        await provider.DisposeAsync();
        Directory.Delete(raiz, true);
    }

    private ExecutorDeTarefasDaFila Executor(ITelegramBotApi? telegram = null) => new(
        provider.GetRequiredService<IServiceScopeFactory>(), new JobRegistry(),
        new EspelhoDoLedger(provider.GetRequiredService<IServiceScopeFactory>(), NullLogger<EspelhoDoLedger>.Instance),
        new SinalDaFila(), NullLogger<ExecutorDeTarefasDaFila>.Instance, telegram, registroDeSessoes: () => sessoes);

    private static readonly AlvoDoTrabalhoDto Alvo = new(Guid.NewGuid(), 7, "E7", TipoDeExecucao.Tarefa,
        EstadoDaExecucao.Pendente, "telegram", 42, Guid.NewGuid(), 1, EstadoDaEtapa.Pendente, false,
        PoliticaDeRetomada.Automatica, 2, Guid.NewGuid());

    // O controle grava pela fila do próprio escopo; o teste lê o que ela registrou.
    // A execução fica, com a etapa Concluida, no estado pedido (Concluida por padrão; #426: AguardandoAprovacao ou Pendente).
    private static (ExecucaoSobPosse Controle, List<ResultadoDaEtapaDto> Gravacoes) Controle(
        EstadoDaExecucao execucaoAoConcluir = EstadoDaExecucao.Concluida)
    {
        var trabalho = new TrabalhoReivindicado(Guid.NewGuid(), TipoDeTrabalho.AvancarExecucao, Alvo.IdExecucao, Alvo.IdEtapa,
            null, "demanda:x", 2, 5, 3, DateTimeOffset.UtcNow.AddMinutes(5), "teste", Guid.NewGuid());
        var registro = new FilaQueRegistra { ExecucaoAoConcluir = execucaoAoConcluir };
        return (new ExecucaoSobPosse(new ServiceCollection().AddSingleton<IFilaDeExecucoesAppService>(registro)
                .BuildServiceProvider().GetRequiredService<IServiceScopeFactory>(),
            trabalho, Alvo, CancellationToken.None, () => Task.CompletedTask), registro.Concluidas);
    }

    private PedidoDaDemandaDto Pedido(JobExecutionContext contexto) => new()
    {
        IdDemanda = Alvo.IdDemanda!.Value,
        CodigoDaDemanda = "D3",
        Titulo = "Concorrentes",
        Objetivo = "Liste três concorrentes.",
        CriteriosDeAceite = ["Três nomes.", "Uma fonte por nome."],
        Handle = "pesquisador",
        Versao = versao,
        Contexto = LedgerDeExecucoesAppService.SerializarContexto(contexto),
        IdDoUsuarioNoCanal = 42,
        SemRepositorio = contexto.Mode == JobExecutionMode.General
    };

    private async Task<FakeSessionDriver> DriverComTurnoAsync()
    {
        for (var i = 0; i < 400 && !drivers.Created.Any(d => d.Calls.Any(c => c.StartsWith("turn:", StringComparison.Ordinal))); i++)
            await Task.Delay(25);
        return Assert.Single(drivers.Created);
    }

    [Fact]
    public async Task ExecutorSemPedidoEmMemoriaMontaDoBancoAbreLeituraIsoladaEGravaAEntregaComAEtapa()
    {
        pedidos.Pedido = Pedido(JobExecutionContext.General(raiz));
        var executor = Executor();
        Assert.True(executor.PodeExecutar(Alvo));
        // A /tarefa comum, sem pedido neste processo, continua não executável.
        Assert.False(executor.PodeExecutar(Alvo with { IdDemanda = null }));
        var (controle, gravacoes) = Controle();
        var execucao = executor.ExecutarAsync(Alvo, controle, CancellationToken.None);

        var driver = await DriverComTurnoAsync();
        Assert.Equal((AgentPermissionProfile.Plan, true, "opus"), (driver.StartOptions!.Profile,
            driver.StartOptions.LeituraIsolada, driver.StartOptions.ModelSelection!.Model));
        Assert.Contains(ConclusaoDaDemanda.AvisoDaExecucao, driver.StartOptions.ContextInstructions);
        var turno = Assert.Single(driver.TurnInputs).Text;
        Assert.StartsWith("Demanda D3.", turno);
        Assert.Contains("2. Uma fonte por nome.", turno);
        driver.Emit(new MessageCompletedEvent("m1",
            "A, B e C.\n<<<CONCLUSAO\n1: ATENDIDO | três nomes\n2: NAO_ATENDIDO | sem fonte\nCONCLUSAO>>>"));
        driver.Emit(new TurnCompletedEvent(AgentTurnOutcome.Completed));
        await execucao.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.True(controle.Concluida);
        Assert.True(driver.Disposed);
        Assert.Equal(Alvo.IdExecucao, pedidos.Consultadas.Single());
        var gravado = Assert.Single(gravacoes);
        Assert.Equal(EstadoDaEtapa.Concluida, gravado.EstadoFinal);
        Assert.Equal("A, B e C.", gravado.Demanda!.Resultado);
        Assert.Equal([true, false], gravado.Demanda.Conclusoes!.Select(c => c.Atendido));
    }

    [Fact]
    public async Task ComRepositorioAbreOContextoCongeladoDoAliasSemLeituraIsolada()
    {
        var repositorio = Path.Combine(raiz, "dante");
        Directory.CreateDirectory(repositorio);
        pedidos.Pedido = Pedido(JobExecutionContext.Repository("@dante", repositorio));
        var (controle, gravacoes) = Controle();
        var execucao = Executor().ExecutarAsync(Alvo, controle, CancellationToken.None);

        var driver = await DriverComTurnoAsync();
        Assert.Equal((repositorio, false, AgentPermissionProfile.Plan), (driver.StartOptions!.WorkingDirectory,
            driver.StartOptions.LeituraIsolada, driver.StartOptions.Profile));
        driver.Emit(new TurnCompletedEvent(AgentTurnOutcome.Failed, "limite"));
        await execucao.WaitAsync(TimeSpan.FromSeconds(10));
        var gravado = Assert.Single(gravacoes);
        Assert.Equal((EstadoDaEtapa.Falhou, (EntregaDaDemandaDto?)null), (gravado.EstadoFinal, gravado.Demanda));
        Assert.True(controle.Concluida);
    }

    [Fact]
    public async Task VersaoCodexComRepositorioRodaADemandaNoDriverCodexEGravaAEntrega()
    {
        var agentes = provider.GetRequiredService<ICadastroDeAgentesAppService>();
        await agentes.CriarAsync(new NovoAgenteDto("analista", new ConfiguracaoDoAgenteDto
        {
            Driver = AgentKind.Codex, Modelo = "fake-mini", Capacidades = [CapacidadeDoAgente.Pesquisar],
            Repositorios = ["@dante"]
        }, 1));
        var codex = (await agentes.ResolverAsync("analista")).Versao!;
        var repositorio = Path.Combine(raiz, "dante");
        Directory.CreateDirectory(repositorio);
        pedidos.Pedido = Pedido(JobExecutionContext.Repository("@dante", repositorio)) with
        {
            Handle = "analista", Versao = codex
        };
        var (controle, gravacoes) = Controle();
        var execucao = Executor().ExecutarAsync(Alvo, controle, CancellationToken.None);

        // A versão congelada decide o driver: Codex, em plan, no contexto do alias, sem leitura isolada.
        var driver = await DriverComTurnoAsync();
        Assert.Equal(AgentDriverCapabilities.Codex, driver.Capabilities);
        Assert.Equal((repositorio, false, AgentPermissionProfile.Plan, "fake-mini"), (driver.StartOptions!.WorkingDirectory,
            driver.StartOptions.LeituraIsolada, driver.StartOptions.Profile, driver.StartOptions.ModelSelection!.Model));
        driver.Emit(new MessageCompletedEvent("m1",
            "Feito.\n<<<CONCLUSAO\n1: ATENDIDO | ok\n2: ATENDIDO | ok\nCONCLUSAO>>>"));
        driver.Emit(new TurnCompletedEvent(AgentTurnOutcome.Completed));
        await execucao.WaitAsync(TimeSpan.FromSeconds(10));

        var gravado = Assert.Single(gravacoes);
        Assert.Equal((EstadoDaEtapa.Concluida, "Feito."), (gravado.EstadoFinal, gravado.Demanda!.Resultado));
        Assert.Equal([true, true], gravado.Demanda.Conclusoes!.Select(c => c.Atendido));
        Assert.True(driver.Disposed);
    }

    [Fact]
    public async Task PedidoRecusadoOuVersaoForaDoCatalogoFalhaAEtapaSemAbrirSessao()
    {
        pedidos.Pedido = new PedidoDaDemandaDto { Recusa = "O agente pesquisador está desativado." };
        var (controle, gravacoes) = Controle();
        await Executor().ExecutarAsync(Alvo, controle, CancellationToken.None);
        Assert.Equal((EstadoDaEtapa.Falhou, "O agente pesquisador está desativado."),
            (Assert.Single(gravacoes).EstadoFinal, gravacoes[0].Erro));

        // Contexto congelado que sumiu do disco também recusa.
        pedidos.Pedido = Pedido(JobExecutionContext.General(Path.Combine(raiz, "sumiu")));
        var (semContexto, gravadasSemContexto) = Controle();
        await Executor().ExecutarAsync(Alvo, semContexto, CancellationToken.None);
        Assert.Contains("contexto congelado", Assert.Single(gravadasSemContexto).Erro);
        Assert.Empty(drivers.Created);
    }

    private const string SaidaBruta = "Invalid API key sk-abcdefghijklmnopqrstuvwxyz at /home/dante/.claude/credentials";

    [Theory]
    [InlineData("abertura")]
    [InlineData("envio")]
    [InlineData("turno")]
    public async Task FalhaDaSessaoGravaEAvisaMotivoSeguroSemASaidaDoDriver(string fase)
    {
        pedidos.Pedido = Pedido(JobExecutionContext.General(raiz));
        if (fase == "abertura") drivers.Configure = d => d.StartFailure = new InvalidOperationException(SaidaBruta);
        if (fase == "envio") drivers.Configure = d => d.TurnFailure = new InvalidOperationException(SaidaBruta);
        var avisos = new AvisosDoTelegram();
        var (controle, gravacoes) = Controle();
        var execucao = Executor(avisos).ExecutarAsync(Alvo, controle, CancellationToken.None);
        if (fase == "turno")
        {
            var driver = await DriverComTurnoAsync();
            driver.Emit(new TurnCompletedEvent(AgentTurnOutcome.Failed, SaidaBruta));
        }
        await execucao.WaitAsync(TimeSpan.FromSeconds(10));

        var gravado = Assert.Single(gravacoes);
        Assert.Equal(EstadoDaEtapa.Falhou, gravado.EstadoFinal);
        Assert.Contains("o detalhe do driver não é gravado", gravado.Erro);
        foreach (var texto in avisos.Mensagens.Append(gravado.Erro!))
        {
            Assert.DoesNotContain("sk-", texto);
            Assert.DoesNotContain("credentials", texto);
            Assert.DoesNotContain("Invalid API key", texto);
        }
        Assert.Contains(avisos.Mensagens, m => m.Contains("D3", StringComparison.Ordinal));
    }

    // #426 (AD-125): a etapa que pediu ação em conector termina Concluida, mas a demanda só foi entregue quando a execução terminou.
    // Esperando o pedido ou de volta à fila para a etapa nova, o aviso não diz que a demanda foi executada nem que o resultado foi
    // gravado; na entrega final, diz.
    [Theory]
    [InlineData(EstadoDaExecucao.AguardandoAprovacao, "aguarda o desfecho de pedido de ação em conector externo")]
    [InlineData(EstadoDaExecucao.Pendente, "continua numa etapa nova com o desfecho dos pedidos")]
    [InlineData(EstadoDaExecucao.Concluida, "o resultado foi gravado com a conclusão por critério de aceite")]
    public async Task AvisoSoDizQueADemandaFoiExecutadaQuandoAExecucaoTerminou(EstadoDaExecucao execucaoAoConcluir, string esperado)
    {
        pedidos.Pedido = Pedido(JobExecutionContext.General(raiz));
        var avisos = new AvisosDoTelegram();
        var (controle, gravacoes) = Controle(execucaoAoConcluir);
        var execucao = Executor(avisos).ExecutarAsync(Alvo, controle, CancellationToken.None);
        var driver = await DriverComTurnoAsync();
        driver.Emit(new MessageCompletedEvent("m1",
            "Pedi a reunião.\n<<<CONCLUSAO\n1: ATENDIDO | ok\n2: ATENDIDO | ok\nCONCLUSAO>>>"));
        driver.Emit(new TurnCompletedEvent(AgentTurnOutcome.Completed));
        await execucao.WaitAsync(TimeSpan.FromSeconds(10));
        for (var i = 0; i < 400 && avisos.Mensagens.Count == 0; i++) await Task.Delay(25);

        Assert.Equal(EstadoDaEtapa.Concluida, Assert.Single(gravacoes).EstadoFinal);
        Assert.Equal(execucaoAoConcluir, controle.EstadoDaExecucao);
        var aviso = Assert.Single(avisos.Mensagens);
        Assert.Contains("D3", aviso);
        Assert.Contains(esperado, aviso);
        var entregue = execucaoAoConcluir == EstadoDaExecucao.Concluida;
        Assert.Equal(entregue, aviso.Contains("executada em", StringComparison.Ordinal));
        Assert.Equal(entregue, aviso.Contains("resultado foi gravado", StringComparison.Ordinal));
        if (!entregue) Assert.Contains("o resultado ainda não foi gravado", aviso);
    }

    [Fact]
    public void LimiteDoProviderEReconhecidoSemCopiarASaida()
    {
        var motivo = ExecutorDeTarefasDaFila.MotivoDaFalhaDaDemanda(ExecutorDeTarefasDaFila.FaseDaDemanda.Turno,
            "429 Too Many Requests for key sk-abcdefghijklmnopqrstuvwxyz", AgentKind.Claude);
        Assert.Contains("atingiu o limite de uso do provider", motivo);
        Assert.True(ErroDeLimiteDoProvedor.Parece(motivo));
        Assert.DoesNotContain("sk-", motivo);
    }

    private sealed class AvisosDoTelegram : ITelegramBotApi
    {
        private readonly System.Collections.Concurrent.ConcurrentQueue<string> mensagens = new();
        public IReadOnlyList<string> Mensagens => mensagens.ToArray();

        public Task<IReadOnlyList<TelegramUpdate>> GetUpdatesAsync(long offset, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task SendMessageAsync(long chatId, string text, CancellationToken cancellationToken)
        {
            mensagens.Enqueue(text);
            return Task.CompletedTask;
        }
    }

    // O caso de uso devolve o pedido fixado pelo teste e registra cada consulta.
    private sealed class PedidosFixos : IExecucaoDeDemandasAppService
    {
        public PedidoDaDemandaDto Pedido { get; set; } = new();
        public List<Guid> Consultadas { get; } = [];

        public Task<PedidoDaDemandaDto> ObterPedidoAsync(Guid idExecucao, CancellationToken cancellationToken = default)
        {
            Consultadas.Add(idExecucao);
            return Task.FromResult(Pedido);
        }

        public Task<PreparoDaDemandaDto> PrepararAsync(ProprietarioDaExecucao dono, string codigo,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<DemandaIniciadaDto> IniciarAsync(ProprietarioDaExecucao dono, string codigo, Guid idVersaoDoPreparo,
            long numero, JobExecutionContext contexto, IdentidadeDoProcessador? origem = null,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<ResultadoDaDemandaDto?> ObterResultadoAsync(ProprietarioDaExecucao dono, string codigo,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    // Fila que só registra as gravações sob posse do controle.
    private sealed class FilaQueRegistra : IFilaDeExecucoesAppService
    {
        public List<ResultadoDaEtapaDto> Concluidas { get; } = [];
        public EstadoDaExecucao ExecucaoAoConcluir { get; init; } = EstadoDaExecucao.Concluida;

        public Task<ConclusaoDaEtapaDto> ConcluirEtapaComExecucaoAsync(PosseDoTrabalho posse, Guid idEtapa,
            ResultadoDaEtapaDto resultado, CancellationToken cancellationToken = default)
        {
            Concluidas.Add(resultado);
            return Task.FromResult(new ConclusaoDaEtapaDto(resultado.EstadoFinal, resultado.EstadoFinal switch
            {
                EstadoDaEtapa.Concluida => ExecucaoAoConcluir,
                EstadoDaEtapa.Falhou => EstadoDaExecucao.Falhou,
                _ => EstadoDaExecucao.Cancelada
            }));
        }

        public Task IniciarEtapaAsync(PosseDoTrabalho posse, Guid idEtapa, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;

        public Task VincularSessaoAsync(PosseDoTrabalho posse, Guid idEtapa, long numeroDaSessao,
            CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task<EstadoDaEtapa> ConcluirEtapaAsync(PosseDoTrabalho posse, Guid idEtapa, ResultadoDaEtapaDto resultado,
            CancellationToken cancellationToken = default)
        {
            Concluidas.Add(resultado);
            return Task.FromResult(resultado.EstadoFinal);
        }

        public Task<JobNaFilaDto> EnfileirarJobAsync(JobRegistradoDto job, string chaveDeDeduplicacao,
            CancellationToken cancellationToken = default, IdentidadeDoProcessador? origem = null) => throw new NotSupportedException();
        public Task<JobNaFilaDto?> ObterJobPorChaveAsync(string chaveDeDeduplicacao, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public Task<ExecucaoNaFilaDto> EnfileirarTarefaAsync(PlanoDaTarefa plano, long numero, string canal,
            long idDoUsuarioNoCanal, string chaveDeDeduplicacao, CancellationToken cancellationToken = default,
            IdentidadeDoProcessador? origem = null) => throw new NotSupportedException();
        public Task<AvaliacaoDoTrabalhoDto> AvaliarAsync(TrabalhoReivindicado trabalho, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public Task<ExecucaoInterrompidaDto> CancelarSolicitadaAsync(PosseDoTrabalho posse, AlvoDoTrabalhoDto alvo,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<bool> CancelamentoSolicitadoAsync(Guid idExecucao, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public Task<ExecucaoInterrompidaDto> InterromperAsync(PosseDoTrabalho posse, AlvoDoTrabalhoDto alvo, string motivo,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<ExecucaoInterrompidaDto> CancelarNaoIniciadaAsync(PosseDoTrabalho posse, AlvoDoTrabalhoDto alvo,
            string motivo, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task DescartarAsync(PosseDoTrabalho posse, string motivo, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public Task<ExecucaoInterrompidaDto> EncerrarPorTentativasEsgotadasAsync(PosseDoTrabalho posse, AlvoDoTrabalhoDto alvo,
            string motivo, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<bool> ConfirmarRetomadaAsync(long numero, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }
}
