using Dante.Application;
using Dante.Application.Execucoes;
using Dante.Infrastructure;
using Dante.Infrastructure.Data;
using Dante.Infrastructure.Data.Orquestracao;
using Dante.Worker;
using Dante.Worker.Execucoes;
using Dante.Worker.Jobs;
using Dante.Worker.Sessions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Dante.Tests;

// #299: o ledger (AD-66) só liga com banco e a chave própria; nos demais casos o Worker compõe exatamente o legado.
public sealed class ComposicaoDaOrquestracaoTests
{
    private const string BancoFicticio = "Host=localhost;Database=nao_conectar";

    [Theory]
    [InlineData(null, null)]
    [InlineData(null, "true")]
    [InlineData(BancoFicticio, null)]
    [InlineData(BancoFicticio, "false")]
    [InlineData(BancoFicticio, "sim")]
    public void SemBancoOuSemAChaveOWorkerNaoRegistraOEspelho(string? banco, string? habilitada)
    {
        var configuracao = Configuracao(banco, habilitada);
        var services = new ServiceCollection().AddLogging().AddApplication().AddInfrastructure(configuracao)
            .AddWorker(configuracao);
        Assert.DoesNotContain(services, s => s.ServiceType == typeof(EspelhoDoLedger));
        Assert.DoesNotContain(services, s => s.ImplementationType == typeof(EncerramentoDoLedger));
        // Cadastro de agentes (AD-68): mesma condição; sem ele, /agentes, /agente e /tarefa respondem indisponível.
        Assert.DoesNotContain(services, s => s.ServiceType == typeof(Dante.Worker.Telegram.TelegramAgentes));
        // Sem a fila, /tarefa não tem executor: nada é criado nem executado.
        Assert.DoesNotContain(services, s => s.ServiceType == typeof(ExecutorDeTarefasDaFila));
        // Aprovações de ação (AD-72, #311): sem a chave, nem o adaptador nem a manutenção; /acoes responde desabilitado.
        Assert.DoesNotContain(services, s => s.ServiceType == typeof(Dante.Worker.Telegram.TelegramAprovacoesDeAcao));
        Assert.DoesNotContain(services, s => s.ImplementationType == typeof(ManutencaoDasAprovacoesDeAcao));
        Assert.Equal(banco is not null, services.Any(s => s.ServiceType == typeof(OrquestracaoDbContext)));
        Assert.False(WorkerComposition.OrquestracaoHabilitada(configuracao));
    }

