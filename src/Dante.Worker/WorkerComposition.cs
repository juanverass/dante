using Dante.Application.Execucoes;
using Dante.Application.Uso;
using Dante.Worker.Artifacts;
using Dante.Worker.Brain;
using Dante.Worker.Execucoes;
using Dante.Worker.Attachments;
using Dante.Worker.Jobs;
using Dante.Worker.Planilhas;
using Dante.Worker.Sessions;
using Dante.Worker.Telegram;
using Dante.Worker.Supervisao;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Dante.Worker;

// Composição do legado que ainda vive no Worker; adapters já migrados são compostos por AddInfrastructure (#167).
internal static class WorkerComposition
{
    public static IServiceCollection AddWorker(this IServiceCollection services, IConfiguration configuration)
    {
        // Um dono, várias interfaces (#402, AD-106): só da configuração do host, lida aqui; inválida ou com a mesma identidade
        // de canal em dois donos, impede a partida. Os adaptadores (Telegram, supervisão) resolvem o dono canônico por ela.
        services.AddSingleton(ConfiguracaoDeIdentidades.Ler(configuration));
        // Sandbox de SO (AD-78/AD-79): só com SandboxDeSo:Habilitado=true explícito. Sem ele, nada muda: o lançador não
        // atende sandbox e a escrita é só a do sandbox da própria CLI (Codex). Antes da fila: a reconciliação dos scopes
        // órfãos do sandbox roda antes de qualquer trabalho ser reivindicado.
        services.AddSandboxDeSo(configuration);
        // Ledger de execuções (AD-66): exige banco e a chave própria; a connection string sozinha não o liga. Sem o
        // espelho, JobRegistry e SessionRegistry seguem só em memória, como antes.
        if (OrquestracaoHabilitada(configuration)) services.AddLedgerDeExecucoes().AddFilaDuravel(configuration);
        // Cadastro de agentes (AD-68): mesma condição do ledger; sem ele, /agentes, /agente e /tarefa respondem
        // indisponível e /session start segue só com claude|codex.
        if (OrquestracaoHabilitada(configuration)) services.AddSingleton<TelegramAgentes>();
        // Grupos de agentes (AD-69, #308): mesma condição; sem ela, /grupos e /grupo respondem indisponível.
        if (OrquestracaoHabilitada(configuration)) services.AddSingleton<TelegramGrupos>();
        // Módulos de persistência independentes (AD-102): mesma condição; cada um tem o próprio ponto de registro.
        if (OrquestracaoHabilitada(configuration))
        {
            Automacao.ComposicaoDeAutomacao.AddModuloDeAutomacao(services, configuration);
            Conversas.ComposicaoDeConversas.AddModuloDeConversas(services, configuration);
            Catalogo.ComposicaoDeCatalogo.AddModuloDeCatalogo(services, configuration);
            Comunicacao.ComposicaoDeComunicacao.AddModuloDeComunicacao(services, configuration);
        }
        // Acompanhamento e controle de execuções (#305): mesma condição; sem ele, /execucoes, /execucao e /aguardando
        // respondem que não está habilitado, e /cancel segue só com os jobs em memória.
        if (OrquestracaoHabilitada(configuration)) services.AddSingleton<TelegramExecucoes>();
        // Artefatos versionados (#425, AD-109): mesma condição; sem ela, /artefatos responde que não está habilitado.
        if (OrquestracaoHabilitada(configuration)) services.AddSingleton<TelegramArtefatos>();
        // Aprovações de ação protegida (AD-72, #311): mesma condição; sem ela, /acoes responde que não está habilitado.
        // A manutenção (Incerto depois de reinício, expiração e avisos) começa antes do polling do Telegram.
        if (OrquestracaoHabilitada(configuration))
        {
            services.AddSingleton<TelegramAprovacoesDeAcao>();
            services.AddHostedService<ManutencaoDasAprovacoesDeAcao>();
            // Pedido das mutações GitHub pelo dono (#352): só pede ao gateway; sem conexão de código com Escrita no host,
            // o pedido lê e é recusado com o motivo, e nenhuma execução escreve (a porta de escrita responde
            // NaoConfigurado sem rede).
            services.AddSingleton<TelegramGitHub>();
        }
        // Andamento do CI de um PR (#238, AD-77): sem banco; sem conexão de CI no host, a resposta diz que não está
        // configurado.
        services.AddSingleton<TelegramCi>();
        services.AddSingleton<JobRegistry>();
        services.AddSingleton<RegistroDeOperacoesBrain>();
        services.AddSingleton(provider => new TelegramBrain(provider.GetRequiredService<IServiceScopeFactory>(), configuration, provider.GetRequiredService<RegistroDeOperacoesBrain>()));
        services.AddSingleton<IMediaTools>(_ => new MediaTools());
        services.AddSingleton<MediaPreparer>();
        services.AddSingleton<IAgentSessionDriverFactory, AgentSessionDriverFactory>();
        services.AddSingleton<TelegramDeliveryService>();
        services.AddSingleton<IShowcaseRenderer, ShowcaseRenderer>();
        // Showcase turns (#98) are intercepted before the delivery; everything else passes through to it.
        services.AddSingleton<TelegramShowcase>(provider => new TelegramShowcase(
            provider.GetRequiredService<TelegramDeliveryService>(), provider.GetRequiredService<TelegramDeliveryService>(),
            provider.GetRequiredService<IShowcaseRenderer>(), provider.GetRequiredService<AttachmentStore>(),
            provider.GetRequiredService<ILogger<TelegramShowcase>>()));
        // Brain metrics (#148) observe the session events on their way to the showcase and the delivery.
        services.AddSingleton<IAgentSessionEventSink>(provider => new MetricasDeSessaoDoBrain(
            provider.GetRequiredService<TelegramShowcase>(), provider.GetRequiredService<TelegramBrain>()));
        services.AddSingleton<OperacoesMcpDoBrain>();
        // Memória do projeto (#421, AD-123): o dante_brain das sessões do orquestrador sem mensagem do Telegram.
        services.AddSingleton<OperacoesDaMemoriaDoProjeto>();
        services.AddSingleton<IProvedorDeFerramentas, FerramentasDePlanilhaParaAgentes>();
        services.AddSingleton<IProvedorDeFerramentas, FerramentasDoBrainParaAgentes>();
        // dante_coordenacao (#308): só a sessão de revisão confinada de um roteiro o recebe.
        services.AddSingleton<IProvedorDeFerramentas, Dante.Worker.Coordenacao.FerramentasDeCoordenacao>();
        // dante_conectores (#420, AD-124): só a sessão de leitura isolada com conector concedido pela versão o recebe, e só
        // com banco e Orquestracao:Habilitada (a mesma condição do cadastro de agentes, de onde vem a versão). Sem isso, o
        // provedor não existe: a leitura isolada com conector concedido é recusada antes da CLI e nada é contatado.
        if (OrquestracaoHabilitada(configuration))
            services.AddSingleton<IProvedorDeFerramentas, Dante.Worker.Conectores.FerramentasDeConectores>();
        services.AddSingleton<IAgentToolServers, CompositorDeFerramentas>();
        services.AddSingleton<TelegramPlanilhas>();
        services.AddSingleton<SessionRegistry>();
        services.AddSingleton(_ => new AttachmentStore());
        services.AddSingleton(_ => new ArtifactStore());
        services.AddSingleton<PendingAttachments>(provider =>
            new PendingAttachments(provider.GetRequiredService<AttachmentStore>()));
        services.Configure<TelegramOptions>(configuration.GetSection(TelegramOptions.SectionName));
        services.AddSingleton<TelegramUserAuthorizer>();
        // Only the Telegram adapter consumes this client. Same transport and 100s timeout as `new HttpClient()`, but
        // connecting with Happy Eyeballs (IPv6 that ignores the SYN no longer blocks IPv4) and connection diagnostics.
        services.AddSingleton(provider => new HttpClient(DiagnosticoHttpDoTelegram.CriarHandler(
            provider.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(DiagnosticoHttpDoTelegram)))));
        services.AddSingleton<ITelegramBotApi, TelegramBotApi>();
        services.AddHostedService<Worker>();
        services.AddHostedService<TelegramPollingService>();
        // Execução contínua (#369, AD-99): depois da recuperação das aprovações e da fila. Sem a chave, não faz nada.
        var esteira = OpcoesDaEsteira(configuration);
        if (OrquestracaoHabilitada(configuration))
        {
            services.AddSingleton(esteira);
            services.AddSingleton(LimitesDeRecuperacao(configuration));
            services.AddSingleton(OpcoesDaOrdemDaEsteira(configuration));
            services.AddSingleton<EsteiraContinua>();
            if (esteira.Habilitada) services.AddHostedService(provider => provider.GetRequiredService<EsteiraContinua>());
        }
        else if (esteira.Habilitada) throw new InvalidOperationException("Orquestracao:Esteira exige Orquestracao:Habilitada e banco.");
        if (OperatingSystem.IsLinux())
            SocketDaSupervisao.Registrar(services, configuration, OrquestracaoHabilitada(configuration));
        else if (configuration.GetValue<bool>("CliSupervisionada:Habilitada"))
            throw new InvalidOperationException("A supervisão por socket Unix exige Linux.");
        return services;
    }

    // Composição opt-in do sandbox de SO (#343). Habilitado, registra o SandboxDeSo (o InteractiveAgentProcessLauncher o
    // recebe e passa a atender pedidos com sandbox em contenção estrita), troca o ConfinamentoDeEscrita padrão pelo que
    // o host autorizou em SandboxDeSo:EscritaAutorizada e reconcilia scopes órfãos na inicialização. Qualquer peça
    // inválida ou indisponível impede a inicialização com a causa; nunca há fallback sem sandbox.
    internal static IServiceCollection AddSandboxDeSo(this IServiceCollection services, IConfiguration configuration,
        string? homeDoHost = null)
    {
        var composicao = Dante.Infrastructure.Agentes.Sandbox.ComposicaoDoSandboxDeSo.DaConfiguracao(configuration,
            homeDoHost ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
        if (composicao is null) return services;
        // O Codex na lista é recusado aqui (ele confina pela própria CLI, AD-71).
        var confinamento = new Dante.Application.Agentes.ConfinamentoDeEscrita(composicao.EscritaAutorizada);
        if (!OperatingSystem.IsLinux()) throw new ArgumentException("SandboxDeSo:Habilitado exige Linux.");
        RegistrarSandboxDeSo(services, composicao, confinamento);
        return services;
    }

    [System.Runtime.Versioning.SupportedOSPlatform("linux")]
    private static void RegistrarSandboxDeSo(IServiceCollection services,
        Dante.Infrastructure.Agentes.Sandbox.ComposicaoDoSandboxDeSo composicao,
        Dante.Application.Agentes.ConfinamentoDeEscrita confinamento)
    {
        services.AddSingleton(provider => new Dante.Infrastructure.Agentes.Sandbox.SandboxDeSo(composicao.Opcoes,
            provider.GetRequiredService<Dante.Infrastructure.Agentes.IAgentExecutableResolver>(), null,
            provider.GetService<ILogger<Dante.Infrastructure.Agentes.Sandbox.SandboxDeSo>>()));
        services.Replace(ServiceDescriptor.Singleton(confinamento));
        services.Replace(ServiceDescriptor.Singleton<Dante.Application.Agentes.ICredencialDoAgente>(provider =>
            provider.GetRequiredService<Dante.Infrastructure.Agentes.Sandbox.SandboxDeSo>()));
        services.AddHostedService<Dante.Worker.Sessions.RecuperacaoDoSandboxDeSo>();
    }

    // Antes dos demais hosted services: o encerramento do ledger para por último (ordem inversa).
    internal static IServiceCollection AddLedgerDeExecucoes(this IServiceCollection services)
    {
        services.AddSingleton<EspelhoDoLedger>();
        services.AddHostedService<EncerramentoDoLedger>();
        return services;
    }

    // Fila durável e recuperação (AD-67), junto com o ledger. O processador é registrado logo depois do encerramento
    // do ledger: inicia antes do polling do Telegram (a recuperação vem antes de qualquer reivindicação) e para depois
    // dele, com o provider ainda vivo para gravar o fim das etapas em andamento.
    internal static IServiceCollection AddFilaDuravel(this IServiceCollection services, IConfiguration configuration)
    {
        var opcoes = OpcoesDaFila(configuration);
        services.AddSingleton(opcoes);
        // Contas dos providers (#369, AD-96): vagas, cota e credencial compartilhadas por todas as execuções deste Worker.
        services.CompartilharLeituraDeCota();
        var contas = OpcoesDasContas(configuration);
        // A reserva para pedidos de pessoas só existe na distribuição justa da fila (#490, AD-157): sem ela, seria ignorada em silêncio.
        if (!opcoes.DistribuicaoJusta && contas.Values.Any(conta => conta.ReservaParaPessoas > 0))
            throw new ArgumentException("ReservaParaPessoas em Orquestracao:Contas exige Orquestracao:Fila:DistribuicaoJusta.");
        // Vaga liberada acorda a fila (#490, AD-157).
        services.AddSingleton(provider => new ControleDeContas(contas, provider.GetRequiredService<IUsageQuotaReader>(),
            provider.GetRequiredService<Dante.Application.Agentes.ICredencialDoAgente>(), provider.GetService<TimeProvider>())
        {
            AoLiberarVaga = provider.GetRequiredService<SinalDaFila>().Sinalizar
        });
        services.AddSingleton(provider => new SessoesPorProjeto(provider.GetService<TimeProvider>()));
        services.AddSingleton(IdentidadeDoProcessador.DoProcessoAtual());
        services.AddSingleton<SinalDaFila>();
        services.AddSingleton<MetricasDaFila>();
        services.AddSingleton<ExecutorDeJobsDaFila>();
        services.AddSingleton<IExecutorDeEtapa>(provider => provider.GetRequiredService<ExecutorDeJobsDaFila>());
        // /tarefa (AD-68): o executor de TipoDeExecucao.Tarefa; a fila é o único caminho que executa uma tarefa.
        // A retomada depois das delegações (#309) abre a própria sessão, resolvida só quando roda.
        services.AddSingleton(provider => ActivatorUtilities.CreateInstance<ExecutorDeTarefasDaFila>(provider,
            (Func<SessionRegistry>)provider.GetRequiredService<SessionRegistry>));
        services.AddSingleton<IExecutorDeEtapa>(provider => provider.GetRequiredService<ExecutorDeTarefasDaFila>());
        // Roteiro de grupo (#308, AD-69): o executor de TipoDeExecucao.Roteiro; um passo por trabalho.
        services.AddSingleton(provider => ActivatorUtilities.CreateInstance<ExecutorDeRoteirosDaFila>(provider,
            (Func<SessionRegistry>)provider.GetRequiredService<SessionRegistry>));
        services.AddSingleton<IExecutorDeEtapa>(provider => provider.GetRequiredService<ExecutorDeRoteirosDaFila>());
        // Atualização da PR em conflito com a branch principal (#423, AD-134): o Worker conduz o passo com a rodada do implementador
        // e a revisão nas sessões do roteiro da execução. Registrar não executa nada: nenhum laço chama a atualização.
        services.AddSingleton(provider => ActivatorUtilities.CreateInstance<AgentesDaAtualizacaoDaPrNoRoteiro>(provider,
            (Func<SessionRegistry>)provider.GetRequiredService<SessionRegistry>));
        // Delegação rastreada (#309, PR 2): o executor de TipoDeExecucao.Delegada, uma subordinada por trabalho, só
        // leitura. Nada cria delegações em produção até o PR 3 (dante_coordenacao).
        services.AddSingleton(provider => ActivatorUtilities.CreateInstance<ExecutorDeDelegacoesDaFila>(provider,
            (Func<SessionRegistry>)provider.GetRequiredService<SessionRegistry>));
        services.AddSingleton<IExecutorDeEtapa>(provider => provider.GetRequiredService<ExecutorDeDelegacoesDaFila>());
        // Coordenação por papel (#310, AD-75): o executor de TipoDeExecucao.Coordenada (planejamento, avanço e síntese).
        // A interface (/grupo de um grupo no modo coordenador) cria a coordenação por ele (PR 3).
        services.AddSingleton(provider => ActivatorUtilities.CreateInstance<ExecutorDeCoordenacoesDaFila>(provider,
            (Func<SessionRegistry>)provider.GetRequiredService<SessionRegistry>));
        services.AddSingleton<IExecutorDeEtapa>(provider => provider.GetRequiredService<ExecutorDeCoordenacoesDaFila>());
        // Worktrees de execução de escrita (#307, AD-71). O limite global é 1; acima disso, só com paralelismo autorizado e
        // contenção estrita (OpcoesDeWorktrees).
        // O gerenciador Git vem da Infrastructure e lê estas opções.
        services.AddSingleton(OpcoesDeWorktrees(configuration));
        // Entrega do artefato aprovado (#311, PR 3): a identidade Git explícita do commit. Ausente ou inválida, só a
        // entrega fica bloqueada (com o motivo); o resto do Worker sobe normalmente.
        services.AddSingleton(OpcoesDaEntrega(configuration));
        services.AddSingleton<ProcessadorDaFila>();
        services.AddHostedService(provider => provider.GetRequiredService<ProcessadorDaFila>());
        return services;
    }

    // A leitura de cota da composição passa a ser uma por conta, não uma por execução.
    private static void CompartilharLeituraDeCota(this IServiceCollection services)
    {
        var original = services.LastOrDefault(s => s.ServiceType == typeof(IUsageQuotaReader));
        if (original is null) return;
        services.Replace(ServiceDescriptor.Singleton<IUsageQuotaReader>(provider => new LeitorDeCotaCompartilhado(
            (IUsageQuotaReader)(original.ImplementationInstance ?? original.ImplementationFactory?.Invoke(provider) ??
                ActivatorUtilities.CreateInstance(provider, original.ImplementationType!)),
            provider.GetService<TimeProvider>())));
    }

    // Orquestracao:Contas:<Claude|Codex>:{SessoesSimultaneas, LimiarPercentual, ReservaParaPessoas, RecusasDeCredencialAteOAviso};
    // ausentes ficam no padrão (1 sessão, 95%, nenhuma vaga reservada e 3 recusas de credencial seguidas).
    internal static IReadOnlyDictionary<Dante.Domain.Agentes.AgentKind, OpcoesDaConta> OpcoesDasContas(IConfiguration configuration)
    {
        var contas = Enum.GetValues<Dante.Domain.Agentes.AgentKind>().ToDictionary(agente => agente, _ => new OpcoesDaConta());
        foreach (var secao in configuration.GetSection("Orquestracao:Contas").GetChildren())
        {
            if (!Enum.TryParse<Dante.Domain.Agentes.AgentKind>(secao.Key, ignoreCase: false, out var agente) ||
                !Enum.IsDefined(agente) || agente.ToString() != secao.Key)
                throw new ArgumentException($"Conta desconhecida em Orquestracao:Contas: {secao.Key}.");
            var opcoes = new OpcoesDaConta(Inteiro(secao["SessoesSimultaneas"]) ?? 1,
                Inteiro(secao["LimiarPercentual"]) ?? OpcoesDaConta.LimiarPadrao, Inteiro(secao["ReservaParaPessoas"]) ?? 0,
                Inteiro(secao["RecusasDeCredencialAteOAviso"]) ?? OpcoesDaConta.RecusasDeCredencialPadrao);
            opcoes.Validar();
            contas[agente] = opcoes;
        }
        return contas;
    }

    // Orquestracao:Worktrees:{Raiz, LimiteGlobal, LimitePorRepositorio, ParalelismoAutorizado, EspacoMinimoMiB}; ausentes ficam no padrão
    // (~/.dante/worktrees, 1, 1 e false). Limite global acima de 1 exige as duas coisas (#369, AD-96): ParalelismoAutorizado
    // explícito e a contenção estrita da AD-63 em vigor neste processo. Sem uma delas, a inicialização é recusada.
    internal static OpcoesDeWorktrees OpcoesDeWorktrees(IConfiguration configuration, bool? contencaoEstrita = null)
    {
        var secao = configuration.GetSection("Orquestracao:Worktrees");
        var padrao = new OpcoesDeWorktrees();
        var opcoes = padrao with
        {
            Raiz = secao["Raiz"] is { Length: > 0 } raiz ? raiz : padrao.Raiz,
            LimiteGlobal = Inteiro(secao["LimiteGlobal"]) ?? padrao.LimiteGlobal,
            LimitePorRepositorio = Inteiro(secao["LimitePorRepositorio"]) ?? padrao.LimitePorRepositorio,
            // Sem pessoa olhando, o disco cheio passaria horas despercebido: com a esteira ligada, o mínimo tem padrão (#469, AD-148).
            EspacoMinimoMiB = Inteiro(secao["EspacoMinimoMiB"]) ?? (configuration.GetValue<bool>("Orquestracao:Esteira:Habilitada")
                ? Dante.Application.Execucoes.OpcoesDeWorktrees.EspacoMinimoDaEsteiraMiB : 0)
        };
        opcoes.Validar(secao.GetValue<bool>("ParalelismoAutorizado") &&
            (contencaoEstrita ?? Dante.Infrastructure.Agentes.OpcoesContencaoAgentes.EstritaNoAmbiente));
        return opcoes;
    }

    internal static OpcoesDaEsteira OpcoesDaEsteira(IConfiguration configuration)
    {
        var secao = configuration.GetSection("Orquestracao:Esteira");
        var padrao = new OpcoesDaEsteira();
        var opcoes = new OpcoesDaEsteira(secao.GetValue<bool>("Habilitada"), Inteiro(secao["RitmoSegundos"]) ?? padrao.RitmoSegundos,
            Inteiro(secao["SelecaoSegundos"]) ?? padrao.SelecaoSegundos);
        opcoes.Validar();
        return opcoes;
    }

    // Orquestracao:Esteira:{RodadasAdicionais, RetomadasDeEscrita} (#450, AD-142); ausentes, nada é recuperado.
    internal static LimitesDeRecuperacao LimitesDeRecuperacao(IConfiguration configuration)
    {
        var secao = configuration.GetSection("Orquestracao:Esteira");
        var limites = new LimitesDeRecuperacao(Inteiro(secao["RodadasAdicionais"]) ?? 0, Inteiro(secao["RetomadasDeEscrita"]) ?? 0);
        limites.Validar();
        return limites;
    }

    // Orquestracao:Esteira:EsperaMaximaDaRetomadaMinutos (#464, AD-147); ausente, 6 horas.
    internal static Dante.Application.Esteira.OpcoesDaOrdemDaEsteira OpcoesDaOrdemDaEsteira(IConfiguration configuration)
    {
        var opcoes = new Dante.Application.Esteira.OpcoesDaOrdemDaEsteira(
            Inteiro(configuration.GetSection("Orquestracao:Esteira")["EsperaMaximaDaRetomadaMinutos"]) ?? 360);
        opcoes.Validar();
        return opcoes;
    }

    // Orquestracao:Entrega:{AutorNome, AutorEmail}: obrigatórias para entregar; nunca herdadas do Git do host.
    internal static OpcoesDaEntrega OpcoesDaEntrega(IConfiguration configuration)
    {
        var secao = configuration.GetSection("Orquestracao:Entrega");
        return Dante.Application.Execucoes.OpcoesDaEntrega.De(secao["AutorNome"], secao["AutorEmail"]);
    }

    private static int? Inteiro(string? valor) => string.IsNullOrWhiteSpace(valor) ? null
        : int.Parse(valor, System.Globalization.CultureInfo.InvariantCulture);

    // Orquestracao:Fila:{LeaseSegundos, HeartbeatSegundos, PollingSegundos, Slots, DistribuicaoJusta}; ausentes ficam no padrão
    // (60/20/5, 1 slot e a ordem de sempre). Valores inválidos impedem a inicialização em vez de virar padrão silencioso.
    internal static OpcoesDaFila OpcoesDaFila(IConfiguration configuration)
    {
        var secao = configuration.GetSection("Orquestracao:Fila");
        var padrao = new OpcoesDaFila();
        var opcoes = padrao with
        {
            Lease = Segundos(secao["LeaseSegundos"]) ?? padrao.Lease,
            Heartbeat = Segundos(secao["HeartbeatSegundos"]) ?? padrao.Heartbeat,
            Polling = Segundos(secao["PollingSegundos"]) ?? padrao.Polling,
            Slots = secao["Slots"] is { Length: > 0 } slots ? int.Parse(slots, System.Globalization.CultureInfo.InvariantCulture) : padrao.Slots,
            DistribuicaoJusta = secao.GetValue<bool>("DistribuicaoJusta")
        };
        opcoes.Validar();
        return opcoes;
    }

    private static TimeSpan? Segundos(string? valor) => string.IsNullOrWhiteSpace(valor) ? null
        : TimeSpan.FromSeconds(double.Parse(valor, System.Globalization.CultureInfo.InvariantCulture));

    internal static bool OrquestracaoHabilitada(IConfiguration configuration) =>
        bool.TryParse(configuration["Orquestracao:Habilitada"], out var habilitada) && habilitada &&
        !string.IsNullOrWhiteSpace(configuration.GetConnectionString("Dante"));
}
