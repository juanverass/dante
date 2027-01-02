using System.Diagnostics;
using Dante.Application;
using Dante.Application.Agentes;
using Dante.Application.Grupos;
using Dante.Domain.Agentes;
using Dante.Domain.Grupos;
using Dante.Infrastructure;
using Dante.Infrastructure.Agentes;
using Dante.Infrastructure.Agentes.Sandbox;
using Dante.Worker;
using Dante.Worker.Execucoes;
using Dante.Worker.Sessions;
using Dante.Worker.Telegram;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;

namespace Dante.Tests;

// #343 (AD-79): escrita é capacidade conferida pelo host, não atributo de provider, de papel nem de prompt. Sem a
// composição opt-in do sandbox de SO (a configuração atual), o Claude continua sem escrita em todos os caminhos; com
// ela e com o Claude autorizado, a escrita abre só pelo sandbox efetivo; o revisor continua somente leitura.
[System.Runtime.Versioning.SupportedOSPlatform("linux")]
public sealed class EscritaPorCapacidadeTests : IDisposable
{
    private readonly string raiz = Path.Combine(Path.GetTempPath(), "d343-" + Guid.NewGuid().ToString("N")[..8]);

    public EscritaPorCapacidadeTests() => Directory.CreateDirectory(raiz);

    public void Dispose()
    {
        try { EstadoDoSandbox.RemoverSemSeguirLinks(raiz); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    // ---- capacidade

    [Fact]
    public void PadraoSoTemOSandboxDaPropriaCliEAAutorizacaoNuncaIncluiOCodex()
    {
        var padrao = ConfinamentoDeEscrita.Padrao;
        Assert.Equal(OrigemDoConfinamento.SandboxDaCli, padrao.Origem(AgentKind.Codex));
        Assert.Null(padrao.Origem(AgentKind.Claude));
        Assert.Equal(ConfinamentoDeEscrita.RecusaDoClaude, padrao.Recusa(AgentKind.Claude));
        Assert.Empty(padrao.AutorizadosNoSandboxDeSo);

        var autorizado = new ConfinamentoDeEscrita([AgentKind.Claude, AgentKind.Claude]);
        Assert.Equal(OrigemDoConfinamento.SandboxDeSo, autorizado.Origem(AgentKind.Claude));
        Assert.Equal(OrigemDoConfinamento.SandboxDaCli, autorizado.Origem(AgentKind.Codex));
        Assert.Null(autorizado.Recusa(AgentKind.Claude));
        Assert.Equal([AgentKind.Claude], autorizado.AutorizadosNoSandboxDeSo);

        Assert.Contains("AD-71", Assert.Throws<ArgumentException>(() => new ConfinamentoDeEscrita([AgentKind.Codex])).Message);
        Assert.Throws<ArgumentException>(() => new ConfinamentoDeEscrita([(AgentKind)99]));
        // A revisão confinada não vem da autorização de escrita: tem autorização própria do host (#518).
        foreach (var semRevisao in new[] { padrao, autorizado })
        {
            Assert.Null(semRevisao.RecusaDaRevisaoConfinada(AgentKind.Codex));
            Assert.NotNull(semRevisao.RecusaDaRevisaoConfinada(AgentKind.Claude));
        }
    }

    // A mesma versão Claude: recusada na montagem, no plano e na criação da execução sem a capacidade; aceita com ela.
    // Um plano montado com a capacidade deixa de valer quando o host a revoga.
    [Fact]
    public void MontagemDaTarefaSegueACapacidadeDoHostENaoOProvider()
    {
        var claude = VersaoClaude();
        var contexto = Dante.Application.Contextos.JobExecutionContext.Repository("@dante", "/repos/dante");

        Assert.Equal(ConfinamentoDeEscrita.RecusaDoClaude, Assert.Throws<ArgumentException>(() =>
            MontagemDaTarefa.MontarEscrita("dev", claude, contexto, "x", ConfinamentoDeEscrita.Padrao)).Message);

        var plano = MontagemDaTarefa.MontarEscrita("dev", claude, contexto, "x", SandboxDeSoTests.ClaudeAutorizado);
        Assert.True(plano.Escrita && plano.EscritaValida(SandboxDeSoTests.ClaudeAutorizado));
        Assert.NotEmpty(MontagemDaTarefa.CriarExecucao(plano, 1, "telegram", 1, DateTimeOffset.UtcNow,
            SandboxDeSoTests.ClaudeAutorizado).Etapas);

        // Revogada: o mesmo plano não é válido, não vira execução nem sessão.
        Assert.False(plano.EscritaValida(ConfinamentoDeEscrita.Padrao));
        Assert.Throws<Dante.Domain.Execucoes.EscritaSemWorktreeException>(() =>
            MontagemDaTarefa.CriarExecucao(plano, 2, "telegram", 1, DateTimeOffset.UtcNow, ConfinamentoDeEscrita.Padrao));
        Assert.Throws<Dante.Domain.Execucoes.EscritaSemWorktreeException>(() => SolicitacaoDaTarefa.Para(plano, 1));
        // Sem pedido explícito, a leitura não depende de nada disso.
        Assert.True(MontagemDaTarefa.Montar("dev", claude, contexto, "x").SomenteLeitura);
    }

    // Papéis do roteiro: quem escreve depende da capacidade conferida pelo host; quem revisa nunca escreve e só revisa
    // com sandbox somente leitura da própria CLI. Nenhum provider é fixo num papel.
    [Fact]
    public void RoteiroSeparaImplementadorERevisorSemFixarProviderNoPapel()
    {
        PassoDoRoteiro[] roteiro =
        [
            new(TipoDePassoDoRoteiro.Implementar, "dev"), new(TipoDePassoDoRoteiro.Revisar, "rev"),
            new(TipoDePassoDoRoteiro.AprovacaoHumana)
        ];
        var dev = new ParticipanteDoGrupo(Guid.NewGuid(), "dev", null, PodeEscrever: true);
        var rev = new ParticipanteDoGrupo(Guid.NewGuid(), "rev", null, PodeEscrever: false);
        var claude = VersaoClaude().Configuracao;
        var claudeRevisor = new ConfiguracaoDoAgente(AgentKind.Claude, AgentPermissionProfile.Plan, AgentPermissionProfile.Plan,
            false, capacidades: [CapacidadeDoAgente.Revisar], repositorios: ["*"]);
        var codex = new ConfiguracaoDoAgente(AgentKind.Codex, AgentPermissionProfile.Auto, AgentPermissionProfile.Auto, true,
            capacidades: [CapacidadeDoAgente.Implementar, CapacidadeDoAgente.Revisar], repositorios: ["*"]);

        // Claude implementador: recusado sem a capacidade, aceito com ela.
        Assert.Contains(ConfinamentoDeEscrita.RecusaDoClaude,
            ParticipacaoNoRoteiro.Recusa(dev, "claude-dev", claude, roteiro, ConfinamentoDeEscrita.Padrao));
        Assert.Null(ParticipacaoNoRoteiro.Recusa(dev, "claude-dev", claude, roteiro, SandboxDeSoTests.ClaudeAutorizado));
        // Codex implementador e revisor: independente da autorização do Claude.
        foreach (var confinamento in new[] { ConfinamentoDeEscrita.Padrao, SandboxDeSoTests.ClaudeAutorizado })
        {
            Assert.Null(ParticipacaoNoRoteiro.Recusa(dev, "codex-dev", codex, roteiro, confinamento));
            Assert.Null(ParticipacaoNoRoteiro.Recusa(rev, "codex-rev", codex, roteiro, confinamento));
            // Claude revisor: a autorização de escrita não concede revisão confinada.
            Assert.Contains(ConfinamentoDeEscrita.RecusaDaRevisao,
                ParticipacaoNoRoteiro.Recusa(rev, "claude-rev", claudeRevisor, roteiro, confinamento));
        }
        // O papel que revisa nunca escreve, nem implementa no mesmo papel (domínio, qualquer provider).
        Assert.Contains("não pode ter escrita", Assert.Throws<ArgumentException>(() => new ConfiguracaoDoGrupo(
            ModoDeCoordenacao.Roteiro, [dev, rev with { PodeEscrever = true }], roteiro, new PoliticaDoGrupo(0))).Message);
        Assert.Throws<ArgumentException>(() => new ConfiguracaoDoGrupo(ModoDeCoordenacao.Roteiro, [dev],
            [new(TipoDePassoDoRoteiro.Implementar, "dev"), new(TipoDePassoDoRoteiro.Revisar, "dev"),
             new(TipoDePassoDoRoteiro.AprovacaoHumana)], new PoliticaDoGrupo(0)));
        // Coordenação: ninguém escreve, com ou sem a capacidade do host (escrita depende do gateway #311).
        Assert.Contains("#311", Assert.Throws<ArgumentException>(() => new ConfiguracaoDoGrupo(ModoDeCoordenacao.Coordenador,
            [new ParticipanteDoGrupo(Guid.NewGuid(), "coord", null, false), dev], [], new PoliticaDoGrupo(0), "coord")).Message);
    }

    // ---- sessões do Worker: registry, fábrica e driver reais, processo do FakeClaude num lançador que simula o sandbox

    [Fact]
    public async Task SessaoDeEscritaDoClaudeSoAbreComAutorizacaoDoHostESandboxEfetivo()
    {
        // Sem autorização em qualquer ponto (registry ou driver), nada é lançado, mesmo com o sandbox disponível.
        foreach (var (doRegistro, doDriver) in new[]
                 {
                     (ConfinamentoDeEscrita.Padrao, ConfinamentoDeEscrita.Padrao),
                     (ConfinamentoDeEscrita.Padrao, SandboxDeSoTests.ClaudeAutorizado),
                     (SandboxDeSoTests.ClaudeAutorizado, ConfinamentoDeEscrita.Padrao)
                 })
        {
            var lancador = new LancadorRegistrado(suportaSandbox: true);
            await using var sessoes = Registro(lancador, doRegistro, doDriver);
            var recusa = await sessoes.StartAsync(PedidoDeEscrita(sessoes));
            Assert.False(recusa.Accepted);
            Assert.Contains("não está autorizada", recusa.Error ?? recusa.Session?.Error);
            Assert.Empty(lancador.Pedidos);
        }

        // Autorizado, mas o lançador não atende sandbox (sem SandboxDeSo, compatibilidade, outro sistema): recusa antes
        // do processo. Não existe fallback para a sessão comum.
        var semSandbox = new LancadorRegistrado(suportaSandbox: false);
        await using (var sessoes = Registro(semSandbox, SandboxDeSoTests.ClaudeAutorizado, SandboxDeSoTests.ClaudeAutorizado))
        {
            var recusa = await sessoes.StartAsync(PedidoDeEscrita(sessoes));
            Assert.False(recusa.Accepted);
            Assert.Empty(semSandbox.Pedidos);
        }

        // Autorizado e com sandbox: o pedido chega ao lançador com sandbox de escrita, sem ferramentas nem aprovação.
        var comSandbox = new LancadorRegistrado(suportaSandbox: true);
        await using (var sessoes = Registro(comSandbox, SandboxDeSoTests.ClaudeAutorizado, SandboxDeSoTests.ClaudeAutorizado))
        {
            var aceita = await sessoes.StartAsync(PedidoDeEscrita(sessoes));
            Assert.True(aceita.Accepted, aceita.Error);
            var pedido = Assert.Single(comSandbox.Pedidos);
            Assert.Equal(ModoDoSandbox.Escrita, pedido.Sandbox!.Modo);
            Assert.Contains("bypassPermissions", pedido.Arguments);
            Assert.DoesNotContain("--mcp-config", pedido.Arguments);
            Assert.DoesNotContain("--permission-prompt-tool", pedido.Arguments);
            // Cancelamento: o executor fecha a sessão reservada e o processo do agente termina.
            var processo = Assert.Single(comSandbox.Processos);
            Assert.True((await sessoes.CloseReservedAsync(1, aceita.Session!.Id)).Accepted);
            await Eventually(() => Encerrado(processo.ProcessId));
        }

        // Contratos antigos intactos: a sessão comum do Claude não pede sandbox e continua com aprovação pelo host.
        var comum = new LancadorRegistrado(suportaSandbox: false);
        await using (var sessoes = Registro(comum, ConfinamentoDeEscrita.Padrao, ConfinamentoDeEscrita.Padrao))
        {
            var aceita = await sessoes.StartAsync(new SessionStartRequest(1, AgentKind.Claude,
                Dante.Application.Contextos.JobExecutionContext.Repository("@dante", AppContext.BaseDirectory), null,
                AgentPermissionProfile.Plan, AgentModelSelection.CliDefault));
            Assert.True(aceita.Accepted, aceita.Error);
            Assert.Null(Assert.Single(comum.Pedidos).Sandbox);
            Assert.Contains("--permission-prompt-tool", comum.Pedidos[0].Arguments);
            await sessoes.CloseAsync(1, aceita.Session!.Id);
        }
    }

    // Cancelar durante o lançamento não deixa sessão nem processo.
    [Fact]
    public async Task CancelamentoAntesDoLancamentoNaoDeixaProcesso()
    {
        var lancador = new LancadorRegistrado(suportaSandbox: true);
        await using var driver = new ClaudeSessionDriver(lancador, confinamento: SandboxDeSoTests.ClaudeAutorizado);
        using var cancelado = new CancellationTokenSource();
        await cancelado.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => driver.StartAsync(new AgentSessionStartOptions(
            AppContext.BaseDirectory, Profile: AgentPermissionProfile.Auto, EscritaConfinada: true), cancelado.Token));
        Assert.Empty(lancador.Processos);
    }

    // ---- composição opt-in no Worker

    [Fact]
    public void SemOptInExplicitoNadaEhCompostoEAEscritaDoClaudeContinuaRecusada()
    {
        foreach (var valores in new Dictionary<string, string?>[]
                 {
                     new(),
                     // Seção inteira e até a autorização, mas sem Habilitado: nada.
                     new() { ["SandboxDeSo:Provedores:Claude:PrazoMaximoMinutos"] = "30", ["SandboxDeSo:EscritaAutorizada:0"] = "Claude" },
                     new() { ["SandboxDeSo:Habilitado"] = "false", ["SandboxDeSo:EscritaAutorizada:0"] = "Claude",
                         ["SandboxDeSo:Provedores:Claude:PrazoMaximoMinutos"] = "30" },
                     new() { ["SandboxDeSo:Habilitado"] = " " }
                 })
        {
            var configuracao = Configuracao(valores);
            Assert.Null(ComposicaoDoSandboxDeSo.DaConfiguracao(configuracao, Home, ModoContencaoAgentes.Estrito, true, _ => true));
            var services = Servicos(configuracao);
            Assert.DoesNotContain(services, s => s.ImplementationType == typeof(RecuperacaoDoSandboxDeSo));
            using var provider = services.BuildServiceProvider();
            Assert.Same(ConfinamentoDeEscrita.Padrao, provider.GetRequiredService<ConfinamentoDeEscrita>());
            Assert.Null(provider.GetService<SandboxDeSo>());
            Assert.False(provider.GetRequiredService<IInteractiveAgentProcessLauncher>().SuportaSandboxDeSo(AgentKind.Claude));
        }
    }

    // A configuração versionada do homelab (appsettings e o serviço systemd) não liga o sandbox nem autoriza escrita.
    [Fact]
    public void ConfiguracaoVersionadaDoHomelabNaoAtivaAEscritaDoClaude()
    {
        var repositorio = RaizDoRepositorio();
        var servico = File.ReadAllLines(Path.Combine(repositorio, "deploy", "systemd", "dante.service"));
        var ambiente = servico.Where(linha => linha.StartsWith("Environment=", StringComparison.Ordinal))
            .Select(linha => linha["Environment=".Length..].Trim('"').Split('=', 2))
            .ToDictionary(par => par[0].Replace("__", ":", StringComparison.Ordinal), par => (string?)par[1]);
        Assert.DoesNotContain(servico, linha => linha.Contains("SandboxDeSo", StringComparison.Ordinal));
        var configuracao = new ConfigurationBuilder()
            .AddJsonFile(Path.Combine(repositorio, "src", "Dante.Worker", "appsettings.json"))
            .AddInMemoryCollection(ambiente).Build();
        Assert.Null(ComposicaoDoSandboxDeSo.DaConfiguracao(configuracao, Home, ModoContencaoAgentes.Estrito, true, _ => true));
        using var provider = Servicos(configuracao).BuildServiceProvider();
        Assert.Equal(ConfinamentoDeEscrita.RecusaDoClaude, provider.GetRequiredService<ConfinamentoDeEscrita>().Recusa(AgentKind.Claude));
    }

    [Fact]
    public void OptInInvalidoOuIndisponivelRecusaAComposicaoInteira()
    {
        Dictionary<string, string?> Valido() => new()
        {
            ["SandboxDeSo:Habilitado"] = "true", ["SandboxDeSo:RaizDoEstado"] = Path.Combine(raiz, "e"),
            ["SandboxDeSo:Provedores:Claude:PrazoMaximoMinutos"] = "30", ["SandboxDeSo:EscritaAutorizada:0"] = "Claude"
        };
        ComposicaoDoSandboxDeSo? Compor(Dictionary<string, string?> valores, ModoContencaoAgentes modo = ModoContencaoAgentes.Estrito,
            bool linux = true, Func<string, bool>? executavel = null) =>
            ComposicaoDoSandboxDeSo.DaConfiguracao(Configuracao(valores), Home, modo, linux, executavel ?? (_ => true));

        var valida = Compor(Valido())!;
        Assert.Equal([AgentKind.Claude], valida.EscritaAutorizada);
        Assert.Equal(TimeSpan.FromMinutes(30), valida.Opcoes.Provedores[AgentKind.Claude].Limites.PrazoMaximo);
        // Sem EscritaAutorizada: sandbox composto, ninguém escreve por ele.
        var semAutorizacao = Valido();
        semAutorizacao.Remove("SandboxDeSo:EscritaAutorizada:0");
        Assert.Empty(Compor(semAutorizacao)!.EscritaAutorizada);

        Assert.Contains("Habilitado", Assert.Throws<ArgumentException>(() => Compor(Valido().Com("SandboxDeSo:Habilitado", "sim"))).Message);
        Assert.Contains("Linux", Assert.Throws<ArgumentException>(() => Compor(Valido(), linux: false)).Message);
        Assert.Contains("estrita", Assert.Throws<ArgumentException>(() => Compor(Valido(), ModoContencaoAgentes.Compatibilidade)).Message);
        Assert.Contains("bubblewrap", Assert.Throws<ArgumentException>(() => Compor(Valido(), executavel: _ => false)).Message);
        Assert.Contains("Python", Assert.Throws<ArgumentException>(() =>
            Compor(Valido(), executavel: caminho => caminho.EndsWith("bwrap", StringComparison.Ordinal))).Message);
        Assert.Contains("Gemini", Assert.Throws<ArgumentException>(() => Compor(Valido().Com("SandboxDeSo:EscritaAutorizada:0", "Gemini"))).Message);
        Assert.Throws<ArgumentException>(() => Compor(Valido().Com("SandboxDeSo:EscritaAutorizada:0", "claude")));
        // Autorizado sem perfil: o Codex não tem perfil conhecido.
        Assert.Contains("sem perfil", Assert.Throws<ArgumentException>(() => Compor(Valido().Com("SandboxDeSo:EscritaAutorizada:1", "Codex"))).Message);
        // Perfil inválido (o mesmo validador da #341).
        Assert.Throws<ArgumentException>(() => Compor(Valido().Com("SandboxDeSo:Provedores:Claude:PrazoMaximoMinutos", "0")));
        Assert.Throws<ArgumentException>(() => Compor(Valido().Com("SandboxDeSo:Provedores:Claude:Egress:0", "*.anthropic.com:443")));
        Assert.Throws<ArgumentException>(() => Compor(Valido().Com("SandboxDeSo:RaizDoEstado", "relativa")));
        // O Codex com perfil próprio continua fora da escrita pelo sandbox (ele confina pela própria CLI).
        var codex = Valido().Com("SandboxDeSo:Provedores:Codex:NomeDoExecutavel", "codex").Com("SandboxDeSo:EscritaAutorizada:1", "Codex");
        Assert.Equal([AgentKind.Claude, AgentKind.Codex], Compor(codex)!.EscritaAutorizada);
        Assert.Contains("AD-71", Assert.Throws<ArgumentException>(() =>
            new ServiceCollection().AddSandboxDeSo(Configuracao(codex.Com("SandboxDeSo:Bubblewrap", "/usr/bin/env")
                .Com("SandboxDeSo:Python", "/usr/bin/env")), Home)).Message);
    }

    // Composição válida: o lançador do Worker atende o sandbox, a capacidade do host autoriza o Claude e a
    // reconciliação dos scopes órfãos é um hosted service anterior à fila.
    [Fact]
    public void OptInValidoCompoeSandboxCapacidadeEReconciliacaoAntesDaFila()
    {
        if (Environment.GetEnvironmentVariable("DANTE_AGENT_CONTAINMENT_MODE") is { Length: > 0 } modo && modo != "strict") return;
        var configuracao = Configuracao(new()
        {
            ["SandboxDeSo:Habilitado"] = "true", ["SandboxDeSo:RaizDoEstado"] = Path.Combine(raiz, "e"),
            // Existe em qualquer host Linux; nenhum processo é lançado aqui.
            ["SandboxDeSo:Bubblewrap"] = "/usr/bin/env", ["SandboxDeSo:Python"] = "/usr/bin/env",
            ["SandboxDeSo:EscritaAutorizada:0"] = "Claude", ["SandboxDeSo:Provedores:Claude:PrazoMaximoMinutos"] = "30",
            ["ConnectionStrings:Dante"] = "Host=127.0.0.1;Port=1;Database=x;Username=x;Password=x",
            ["Orquestracao:Habilitada"] = "true"
        });
        // A composição real do Worker (AddWorker): a reconciliação vem antes do ledger e do processador da fila.
        var services = Servicos(configuracao);
        var hospedados = services.Where(s => s.ServiceType == typeof(IHostedService)).ToList();
        Assert.Equal(typeof(RecuperacaoDoSandboxDeSo), hospedados[0].ImplementationType);
        using var provider = services.BuildServiceProvider();
        Assert.Equal(OrigemDoConfinamento.SandboxDeSo, provider.GetRequiredService<ConfinamentoDeEscrita>().Origem(AgentKind.Claude));
        Assert.NotNull(provider.GetRequiredService<SandboxDeSo>());
        var lancador = provider.GetRequiredService<IInteractiveAgentProcessLauncher>();
        Assert.True(lancador.SuportaSandboxDeSo(AgentKind.Claude));
        Assert.False(lancador.SuportaSandboxDeSo(AgentKind.Codex));
    }

    // ---- recuperação de scopes depois da queda do Worker

    [Fact]
    public async Task ReconciliacaoParaSoScopeSemDonoERemoveOEstadoDepois()
    {
        var raizDoEstado = Path.Combine(raiz, "e");
        using var viva = EstadoDoSandbox.Criar(raizDoEstado, 1000, 1000); // trava segura: sessão viva deste Worker
        var orfao = EstadoDeWorkerMorto(raizDoEstado);
        var teimoso = EstadoDeWorkerMorto(raizDoEstado);
        var semScope = EstadoDeWorkerMorto(raizDoEstado);
        var desconhecida = "dante-agent-" + Guid.NewGuid().ToString("N") + ".scope"; // scope sem estado: não é do sandbox
        var carregados = new HashSet<string>(StringComparer.Ordinal)
        {
            Unidade(viva.Id), Unidade(orfao), Unidade(teimoso), desconhecida
        };
        var paradas = new List<string>();
        var sandbox = new SandboxDeSo(new OpcoesSandboxDeSo { RaizDoEstado = raizDoEstado, HomeDoHost = Home }, new ResolvedorFixo("/usr/bin/true"),
            null, null, _ => Task.FromResult<IReadOnlyCollection<string>>(carregados.ToArray()), (unidade, _) =>
            {
                paradas.Add(unidade);
                if (unidade == Unidade(teimoso)) throw new InvalidOperationException("systemctl falhou");
                carregados.Remove(unidade);
                return Task.CompletedTask;
            });

        var relatorio = await sandbox.RecuperarAsync();

        Assert.Equal(new[] { Unidade(orfao), Unidade(teimoso) }.Order(), paradas.Order());
        Assert.Equal([Unidade(orfao)], relatorio.ScopesParados);
        Assert.Equal([Unidade(teimoso)], relatorio.ScopesNaoParados);
        Assert.Equal(new[] { orfao, semScope }.Order(), relatorio.EstadosRemovidos.Order());
        Assert.True(Directory.Exists(viva.Caminho));
        Assert.True(Directory.Exists(Path.Combine(raizDoEstado, teimoso)));
        Assert.Contains(desconhecida, carregados);
        Assert.Contains(Unidade(viva.Id), carregados);

        // Listagem ilegível: nada é parado nem removido.
        var cego = new SandboxDeSo(new OpcoesSandboxDeSo { RaizDoEstado = raizDoEstado, HomeDoHost = Home }, new ResolvedorFixo("/usr/bin/true"),
            null, null, _ => throw new IOException("sem systemd"), (unidade, _) => throw new InvalidOperationException("não pode parar"));
        var adiado = await cego.RecuperarAsync();
        Assert.True(adiado.ListagemIndisponivel);
        Assert.True(Directory.Exists(Path.Combine(raizDoEstado, teimoso)));

        // O hosted service da inicialização faz a mesma passada; a segunda passada para o teimoso.
        await new RecuperacaoDoSandboxDeSo(sandbox, NullLogger<RecuperacaoDoSandboxDeSo>.Instance).StartAsync(CancellationToken.None);
        Assert.Equal(2, paradas.Count(unidade => unidade == Unidade(teimoso)));
        viva.Remover();
    }

    // ---- apoio

    internal static string Home => Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

    private static string Unidade(string id) => "dante-agent-" + id + ".scope";

    // O que fica de uma sessão de um Worker morto: diretório e trava que ninguém segura.
    private static string EstadoDeWorkerMorto(string raizDoEstado)
    {
        var id = Guid.NewGuid().ToString("N");
        Directory.CreateDirectory(Path.Combine(raizDoEstado, id, "home"));
        File.WriteAllText(Path.Combine(raizDoEstado, id + ".trava"), "");
        return id;
    }

    private static VersaoDoAgenteDto VersaoClaude() => AgentesDominioTests.Versao(new ConfiguracaoDoAgente(AgentKind.Claude,
        AgentPermissionProfile.Auto, AgentPermissionProfile.Auto, true, capacidades: [CapacidadeDoAgente.Implementar],
        repositorios: ["*"]));

    private static SessionRegistry Registro(IInteractiveAgentProcessLauncher lancador, ConfinamentoDeEscrita doRegistro,
        ConfinamentoDeEscrita doDriver) =>
        new(new AgentSessionDriverFactory(lancador, confinamento: doDriver), NullLogger<SessionRegistry>.Instance,
            new TelegramDeliveryService(new TarefaPelaFilaEndToEndTests.BotDeTeste(), NullLogger<TelegramDeliveryService>.Instance),
            confinamento: doRegistro);

    private static SessionStartRequest PedidoDeEscrita(SessionRegistry sessoes) => new(1, AgentKind.Claude,
        Dante.Application.Contextos.JobExecutionContext.Repository("@dante", AppContext.BaseDirectory), null,
        AgentPermissionProfile.Auto, AgentModelSelection.CliDefault,
        RegisteredAgent: new AgenteDaSessao("dev", VersaoClaude()) { EscritaConfinada = true },
        Observer: new ObservadorDaTarefa(sessoes, 1));

    private static IConfiguration Configuracao(Dictionary<string, string?> valores) =>
        new ConfigurationBuilder().AddInMemoryCollection(valores).Build();

    private static IServiceCollection Servicos(IConfiguration configuracao) =>
        new ServiceCollection().AddLogging().AddApplication().AddInfrastructure(configuracao).AddWorker(configuracao);

    private static string RaizDoRepositorio()
    {
        var atual = new DirectoryInfo(AppContext.BaseDirectory);
        while (atual is not null && !File.Exists(Path.Combine(atual.FullName, "Dante.sln"))) atual = atual.Parent;
        return atual?.FullName ?? throw new InvalidOperationException("Raiz do repositório não encontrada.");
    }

    private static bool Encerrado(int pid)
    {
        try
        {
            using var processo = Process.GetProcessById(pid);
            return processo.HasExited;
        }
        catch (ArgumentException) { return true; }
    }

    private static async Task Eventually(Func<bool> condicao)
    {
        var limite = DateTime.UtcNow.AddSeconds(20);
        while (!condicao())
        {
            if (DateTime.UtcNow > limite) Assert.Fail("Condição não satisfeita a tempo.");
            await Task.Delay(50);
        }
    }

    // Lançador que registra pedidos e processos. Com sandbox, roda o FakeClaude pelo LancadorSimulandoSandbox da #341.
    private sealed class LancadorRegistrado(bool suportaSandbox) : IInteractiveAgentProcessLauncher
    {
        private readonly SandboxDeSoTests.LancadorSimulandoSandbox simulado = new();
        public List<AgentProcessRequest> Pedidos { get; } = [];
        public List<InteractiveAgentProcess> Processos { get; } = [];
        public bool SuportaSandboxDeSo(AgentKind agente) => suportaSandbox && agente == AgentKind.Claude;

        public async Task<InteractiveAgentProcess> StartAsync(AgentProcessRequest request, Func<string, string>? redactOutput = null,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Pedidos.Add(request);
            if (request.Sandbox is not null && !suportaSandbox) throw new AgentProcessStartException("sem sandbox");
            var processo = await simulado.StartAsync(request, redactOutput, cancellationToken);
            Processos.Add(processo);
            return processo;
        }
    }
}

internal static class DicionarioDeConfiguracao
{
    public static Dictionary<string, string?> Com(this Dictionary<string, string?> valores, string chave, string? valor)
    {
        var copia = new Dictionary<string, string?>(valores) { [chave] = valor };
        return copia;
    }
}