    // Execução contínua (#369, AD-99): composta para consulta, hospedada só com a chave, e nunca sem orquestração.
    [Fact]
    public void EsteiraSoEhHospedadaComAChave()
    {
        IServiceCollection Compor(params (string, string)[] extras)
        {
            var configuracao = new ConfigurationBuilder().AddConfiguration(Configuracao(BancoFicticio, "true"))
                .AddInMemoryCollection(extras.Select(e => KeyValuePair.Create<string, string?>(e.Item1, e.Item2))).Build();
            return new ServiceCollection().AddLogging().AddApplication().AddInfrastructure(configuracao).AddWorker(configuracao);
        }
        int Hospedados(IServiceCollection s) => s.Count(d => d.ServiceType == typeof(Microsoft.Extensions.Hosting.IHostedService));
        var desligada = Compor();
        Assert.False(desligada.BuildServiceProvider().GetRequiredService<OpcoesDaEsteira>().Habilitada);
        var ligada = Compor(("Orquestracao:Esteira:Habilitada", "true"), ("Orquestracao:Esteira:SelecaoSegundos", "60"));
        Assert.Equal(Hospedados(desligada) + 1, Hospedados(ligada));
        Assert.Equal(60, ligada.BuildServiceProvider().GetRequiredService<EsteiraContinua>() is null ? 0
            : ligada.BuildServiceProvider().GetRequiredService<OpcoesDaEsteira>().SelecaoSegundos);
        Assert.Throws<ArgumentException>(() => Compor(("Orquestracao:Esteira:RitmoSegundos", "0")));
        // Recuperação (#450): nenhuma sem escolha do host.
        Assert.Equal(new LimitesDeRecuperacao(0, 0), ligada.BuildServiceProvider().GetRequiredService<LimitesDeRecuperacao>());
        Assert.Equal(new LimitesDeRecuperacao(3, 2), Compor(("Orquestracao:Esteira:RodadasAdicionais", "3"),
            ("Orquestracao:Esteira:RetomadasDeEscrita", "2")).BuildServiceProvider().GetRequiredService<LimitesDeRecuperacao>());
        Assert.Equal(10, Compor(("Orquestracao:Esteira:RodadasAdicionais", "10")).BuildServiceProvider()
            .GetRequiredService<LimitesDeRecuperacao>().RodadasAdicionais);
        Assert.Throws<ArgumentException>(() => Compor(("Orquestracao:Esteira:RodadasAdicionais", "11")));
        Assert.Throws<ArgumentException>(() => Compor(("Orquestracao:Esteira:RetomadasDeEscrita", "6")));
        Assert.Throws<ArgumentException>(() => Compor(("Orquestracao:Esteira:RetomadasDeEscrita", "-1")));
        // Espera máxima da retomada (#464): 6 horas sem escolha do host.
        Assert.Equal(TimeSpan.FromHours(6),
            ligada.BuildServiceProvider().GetRequiredService<Dante.Application.Esteira.OpcoesDaOrdemDaEsteira>().EsperaMaxima);
        Assert.Equal(TimeSpan.FromMinutes(90), Compor(("Orquestracao:Esteira:EsperaMaximaDaRetomadaMinutos", "90")).BuildServiceProvider()
            .GetRequiredService<Dante.Application.Esteira.OpcoesDaOrdemDaEsteira>().EsperaMaxima);
        Assert.Throws<ArgumentException>(() => Compor(("Orquestracao:Esteira:EsperaMaximaDaRetomadaMinutos", "0")));
        Assert.Throws<InvalidOperationException>(() => new ServiceCollection().AddWorker(new ConfigurationBuilder()
            .AddInMemoryCollection([KeyValuePair.Create<string, string?>("Orquestracao:Esteira:Habilitada", "true")]).Build()));
    }

    // Supervisão local (#369): desligada por padrão; a recuperação que ela consulta é a do próprio serviço hospedado.
    [Fact]
    public void SupervisaoLocalDesligadaPorPadraoEARecuperacaoEUnica()
    {
        var configuracao = Configuracao(BancoFicticio, "true");
        var services = new ServiceCollection().AddLogging().AddApplication().AddInfrastructure(configuracao)
            .AddWorker(configuracao);
        Assert.DoesNotContain(services, s => s.ServiceType == typeof(Dante.Worker.Supervisao.ComandosDaSupervisao));
        Assert.Single(services, s => s.ImplementationType == typeof(ManutencaoDasAprovacoesDeAcao));
    }

    // Habilitada, sem token do Telegram: o Worker real resolve o serviço e tudo o que os comandos pedem ao escopo.
    [Fact]
    public void SupervisaoLocalHabilitadaResolveNaComposicaoDoWorkerSemTelegram()
    {
        if (!OperatingSystem.IsLinux()) return;
        var uid = Dante.Infrastructure.Supervisao.IdentidadeDoSocketLocal.UidAtual;
        if (uid == 0) return;
        var configuracao = new ConfigurationBuilder().AddConfiguration(Configuracao(BancoFicticio, "true"))
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["CliSupervisionada:Habilitada"] = "true", ["CliSupervisionada:UidDoOperador"] = uid.ToString()
            }).Build();
        Assert.Null(configuracao["Telegram:BotToken"]);
        // O mesmo builder do Program: o host fornece IHostApplicationLifetime e IConfiguration.
        var services = Microsoft.Extensions.Hosting.Host.CreateEmptyApplicationBuilder(null).Services;
        services.AddSingleton<IConfiguration>(configuracao).AddApplication().AddInfrastructure(configuracao);
        // A configuração de supervisão entra à parte: a contenção estrita vem do ambiente do processo, não do teste.
        services.AddWorker(Configuracao(BancoFicticio, "true"));
        Dante.Worker.Supervisao.SocketDaSupervisao.Registrar(services, configuracao, orquestracao: true, contencaoEstrita: true);
        using var provider = services.BuildServiceProvider(validateScopes: true);

        Assert.Single(provider.GetServices<Microsoft.Extensions.Hosting.IHostedService>()
            .OfType<Dante.Worker.Supervisao.SocketDaSupervisao>());
        using var escopo = provider.CreateScope();
        foreach (var servico in new[]
                 {
                     typeof(Dante.Application.IntegracaoDeCodigo.IPlanoDaEsteiraAppService),
                     typeof(Dante.Application.IntegracaoDeCodigo.IMutacoesDeCodigoAppService),
                     typeof(Dante.Application.IntegracaoDeCi.IAcompanhamentoDeCiAppService),
                     typeof(Dante.Application.Grupos.ICadastroDeGruposAppService),
                     typeof(Dante.Application.Execucoes.IRoteirosAppService),
                     typeof(Dante.Application.Execucoes.IEntregaDoArtefatoAppService),
                     typeof(Dante.Application.Execucoes.IAprovacoesDeAcaoAppService),
                     typeof(Dante.Application.Execucoes.IConsumidorDeAcoesAprovadas),
                     typeof(Dante.Application.Execucoes.IControleDeExecucoesAppService),
                     typeof(Dante.Application.Execucoes.IAcompanhamentoDeExecucoesAppService),
                     typeof(Dante.Application.Execucoes.IEventosAoVivoAppService)
                 })
            Assert.NotNull(escopo.ServiceProvider.GetRequiredService(servico));
        // Eventos ao vivo (#410): a transmissão do socket é composta com a supervisão.
        Assert.NotNull(provider.GetRequiredService<Dante.Worker.Supervisao.TransmissaoDeEventos>());
    }

    [Fact]
    public void ComBancoEAChaveOEspelhoChegaAosRegistriesSemConectarNemMigrar()
    {
        var configuracao = Configuracao(BancoFicticio, "true");
        var services = new ServiceCollection().AddLogging().AddApplication().AddInfrastructure(configuracao)
            .AddWorker(configuracao);
        Assert.Single(services, s => s.ServiceType == typeof(EspelhoDoLedger) && s.Lifetime == ServiceLifetime.Singleton);
        Assert.Single(services, s => s.ServiceType == typeof(Dante.Worker.Telegram.TelegramAgentes));
        // /tarefa (AD-68): o executor de Tarefa entra na fila ao lado do de jobs; é o único caminho que a executa.
        Assert.Single(services, s => s.ServiceType == typeof(ExecutorDeTarefasDaFila) && s.Lifetime == ServiceLifetime.Singleton);
        // Roteiro de grupo (#308): o terceiro executor, também só pela fila.
        Assert.Single(services, s => s.ServiceType == typeof(ExecutorDeRoteirosDaFila) && s.Lifetime == ServiceLifetime.Singleton);
        // Delegação rastreada (#309): o quarto, também só pela fila.
        Assert.Single(services, s => s.ServiceType == typeof(ExecutorDeDelegacoesDaFila) && s.Lifetime == ServiceLifetime.Singleton);
        // Coordenação por papel (#310): o quinto, também só pela fila.
        Assert.Single(services, s => s.ServiceType == typeof(ExecutorDeCoordenacoesDaFila) && s.Lifetime == ServiceLifetime.Singleton);
        Assert.Equal(5, services.Count(s => s.ServiceType == typeof(IExecutorDeEtapa)));
        // O encerramento do ledger para por último: registrado antes dos demais hosted services.
        var hospedados = services.Where(s => s.ServiceType == typeof(Microsoft.Extensions.Hosting.IHostedService))
            .Select(s => s.ImplementationType).ToArray();
        Assert.Equal(typeof(EncerramentoDoLedger), hospedados[0]);
        Assert.Contains(typeof(Dante.Worker.Telegram.TelegramPollingService), hospedados);
        // Aprovações de ação (AD-72, #311): a recuperação depois de reinício começa antes do polling aceitar decisões.
        Assert.Single(services, s => s.ServiceType == typeof(Dante.Worker.Telegram.TelegramAprovacoesDeAcao));
        Assert.True(Array.IndexOf(hospedados, typeof(ManutencaoDasAprovacoesDeAcao)) is var manutencao and > 0 &&
            manutencao < Array.IndexOf(hospedados, typeof(Dante.Worker.Telegram.TelegramPollingService)));
        // Mesmo registro do Worker para SessionRegistry, com driver falso: o grafo real tocaria ~/.dante.
        services.AddSingleton<IAgentSessionDriverFactory, FakeSessionDriverFactory>();
        services.AddSingleton<IAgentSessionEventSink, RecordingSessionSink>();
        services.AddSingleton<IAgentToolServers>(new CompositorDeFerramentas([]));
        services.AddSingleton(new Dante.Worker.Attachments.AttachmentStore(Path.Combine(Path.GetTempPath(), "dante-299-" + Guid.NewGuid().ToString("N"))));
        using var provider = services.BuildServiceProvider();
        var espelho = provider.GetRequiredService<EspelhoDoLedger>();
        // O banco fictício não existe: resolver e compor não abre conexão nem aplica migration.
        Assert.Same(espelho, Campo(provider.GetRequiredService<JobRegistry>(), "ledger"));
        Assert.Same(espelho, Campo(provider.GetRequiredService<SessionRegistry>(), "ledger"));
        // Entrega do artefato (#311, PR 3): o caso de uso e o gateway com o observador resolvem sem conectar; sem a
        // identidade configurada, a entrega fica bloqueada (sem autor), e o Worker sobe mesmo assim.
        using var escopo = provider.CreateScope();
        Assert.IsType<Dante.Application.Execucoes.EntregaDoArtefatoAppService>(
            escopo.ServiceProvider.GetRequiredService<Dante.Application.Execucoes.IEntregaDoArtefatoAppService>());
        // Um observador composto cobre toda ação protegida que alguém executa: a entrega e as mutações do provedor de código (#350). As que
        // só têm contrato (#473) ficam sem observador, e o gateway não as executa.
        var composto = Assert.IsType<Dante.Application.Execucoes.ObservadoresDasAcoesProtegidas>(Assert.Single(
            escopo.ServiceProvider.GetServices<Dante.Application.Execucoes.IObservadorDeAcaoProtegida>()));
        Assert.IsType<Dante.Application.Execucoes.ObservadorDaEntregaDoArtefato>(composto.Observadores[0]);
        Assert.Equal(Dante.Domain.Execucoes.CatalogoDeAcoes.Protegidas.Except(Dante.Domain.Execucoes.CatalogoDeAcoes.SemConsumidor), composto.Acoes);
        Assert.Empty(composto.Acoes.Intersect(Dante.Domain.Execucoes.CatalogoDeAcoes.SemConsumidor));
        // A escrita no provedor de código resolve sem conectar e fica sem chamador (#350).
        Assert.NotNull(escopo.ServiceProvider.GetRequiredService<Dante.Application.IntegracaoDeCodigo.IMutacoesDeCodigoAppService>());
        Assert.NotNull(escopo.ServiceProvider.GetRequiredService<Dante.Application.Execucoes.IAprovacoesDeAcaoAppService>());
        Assert.Same(provider.GetRequiredService<Dante.Application.Execucoes.IGerenciadorDeWorktrees>(),
            provider.GetRequiredService<Dante.Application.Execucoes.ICommitDeWorktree>());
        Assert.Null(provider.GetRequiredService<Dante.Application.Execucoes.OpcoesDaEntrega>().Autor);
    }

    // Orquestracao:Entrega (#311, PR 3): a identidade vem só da configuração; inválida bloqueia só a entrega, com o motivo.
    [Theory]
    [InlineData("Dante Bot", "dante@example.com", true, null)]
    [InlineData(null, null, false, null)]
    [InlineData("Dante Bot", "sem-arroba", false, "e-mail do autor inválido")]
    public void IdentidadeDaEntregaVemDaConfiguracao(string? nome, string? email, bool configurada, string? problema)
    {
        var configuracao = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Orquestracao:Entrega:AutorNome"] = nome,
            ["Orquestracao:Entrega:AutorEmail"] = email
        }).Build();
        var opcoes = WorkerComposition.OpcoesDaEntrega(configuracao);
        Assert.Equal((configurada, problema), (opcoes.Autor is not null, opcoes.ProblemaDaConfiguracao));
        if (configurada) Assert.Equal(new Dante.Application.Execucoes.AutorDoCommit(nome!, email!), opcoes.Autor);
    }

    [Fact]
    public void SemOEspelhoOsRegistriesFicamSemLedger()
    {
        var configuracao = Configuracao(BancoFicticio, null);
        var services = new ServiceCollection().AddLogging().AddApplication().AddInfrastructure(configuracao)
            .AddWorker(configuracao);
        services.AddSingleton<IAgentSessionDriverFactory, FakeSessionDriverFactory>();
        services.AddSingleton<IAgentSessionEventSink, RecordingSessionSink>();
        services.AddSingleton<IAgentToolServers>(new CompositorDeFerramentas([]));
        services.AddSingleton(new Dante.Worker.Attachments.AttachmentStore(Path.Combine(Path.GetTempPath(), "dante-299-" + Guid.NewGuid().ToString("N"))));
        using var provider = services.BuildServiceProvider();
        Assert.Null(Campo(provider.GetRequiredService<JobRegistry>(), "ledger"));
        Assert.Null(Campo(provider.GetRequiredService<SessionRegistry>(), "ledger"));
    }

    [Fact]
    public void ModeloDoLedgerTemSchemaEHistoricoPropriosSemTocarOBrain()
    {
        using var ledger = new OrquestracaoDbContext(OrquestracaoDbContextFactory.Opcoes(BancoFicticio));
        // Ledger (AD-66), fila (AD-67), cadastro de agentes (AD-68), grupos (AD-69) e reservas de worktree (AD-71) no
        // mesmo schema e histórico; projetos operacionais e demandas (AD-103) também.
        Assert.Equal(["Agente", "AprovacaoDeAcao", "Artefato", "AtivacaoDeVersaoDoGrupo", "AutorizacaoPrevia", "CheckpointDeContinuidade", "ContinuidadeDaExecucao", "CoordenacaoDaExecucao", "Delegacao", "Demanda", "DependenciaDeDemanda", "DependenciaDeEtapa", "EtapaDaExecucao", "EventoDaAutorizacao", "EventoDeOrquestracao",
            "Execucao", "GrupoDeAgentes", "IssueDaEsteira", "MarcoDaEsteira", "ParticipanteDaExecucao", "ParticipanteDaVersaoDoGrupo", "PedidoDeAprovacao",
            "PlanoDaCoordenacao", "ProjetoOperacional", "ReservaDeWorktree", "RoteiroDaExecucao", "SessaoDeAgente", "SinteseDaCoordenacao", "TrabalhoDaFila", "VereditoRegistrado", "VersaoDoAgente", "VersaoDoGrupo"], ledger.Model.GetEntityTypes().Select(e => e.ClrType.Name).Order());
        Assert.All(ledger.Model.GetEntityTypes(), e =>
        {
            Assert.Equal("orquestracao", e.GetSchema());
            Assert.Equal(e.ClrType.Namespace switch
            {
                "Dante.Domain.Agentes" => "Dante.Infrastructure.Modulos.Agentes",
                "Dante.Domain.Grupos" => "Dante.Infrastructure.Modulos.Grupos",
                "Dante.Domain.Demandas" => "Dante.Infrastructure.Modulos.Demandas",
                "Dante.Domain.Artefatos" => "Dante.Infrastructure.Modulos.Artefatos",
                _ => "Dante.Infrastructure.Modulos.Execucoes"
            }, typeof(OrquestracaoDbContext).Assembly.GetTypes()
                .Single(t => t.Name == e.ClrType.Name + "DbMapping").Namespace);
            Assert.Equal("xmin", e.FindProperty("Versao")!.GetColumnName());
            Assert.True(e.FindProperty("Versao")!.IsConcurrencyToken);
        });
        Assert.False(ledger.Database.HasPendingModelChanges());
        var script = ledger.GetService<IMigrator>().GenerateScript();
        Assert.Contains("orquestracao.__historico_de_migrations", script.Replace("\"", ""));
        Assert.DoesNotContain("brain_", script);
        Assert.DoesNotContain("CREATE EXTENSION", script);

        using var brain = new DanteDbContext(new DbContextOptionsBuilder<DanteDbContext>().UseNpgsql(BancoFicticio).Options);
        Assert.DoesNotContain(brain.Model.GetEntityTypes(), e => e.ClrType.Namespace is "Dante.Domain.Execucoes" or "Dante.Domain.Agentes" or "Dante.Domain.Grupos"
            or "Dante.Domain.Demandas");
        Assert.DoesNotContain("orquestracao", brain.GetService<IMigrator>().GenerateScript());
    }

    [Fact]
    public void JobsSemLedgerMantemContadorLocalEReservaNuncaRepeteId()
    {
        var jobs = new JobRegistry();
        Assert.Equal("J000001", jobs.Create("Codex", JobExecutionContext.General("/g"), CancellationToken.None).Snapshot.Id);
        Assert.Equal("J000002", jobs.CreateAsync("Claude", JobExecutionContext.General("/g"), 1, CancellationToken.None)
            .GetAwaiter().GetResult().Snapshot.Id);

        var ids = new SessionIdGenerator();
        Assert.Equal(("S000001", false), ids.NextSessionId(null));
        Assert.Equal(("S000500", true), ids.NextSessionId(500));
        Assert.Equal("S000501", ids.NextSessionId());
        // Reserva atrasada (contador local passou à frente): cai no contador, sem repetir.
        Assert.Equal(("S000502", false), ids.NextSessionId(501));
        Assert.Equal(("S000503", false), ids.NextSessionId(3));
    }

    // Segunda rodada do Codex: com a fila cheia, a descarga do encerramento espera espaço e o consumidor, em vez de
    // retornar com registros aceitos ainda pendentes.
    [Fact]
    public async Task DescargaComFilaCheiaEsperaOsRegistrosAceitos()
    {
        using var provider = new ServiceCollection().AddScoped(typeof(Dante.Application.Execucoes.ILedgerDeExecucoesAppService),
            _ => ApplicationCompositionTests.PortaFalsa.Criar(typeof(Dante.Application.Execucoes.ILedgerDeExecucoesAppService)))
            .BuildServiceProvider();
        await using var espelho = new EspelhoDoLedger(provider.GetRequiredService<IServiceScopeFactory>(),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<EspelhoDoLedger>.Instance);
        var liberar = new TaskCompletionSource();
        var bloqueado = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var gravados = 0;
        espelho.Registrar("bloqueio", async (_, _) => { bloqueado.SetResult(); await liberar.Task; });
        // O consumidor já tirou o bloqueio da fila: a capacidade inteira fica livre para os registros.
        await bloqueado.Task.WaitAsync(TimeSpan.FromSeconds(10));
        for (var i = 0; i < EspelhoDoLedger.Capacidade; i++)
            espelho.Registrar("registro", (_, _) => { Interlocked.Increment(ref gravados); return Task.CompletedTask; });

        var descarga = espelho.DescarregarAsync();
        await Task.Delay(300);
        Assert.False(descarga.IsCompleted);
        liberar.SetResult();
        await descarga.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(EspelhoDoLedger.Capacidade, gravados);
    }

    private static IConfiguration Configuracao(string? banco, string? habilitada) => new ConfigurationBuilder()
        .AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:Dante"] = banco,
            ["Orquestracao:Habilitada"] = habilitada
        }).Build();

    private static object? Campo(object alvo, string nome) => alvo.GetType()
        .GetFields(System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)
        .Single(f => f.Name == nome || f.Name == $"<{nome}>P").GetValue(alvo);
}
