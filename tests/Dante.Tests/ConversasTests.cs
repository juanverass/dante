using Dante.Application;
using Dante.Application.Agentes;
using Dante.Application.Contextos;
using Dante.Application.Conversas;
using Dante.Application.Execucoes;
using Dante.Application.Uso;
using Dante.Domain.Agentes;
using Dante.Domain.Conversas;
using Dante.Domain.Demandas;
using Dante.Worker.Conversas;
using Dante.Worker.Execucoes;
using Dante.Worker.Sessions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Dante.Tests;

// #415 (AD-122): conversa individual persistente com um agente registrado, sem banco. O histórico vive nas portas em
// memória (o "banco"); o runtime e o SessionRegistry são descartáveis, e um runtime novo sobre as mesmas portas é o Worker
// reiniciado. Cada sessão aberta é um FakeSessionDriver: o teste lê o que o agente recebeu e responde como a CLI.
public sealed class ConversasTests : IAsyncLifetime
{
    private static readonly ProprietarioDaExecucao Dono = new("telegram", 42);
    // A mesma pessoa pela CLI supervisionada, ligada pelo host (AD-106).
    private static readonly ProprietarioDaExecucao DonoPelaCli = new("cli-local", 1000, "juan",
        [new IdentidadeDeCanal("telegram", 42)]);
    private static readonly ProprietarioDaExecucao Outro = new("telegram", 77);

    private readonly CadastroDeAgentesEmMemoria cadastro = new();
    private readonly ConversasEmMemoria memoria = new();
    private readonly FakeSessionDriverFactory drivers = new();
    private readonly string raiz = Path.Combine(Path.GetTempPath(), "dante-conversas-" + Guid.NewGuid().ToString("N"));
    private ServiceProvider provider = null!;
    private SessionRegistry sessoes = null!;
    private ControleDeContas contas = null!;

    public async Task InitializeAsync()
    {
        Directory.CreateDirectory(raiz);
        var services = new ServiceCollection().AddApplication();
        services.AddSingleton<IAgenteRepository>(cadastro);
        services.AddSingleton<IVersaoDoAgenteRepository>(cadastro);
        services.AddSingleton<IUnitOfWorkDaOrquestracao>(cadastro);
        services.AddSingleton<IAgentModelCatalog>(new CatalogoDeModelosFixo());
        services.AddSingleton<IConversaRepository>(memoria);
        services.AddSingleton<IMensagemDaConversaRepository>(memoria);
        services.AddSingleton<IUnitOfWorkDaConversas>(memoria);
        services.AddSingleton<IWorkspaceGeral>(new Workspace(raiz));
        services.AddCasosDeUsoDeConversas();
        provider = services.BuildServiceProvider();
        var agentes = provider.GetRequiredService<ICadastroDeAgentesAppService>();
        await agentes.CriarAsync(new NovoAgenteDto("conselheiro", new ConfiguracaoDoAgenteDto
        {
            Driver = AgentKind.Claude, Modelo = "opus", Capacidades = [CapacidadeDoAgente.Pesquisar]
        }, 1));
        sessoes = new SessionRegistry(drivers, NullLogger<SessionRegistry>.Instance);
        contas = Contas(1);
    }

    public async Task DisposeAsync()
    {
        await sessoes.DisposeAsync();
        await provider.DisposeAsync();
        Directory.Delete(raiz, true);
    }

    private static ControleDeContas Contas(int vagas) => new(new Dictionary<AgentKind, OpcoesDaConta>
    {
        [AgentKind.Claude] = new(vagas), [AgentKind.Codex] = new(1)
    }, new CotaLivre());

    private IConversasAppService Servico() =>
        provider.CreateScope().ServiceProvider.GetRequiredService<IConversasAppService>();

    private ConversasAoVivo Runtime(SessionRegistry? registro = null, ControleDeContas? controle = null)
    {
        var usado = registro ?? sessoes;
        return new ConversasAoVivo(provider.GetRequiredService<IServiceScopeFactory>(), controle ?? contas,
            NullLogger<ConversasAoVivo>.Instance, () => usado);
    }

    private Task<ConversaDto> NovaAsync() => Servico().CriarAsync(Dono, new NovaConversaDto("conselheiro"));

    // Espera o turno número n (contando todas as sessões) e responde como a CLI.
    private async Task<FakeSessionDriver> ResponderAsync(FakeSessionDriverFactory fabrica, int turno, string texto,
        AgentTurnOutcome desfecho = AgentTurnOutcome.Completed)
    {
        for (var i = 0; i < 400 && fabrica.Created.Sum(d => d.TurnInputs.Count) < turno; i++) await Task.Delay(25);
        var driver = fabrica.Created.Last(d => d.TurnInputs.Count > 0);
        Assert.Equal(turno, fabrica.Created.Sum(d => d.TurnInputs.Count));
        if (desfecho == AgentTurnOutcome.Completed) driver.Emit(new MessageCompletedEvent("m" + turno, texto));
        driver.Emit(new TurnCompletedEvent(desfecho));
        return driver;
    }

    [Fact]
    public async Task DepoisDeReiniciarOWorkerAProximaMensagemContinuaOAssunto()
    {
        var conversa = await NovaAsync();
        var antes = Runtime();
        var primeira = antes.EnviarAsync(Dono, conversa.Id, "Quero planejar a viagem a Lisboa em maio.", "m-1");
        var driver = await ResponderAsync(drivers, 1, "Combinado: Lisboa em maio. Quantos dias?");
        Assert.Equal("Combinado: Lisboa em maio. Quantos dias?", (await primeira.WaitAsync(TimeSpan.FromSeconds(10))).Texto);
        // Só leitura, em plan, na leitura isolada, sem ambiente do Worker e sem nenhuma ferramenta do D.A.N.T.E.
        Assert.Equal((AgentPermissionProfile.Plan, true), (driver.StartOptions!.Profile, driver.StartOptions.LeituraIsolada));
        Assert.Contains(PromptDaConversa.AvisoDaSessao, driver.StartOptions.ContextInstructions);
        Assert.Empty(driver.StartOptions.EnvironmentVariables ?? new Dictionary<string, string>());
        Assert.Equal("Quero planejar a viagem a Lisboa em maio.", driver.TurnInputs.Single().Text);

        // A segunda mensagem vai à sessão viva, só com o texto.
        var segunda = antes.EnviarAsync(Dono, conversa.Id, "Cinco dias.", "m-2");
        await ResponderAsync(drivers, 2, "Cinco dias em Lisboa, anotado.");
        Assert.True((await segunda.WaitAsync(TimeSpan.FromSeconds(10))).Respondida);
        Assert.Equal("Cinco dias.", driver.TurnInputs[1].Text);
        Assert.Single(drivers.Created);

        // Reinício: o registro de sessões e o runtime morrem; o histórico fica no banco.
        await sessoes.DisposeAsync();
        Assert.True(driver.Disposed);
        var novasSessoes = new FakeSessionDriverFactory();
        await using var registro = new SessionRegistry(novasSessoes, NullLogger<SessionRegistry>.Instance);
        // Outra interface do mesmo dono continua a conversa.
        var depois = Runtime(registro);
        var terceira = depois.EnviarAsync(DonoPelaCli, conversa.Id, "Qual bairro você sugere?", "m-3");
        var novo = await ResponderAsync(novasSessoes, 1, "Alfama, pela viagem de cinco dias.");
        Assert.Equal("Alfama, pela viagem de cinco dias.", (await terceira.WaitAsync(TimeSpan.FromSeconds(10))).Texto);
        var abertura = novo.TurnInputs.Single().Text;
        Assert.Contains("<<<HISTORICO_DA_CONVERSA", abertura);
        Assert.Contains("[1] Dono: Quero planejar a viagem a Lisboa em maio.", abertura);
        Assert.Contains("[4] Agente: Cinco dias em Lisboa, anotado.", abertura);
        Assert.EndsWith("Nova mensagem do dono:\nQual bairro você sugere?", abertura);
        Assert.DoesNotContain("Qual bairro você sugere?", abertura[..abertura.IndexOf("HISTORICO_DA_CONVERSA>>>", StringComparison.Ordinal)]);

        Assert.Equal([1L, 2, 3, 4, 5, 6], memoria.Mensagens.OrderBy(m => m.Sequencia).Select(m => m.Sequencia));
        Assert.Equal(6, (await Servico().ObterAsync(DonoPelaCli, conversa.Id))!.UltimaSequencia);
    }

    [Fact]
    public async Task DuasConversasSimultaneasNaoTrocamMensagensNemContexto()
    {
        var a = await NovaAsync();
        var b = await NovaAsync();
        // Duas vagas: as duas conversas respondem ao mesmo tempo.
        var runtime = Runtime(controle: Contas(2));
        var emA = runtime.EnviarAsync(Dono, a.Id, "Assunto A: orçamento da reforma.", "a-1");
        var emB = runtime.EnviarAsync(Dono, b.Id, "Assunto B: roteiro do livro.", "b-1");
        for (var i = 0; i < 400 && drivers.Created.Sum(d => d.TurnInputs.Count) < 2; i++) await Task.Delay(25);
        var driverDeA = drivers.Created.Single(d => d.TurnInputs.Any(t => t.Text.Contains("Assunto A")));
        var driverDeB = drivers.Created.Single(d => d.TurnInputs.Any(t => t.Text.Contains("Assunto B")));
        Assert.NotSame(driverDeA, driverDeB);
        driverDeB.Emit(new MessageCompletedEvent("b", "Resposta B."));
        driverDeB.Emit(new TurnCompletedEvent(AgentTurnOutcome.Completed));
        driverDeA.Emit(new MessageCompletedEvent("a", "Resposta A."));
        driverDeA.Emit(new TurnCompletedEvent(AgentTurnOutcome.Completed));
        Assert.Equal("Resposta A.", (await emA.WaitAsync(TimeSpan.FromSeconds(10))).Texto);
        Assert.Equal("Resposta B.", (await emB.WaitAsync(TimeSpan.FromSeconds(10))).Texto);
        Assert.Equal(2, runtime.SessoesVivas);

        // Uma sessão nova de A (depois de um reinício) só recebe o histórico de A.
        var retomadaDeA = await Servico().ObterRetomadaAsync(Dono, a.Id, Guid.NewGuid());
        Assert.Equal(["Assunto A: orçamento da reforma.", "Resposta A."], retomadaDeA.Recentes.Select(m => m.Texto));
        Assert.Equal(["Assunto A: orçamento da reforma.", "Resposta A."],
            (await Servico().ListarMensagensAsync(Dono, a.Id, 10)).Select(m => m.Texto));
        Assert.Equal(["Assunto B: roteiro do livro.", "Resposta B."],
            (await Servico().ListarMensagensAsync(Dono, b.Id, 10)).Select(m => m.Texto));
        Assert.All(memoria.Mensagens, m => Assert.Equal(m.Texto.EndsWith("A.", StringComparison.Ordinal) ||
            m.Texto.StartsWith("Assunto A", StringComparison.Ordinal) ? a.Id : b.Id, m.IdConversa));
    }

    [Fact]
    public async Task MesmaMensagemComAMesmaChaveNaoGeraDuasRespostas()
    {
        var conversa = await NovaAsync();
        var runtime = Runtime();
        var primeira = runtime.EnviarAsync(Dono, conversa.Id, "Resuma o plano.", "chave-1");
        // Reenvio durante o turno: recusado sem gravar nem abrir turno.
        for (var i = 0; i < 400 && drivers.Created.Sum(d => d.TurnInputs.Count) < 1; i++) await Task.Delay(25);
        Assert.Equal(ConversasAoVivo.TurnoEmAndamento, (await runtime.EnviarAsync(Dono, conversa.Id, "Resuma o plano.", "chave-1")).Recusa);
        await ResponderAsync(drivers, 1, "Plano: três etapas.");
        Assert.False((await primeira.WaitAsync(TimeSpan.FromSeconds(10))).JaRespondida);

        var reenvio = await runtime.EnviarAsync(Dono, conversa.Id, "Resuma o plano.", "chave-1");
        Assert.Equal(("Plano: três etapas.", true), (reenvio.Texto, reenvio.JaRespondida));
        // Também depois de um reinício e por outra interface.
        var depois = await Runtime(new SessionRegistry(new FakeSessionDriverFactory(), NullLogger<SessionRegistry>.Instance))
            .EnviarAsync(DonoPelaCli, conversa.Id, "Resuma o plano.", "chave-1");
        Assert.Equal(("Plano: três etapas.", true), (depois.Texto, depois.JaRespondida));
        Assert.Equal(1, drivers.Created.Sum(d => d.TurnInputs.Count));
        Assert.Equal(2, memoria.Mensagens.Count);
        Assert.Single(memoria.Mensagens, m => m.Autor == AutorDaMensagem.Agente);

        // O caso de uso, direto: a mesma chave devolve a mensagem já gravada, com a resposta.
        var recebida = await Servico().ReceberAsync(Dono, conversa.Id, "outro texto", "chave-1");
        Assert.Equal((false, "Resuma o plano.", "Plano: três etapas."), (recebida.Nova, recebida.Mensagem.Texto, recebida.Resposta?.Texto));
        // E uma segunda resposta para a mesma mensagem não é gravada.
        var resposta = await Servico().ResponderAsync(Dono, conversa.Id, recebida.Mensagem.Id, "Outra resposta.");
        Assert.Equal("Plano: três etapas.", resposta.Texto);
        Assert.Equal(2, memoria.Mensagens.Count);
    }

    [Fact]
    public async Task TurnoQueFalhaNaoGravaNadaEAMesmaChaveRespondeUmaVezNumaSessaoNova()
    {
        var conversa = await NovaAsync();
        var runtime = Runtime();
        var envio = runtime.EnviarAsync(Dono, conversa.Id, "Liste três ideias.", "k-1");
        var driver = await ResponderAsync(drivers, 1, "", AgentTurnOutcome.Failed);
        driver.Emit(new MessageDeltaEvent("x", "texto parcial"));
        var falha = await envio.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.False(falha.Respondida);
        Assert.Contains("nada da resposta foi gravado", falha.Recusa);
        Assert.Equal(0, runtime.SessoesVivas);
        Assert.True(driver.Disposed);
        Assert.Single(memoria.Mensagens);

        var repetido = runtime.EnviarAsync(Dono, conversa.Id, "Liste três ideias.", "k-1");
        await ResponderAsync(drivers, 2, "Ideias: A, B, C.");
        Assert.Equal("Ideias: A, B, C.", (await repetido.WaitAsync(TimeSpan.FromSeconds(10))).Texto);
        Assert.Equal(2, drivers.Created.Count);
        // A mensagem respondida não entra duas vezes: nem no histórico (só ela existia), nem gravada de novo.
        Assert.Equal("Liste três ideias.", drivers.Created[1].TurnInputs.Single().Text);
        Assert.Equal(2, memoria.Mensagens.Count);
    }

    [Fact]
    public async Task MensagemQueParecaCredencialNaoEGravadaNemEnviada()
    {
        var conversa = await NovaAsync();
        var resposta = await Runtime().EnviarAsync(Dono, conversa.Id, "use o token: ghp_abcdefghijklmnopqrstuvwxyz0123456789", "s-1");
        Assert.Contains("Possível credencial", resposta.Recusa);
        Assert.Empty(memoria.Mensagens);
        Assert.Empty(drivers.Created);
        await Assert.ThrowsAsync<ArgumentException>(() =>
            Servico().ReceberAsync(Dono, conversa.Id, "senha=hunter2hunter2", "s-2"));
        Assert.Empty(memoria.Mensagens);
    }

    [Fact]
    public async Task RespostaDoAgenteQueParecaCredencialEGravadaProtegida()
    {
        var conversa = await NovaAsync();
        var envio = Runtime().EnviarAsync(Dono, conversa.Id, "Como configuro o acesso?", "c-1");
        await ResponderAsync(drivers, 1, "Use api_key=sk-abcdefghijklmnopqrstuvwxyz0123");
        Assert.Equal(RegrasDaConversa.ConteudoProtegido, (await envio.WaitAsync(TimeSpan.FromSeconds(10))).Texto);
        Assert.DoesNotContain(memoria.Mensagens, m => m.Texto.Contains("sk-abc", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ExcluirConversaApagaOTextoEEncerraASessaoViva()
    {
        var conversa = await NovaAsync();
        var outra = await NovaAsync();
        var runtime = Runtime();
        var envio = runtime.EnviarAsync(Dono, conversa.Id, "Texto que será apagado.", "e-1");
        var driver = await ResponderAsync(drivers, 1, "Resposta que será apagada.");
        await envio.WaitAsync(TimeSpan.FromSeconds(10));
        await Servico().ReceberAsync(Dono, outra.Id, "Fica.", "f-1");

        // Outro dono não exclui: a conversa é inexistente para ele.
        Assert.Equal("A conversa não existe.", await runtime.ExcluirAsync(Outro, conversa.Id));
        Assert.Equal(1, runtime.SessoesVivas);
        Assert.Null(await runtime.ExcluirAsync(Dono, conversa.Id));
        Assert.Equal(0, runtime.SessoesVivas);
        Assert.True(driver.Disposed);
        Assert.DoesNotContain(memoria.Mensagens, m => m.IdConversa == conversa.Id);
        Assert.DoesNotContain(memoria.Conversas, c => c.Id == conversa.Id);
        Assert.Equal(["Fica."], memoria.Mensagens.Select(m => m.Texto));
        Assert.Null(await Servico().ObterAsync(Dono, conversa.Id));
        Assert.Contains("não existe", (await runtime.EnviarAsync(Dono, conversa.Id, "De novo.", "e-2")).Recusa);
    }

    [Fact]
    public async Task ConversaDeOutroDonoEInexistenteEEncerradaRecusaMensagemNova()
    {
        var conversa = await NovaAsync();
        Assert.Null(await Servico().ObterAsync(Outro, conversa.Id));
        Assert.Empty(await Servico().ListarAsync(Outro));
        Assert.Single(await Servico().ListarAsync(DonoPelaCli));
        Assert.Contains("não existe", (await Runtime().EnviarAsync(Outro, conversa.Id, "Oi.", "o-1")).Recusa);
        await Assert.ThrowsAsync<InvalidOperationException>(() => Servico().ReceberAsync(Outro, conversa.Id, "Oi.", "o-1"));

        Assert.Null(await Runtime().EncerrarAsync(Dono, conversa.Id));
        Assert.Equal(EstadoDaConversa.Encerrada, (await Servico().ObterAsync(Dono, conversa.Id))!.Estado);
        Assert.Contains("encerrada", (await Runtime().EnviarAsync(Dono, conversa.Id, "Oi.", "o-2")).Recusa);
        Assert.Empty(memoria.Mensagens);
        Assert.Empty(drivers.Created);
    }

    [Fact]
    public async Task SemVagaDaContaRecusaComAMensagemGravadaSemAbrirSessao()
    {
        var conversa = await NovaAsync();
        using var ocupada = await contas.OcuparAsync(AgentKind.Claude, escrita: false, conferirCota: false, CancellationToken.None);
        var resposta = await Runtime().EnviarAsync(Dono, conversa.Id, "Olá.", "v-1");
        Assert.Contains("não admite um turno agora", resposta.Recusa);
        Assert.Empty(drivers.Created);
        Assert.Single(memoria.Mensagens);
    }

    [Fact]
    public async Task AgenteQueNaoServeAConversaERecusadoAoCriarEAntesDeAbrirSessao()
    {
        var agentes = provider.GetRequiredService<ICadastroDeAgentesAppService>();
        await agentes.CriarAsync(new NovoAgenteDto("memorioso", new ConfiguracaoDoAgenteDto
        {
            Driver = AgentKind.Claude, Modelo = "opus", Capacidades = [CapacidadeDoAgente.Pesquisar],
            Ferramentas = [FerramentaDoDante.Brain]
        }, 1));
        await agentes.CriarAsync(new NovoAgenteDto("codificador", new ConfiguracaoDoAgenteDto
        {
            Driver = AgentKind.Codex, Modelo = "fake-mini", Capacidades = [CapacidadeDoAgente.Pesquisar]
        }, 1));
        Assert.Contains("Brain", (await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Servico().CriarAsync(Dono, new NovaConversaDto("memorioso")))).Message);
        Assert.Contains("leitura isolada", (await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Servico().CriarAsync(Dono, new NovaConversaDto("codificador")))).Message);
        Assert.Contains("embutido", (await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Servico().CriarAsync(Dono, new NovaConversaDto("claude")))).Message);
        // Projeto sem as portas do ledger: recusado, sem conversa sem projeto no lugar.
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Servico().CriarAsync(Dono, new NovaConversaDto("conselheiro", "viagens")));
        Assert.Empty(memoria.Conversas);

        // Desativado depois de criada: a sessão nova é recusada antes de qualquer processo.
        var conversa = await NovaAsync();
        await agentes.DesativarAsync("conselheiro");
        var resposta = await Runtime().EnviarAsync(Dono, conversa.Id, "Olá.", "d-1");
        Assert.NotNull(resposta.Recusa);
        Assert.Empty(drivers.Created);
    }

    [Fact]
    public async Task ResumoDaSessaoNovaFicaDentroDoLimite()
    {
        var conversa = await NovaAsync();
        var servico = Servico();
        MensagemRecebidaDto? ultima = null;
        for (var i = 1; i <= 15; i++)
        {
            ultima = await servico.ReceberAsync(Dono, conversa.Id, $"pergunta {i} " + new string('p', 3_000), $"r-{i}");
            await servico.ResponderAsync(Dono, conversa.Id, ultima.Mensagem.Id, $"resposta {i} " + new string('r', 3_000));
        }
        var atual = await servico.ReceberAsync(Dono, conversa.Id, "a pergunta atual", "r-atual");
        var retomada = await servico.ObterRetomadaAsync(Dono, conversa.Id, atual.Mensagem.Id);
        Assert.InRange(retomada.Recentes.Count, 1, RegrasDaConversa.MensagensNoResumo);
        Assert.True(retomada.Recentes.Sum(m => m.Texto.Length) <= RegrasDaConversa.TamanhoTotalDoResumo);
        Assert.All(retomada.Recentes, m => Assert.True(m.Texto.Length <= RegrasDaConversa.TamanhoMaximoNoResumo));
        // As mais recentes têm preferência, em ordem, e a mensagem atual fica de fora.
        Assert.StartsWith("resposta 15", retomada.Recentes[^1].Texto);
        Assert.Equal(retomada.Recentes.Select(m => m.Sequencia).Order(), retomada.Recentes.Select(m => m.Sequencia));
        Assert.DoesNotContain(retomada.Recentes, m => m.Texto == "a pergunta atual");
        var prompt = PromptDaConversa.Abertura(retomada, "a pergunta atual");
        Assert.EndsWith("Nova mensagem do dono:\na pergunta atual", prompt);
    }

    [Fact]
    public async Task MensagemIniciadaPorBarraEChaveInvalidaSaoRecusadasAntesDeGravar()
    {
        var conversa = await NovaAsync();
        Assert.Contains("comando da própria CLI", (await Runtime().EnviarAsync(Dono, conversa.Id, "/clear", "b-1")).Recusa);
        Assert.Contains("Chave da mensagem inválida", (await Runtime().EnviarAsync(Dono, conversa.Id, "Oi.", "chave com espaço")).Recusa);
        Assert.Empty(memoria.Mensagens);
    }

    [Fact]
    public void ProjecaoDaSessaoNoLedgerNaoLevaOTextoDaConversa()
    {
        // O espelho da sessão no ledger (AD-66) projeta só metadados: mensagem, delta e texto do turno não são persistidos.
        Assert.Null(ProjecaoDeEventosDaSessao.Projetar(1, new MessageCompletedEvent("m", "texto da conversa")));
        Assert.Null(ProjecaoDeEventosDaSessao.Projetar(1, new MessageDeltaEvent("m", "texto da conversa")));
        var turno = ProjecaoDeEventosDaSessao.Projetar(1, new TurnCompletedEvent(AgentTurnOutcome.Completed));
        Assert.DoesNotContain(turno!.Dados!.Values, valor => valor?.Contains("texto da conversa") == true);
    }

    [Fact]
    public void ConversaContaASequenciaERecusaRespostaDeOutraConversa()
    {
        var a = new Conversa("telegram", 42, Guid.NewGuid(), "conselheiro", null, DateTimeOffset.UtcNow);
        var b = new Conversa("telegram", 42, Guid.NewGuid(), "conselheiro", null, DateTimeOffset.UtcNow);
        var pergunta = a.ReceberDoDono("Oi.", "k", DateTimeOffset.UtcNow);
        Assert.Equal((1L, 1L), (pergunta.Sequencia, a.UltimaSequencia));
        Assert.Equal(2L, a.ResponderCom(pergunta, "Olá.", DateTimeOffset.UtcNow).Sequencia);
        Assert.Throws<InvalidOperationException>(() => b.ResponderCom(pergunta, "Olá.", DateTimeOffset.UtcNow));
        Assert.Throws<ArgumentException>(() => a.ReceberDoDono(" ", "k2", DateTimeOffset.UtcNow));
        a.Encerrar(DateTimeOffset.UtcNow);
        Assert.Throws<InvalidOperationException>(() => a.ReceberDoDono("Oi.", "k3", DateTimeOffset.UtcNow));
    }

    // Espera o turno número n (contando todas as sessões) e emite os eventos dados, como a CLI, seguidos do fim do turno.
    private static async Task EmitirAsync(FakeSessionDriverFactory fabrica, int turno, params AgentEvent[] eventos)
    {
        for (var i = 0; i < 400 && fabrica.Created.Sum(d => d.TurnInputs.Count) < turno; i++) await Task.Delay(25);
        Assert.Equal(turno, fabrica.Created.Sum(d => d.TurnInputs.Count));
        var driver = fabrica.Created.Last(d => d.TurnInputs.Count > 0);
        foreach (var evento in eventos) driver.Emit(evento);
        driver.Emit(new TurnCompletedEvent(AgentTurnOutcome.Completed));
    }

    // Grava direto no "banco", sem a porta: uma mensagem gravada antes das regras atuais, que um reenvio pode recuperar.
    private async Task GravarDiretoAsync(Guid idConversa, string texto, string chave)
    {
        var conversa = memoria.Conversas.Single(c => c.Id == idConversa);
        await memoria.AdicionarAsync(conversa.ReceberDoDono(texto, chave, DateTimeOffset.UtcNow));
        await memoria.SalvarAlteracoesAsync();
    }

    [Fact]
    public async Task ConversaEncerradaRecusaTurnoDaChaveSemRespostaEPreservaARespostaGravada()
    {
        var conversa = await NovaAsync();
        var runtime = Runtime();
        var primeira = runtime.EnviarAsync(Dono, conversa.Id, "Primeira pergunta.", "x-1");
        await ResponderAsync(drivers, 1, "Primeira resposta.");
        Assert.True((await primeira.WaitAsync(TimeSpan.FromSeconds(10))).Respondida);
        // Sem vaga: a pergunta fica gravada sem resposta.
        using (await contas.OcuparAsync(AgentKind.Claude, escrita: false, conferirCota: false, CancellationToken.None))
            Assert.Contains("não admite um turno agora", (await runtime.EnviarAsync(Dono, conversa.Id, "Segunda.", "x-2")).Recusa);
        Assert.Equal(3, memoria.Mensagens.Count);

        Assert.Null(await runtime.EncerrarAsync(Dono, conversa.Id));
        Assert.Equal(0, runtime.SessoesVivas);
        // O reenvio da chave sem resposta não abre turno nem sessão, neste runtime ou num Worker reiniciado.
        Assert.Contains("encerrada", (await runtime.EnviarAsync(Dono, conversa.Id, "Segunda.", "x-2")).Recusa);
        Assert.Contains("encerrada", (await Runtime().EnviarAsync(Dono, conversa.Id, "Segunda.", "x-2")).Recusa);
        await Assert.ThrowsAsync<InvalidOperationException>(() => Servico().ReceberAsync(Dono, conversa.Id, "Segunda.", "x-2"));
        var segunda = memoria.Mensagens.Single(m => m.ChaveDeIdempotencia == "x-2");
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Servico().ObterRetomadaAsync(Dono, conversa.Id, segunda.Id));
        Assert.Equal(0, runtime.SessoesVivas);
        Assert.Single(drivers.Created);
        Assert.Equal(1, drivers.Created.Sum(d => d.TurnInputs.Count));
        Assert.Equal(3, memoria.Mensagens.Count);
        // A resposta já gravada continua consultável pela mesma chave, sem novo turno.
        var consulta = await runtime.EnviarAsync(Dono, conversa.Id, "Primeira pergunta.", "x-1");
        Assert.Equal(("Primeira resposta.", true), (consulta.Texto, consulta.JaRespondida));
        Assert.Equal("Primeira resposta.", (await Servico().ReceberAsync(Dono, conversa.Id, "Primeira pergunta.", "x-1"))
            .Resposta!.Texto);
    }

    [Fact]
    public async Task RespostaReuneOsBlocosDaMensagemFinalSemComentarioIntermediarioNemDelta()
    {
        var conversa = await NovaAsync();
        var envio = Runtime().EnviarAsync(Dono, conversa.Id, "Pesquise e responda.", "bl-1");
        await EmitirAsync(drivers, 1,
            new MessageCompletedEvent("a", "Comentário de outra mensagem."),
            new MessageCompletedEvent("b", "Vou consultar."),
            new ToolStartedEvent("t1", AgentToolKind.Command, "ls"),
            new MessageDeltaEvent("b", "rascunho parcial"),
            new MessageCompletedEvent("b", "Parte 1."),
            new MessageCompletedEvent("b", "Parte 2."));
        Assert.Equal("Parte 1.\n\nParte 2.", (await envio.WaitAsync(TimeSpan.FromSeconds(10))).Texto);
        Assert.Equal("Parte 1.\n\nParte 2.", memoria.Mensagens.Single(m => m.Autor == AutorDaMensagem.Agente).Texto);
    }

    [Fact]
    public async Task CredencialNoPrimeiroBlocoDaRespostaProtegeAMensagemInteira()
    {
        var conversa = await NovaAsync();
        var envio = Runtime().EnviarAsync(Dono, conversa.Id, "Como configuro o acesso?", "bl-2");
        await EmitirAsync(drivers, 1,
            new MessageCompletedEvent("m", "Use api_key=sk-abcdefghijklmnopqrstuvwxyz0123"),
            new MessageCompletedEvent("m", "E reinicie o serviço."));
        Assert.Equal(RegrasDaConversa.ConteudoProtegido, (await envio.WaitAsync(TimeSpan.FromSeconds(10))).Texto);
        Assert.DoesNotContain(memoria.Mensagens, m => m.Texto.Contains("sk-abc", StringComparison.Ordinal));
        Assert.DoesNotContain(memoria.Mensagens, m => m.Texto.Contains("reinicie", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("/clear")]
    [InlineData("  /compact")]
    [InlineData("\n/clear")]
    public async Task PortaDiretaRecusaMensagemIniciadaPorBarraAntesDeGravar(string texto)
    {
        var conversa = await NovaAsync();
        Assert.Contains("comando da própria CLI", (await Assert.ThrowsAsync<ArgumentException>(() =>
            Servico().ReceberAsync(Dono, conversa.Id, texto, "pb-1"))).Message);
        Assert.Empty(memoria.Mensagens);
    }

    [Theory]
    [InlineData("/clear", "comando da própria CLI")]
    [InlineData("senha=hunter2hunter2", "Possível credencial")]
    public async Task ReenvioQueRecuperaTextoGravadoImproprioNaoChegaASessao(string gravado, string recusa)
    {
        var conversa = await NovaAsync();
        await GravarDiretoAsync(conversa.Id, gravado, "rg-1");
        // O texto recebido agora é inocente, mas o turno mandaria o gravado.
        var resposta = await Runtime().EnviarAsync(Dono, conversa.Id, "Texto inocente.", "rg-1");
        Assert.Contains(recusa, resposta.Recusa);
        Assert.Empty(drivers.Created);
        Assert.Contains(recusa, (await Assert.ThrowsAsync<ArgumentException>(() =>
            Servico().ReceberAsync(Dono, conversa.Id, "Texto inocente.", "rg-1"))).Message);
        Assert.Single(memoria.Mensagens);
    }

    // O histórico que vai a uma sessão nova é inspecionado mensagem a mensagem: credencial gravada antes da regra (pergunta
    // sem resposta, resposta do agente ou credencial que atravesse o corte do resumo) nunca chega ao driver.
    [Theory]
    [InlineData(false, "senha=hunter2hunter2", "hunter2")]
    [InlineData(true, "Use api_key=sk-abcdefghijklmnopqrstuvwxyz0123", "sk-abc")]
    [InlineData(false, "CORTE senha=hunter2hunter2", "hunter2")]
    public async Task RetomadaComChaveNovaNaoEnviaCredencialGravadaNoResumo(bool doAgente, string gravado, string vazamento)
    {
        var conversa = await NovaAsync();
        // O terceiro caso põe a credencial atravessando o limite de cada mensagem no resumo.
        if (gravado.StartsWith("CORTE ", StringComparison.Ordinal))
            gravado = new string('x', RegrasDaConversa.TamanhoMaximoNoResumo - 10) + " " + gravado["CORTE ".Length..];
        if (doAgente)
        {
            await GravarDiretoAsync(conversa.Id, "Como acesso?", "rs-1");
            var registro = memoria.Conversas.Single(c => c.Id == conversa.Id);
            await memoria.AdicionarAsync(registro.ResponderCom(memoria.Mensagens.Single(), gravado, DateTimeOffset.UtcNow));
            await memoria.SalvarAlteracoesAsync();
        }
        else await GravarDiretoAsync(conversa.Id, gravado, "rs-1");

        var envio = Runtime().EnviarAsync(Dono, conversa.Id, "Pergunta segura.", "rs-2");
        var driver = await ResponderAsync(drivers, 1, "Resposta segura.");
        Assert.Equal("Resposta segura.", (await envio.WaitAsync(TimeSpan.FromSeconds(10))).Texto);
        var abertura = driver.TurnInputs.Single().Text;
        Assert.Contains("<<<HISTORICO_DA_CONVERSA", abertura);
        Assert.Contains(RegrasDaConversa.ConteudoProtegido, abertura);
        Assert.DoesNotContain(vazamento, abertura, StringComparison.Ordinal);
        Assert.DoesNotContain("senha=", abertura, StringComparison.Ordinal);
        Assert.EndsWith("Nova mensagem do dono:\nPergunta segura.", abertura);
        // A própria porta da retomada já entrega o resumo protegido.
        var retomada = await Servico().ObterRetomadaAsync(Dono, conversa.Id, Guid.NewGuid());
        Assert.All(retomada.Recentes, m => Assert.DoesNotContain(vazamento, m.Texto, StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("senha=hunter2hunter2", true)]
    [InlineData("texto comum", false)]
    public void ParaGravarOuProtegidoInspecionaIntegralNormalizadoECortado(string fim, bool protegido)
    {
        var texto = new string('x', 50) + " " + fim;
        var resultado = RegrasDaConversa.ParaGravarOuProtegido(texto, 55);
        if (protegido) Assert.Equal(RegrasDaConversa.ConteudoProtegido, resultado);
        else Assert.Equal(texto[..55], resultado);
        Assert.Equal("A\uFFFDB", RegrasDaConversa.ParaGravarOuProtegido("A\0B", 100));
    }

    // O PostgreSQL não grava U+0000 em text: a entrada do dono e a resposta do agente chegam ao banco sem ele, o turno
    // termina normalmente e o domínio nunca aceita o caractere.
    [Theory]
    [InlineData("A\0B", "A\uFFFDB")]
    [InlineData("\0Oi", "\uFFFDOi")]
    public async Task CaractereNuloNaEntradaDoDonoENaRespostaDoAgenteENormalizadoAntesDeGravar(string texto, string esperado)
    {
        var conversa = await NovaAsync();
        var envio = Runtime().EnviarAsync(Dono, conversa.Id, texto, "nu-1");
        var driver = await ResponderAsync(drivers, 1, "C\0D");
        var resposta = await envio.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Null(resposta.Recusa);
        Assert.Equal("C\uFFFDD", resposta.Texto);
        Assert.Equal(esperado, driver.TurnInputs.Single().Text);
        Assert.Equal([esperado, "C\uFFFDD"], memoria.Mensagens.OrderBy(m => m.Sequencia).Select(m => m.Texto));
        Assert.DoesNotContain(memoria.Mensagens, m => m.Texto.Contains('\0', StringComparison.Ordinal));

        // A porta direta também normaliza e, depois de normalizar, inspeciona de novo: credencial continua recusada.
        var direta = await Servico().ReceberAsync(Dono, conversa.Id, "E\0F", "nu-2");
        Assert.Equal("E\uFFFDF", direta.Mensagem.Texto);
        Assert.Contains("Possível credencial", (await Assert.ThrowsAsync<ArgumentException>(() =>
            Servico().ReceberAsync(Dono, conversa.Id, "senha=hunter2hunter2\0", "nu-3"))).Message);
        var gravada = await Servico().ResponderAsync(Dono, conversa.Id, direta.Mensagem.Id, "api_key=sk-abcdefghijklmnopqrstuvwxyz0123\0");
        Assert.Equal(RegrasDaConversa.ConteudoProtegido, gravada.Texto);

        var registro = memoria.Conversas.Single(c => c.Id == conversa.Id);
        Assert.Throws<ArgumentException>(() => registro.ReceberDoDono("G\0H", "nu-4", DateTimeOffset.UtcNow));
        Assert.Throws<ArgumentException>(() => registro.ResponderCom(memoria.Mensagens.First(), "I\0J", DateTimeOffset.UtcNow));
    }

    [Fact]
    public async Task ChaveExigeCorrespondenciaIntegralAte128Caracteres()
    {
        var limite = new string('a', Conversa.TamanhoMaximoDaChave);
        Assert.True(Conversa.ChaveValida(limite));
        Assert.False(Conversa.ChaveValida(limite + "a"));
        Assert.False(Conversa.ChaveValida(limite + "\n"));
        Assert.False(Conversa.ChaveValida("k-1\n"));
        Assert.False(Conversa.ChaveValida("k-1\r\n"));
        Assert.False(Conversa.ChaveValida(""));
        var conversa = await NovaAsync();
        foreach (var chave in new[] { limite + "\n", "k-1\n" })
        {
            await Assert.ThrowsAsync<ArgumentException>(() => Servico().ReceberAsync(Dono, conversa.Id, "Oi.", chave));
            Assert.Contains("Chave da mensagem inválida", (await Runtime().EnviarAsync(Dono, conversa.Id, "Oi.", chave)).Recusa);
            Assert.Throws<ArgumentException>(() =>
                memoria.Conversas.Single().ReceberDoDono("Oi.", chave, DateTimeOffset.UtcNow));
        }
        Assert.Empty(memoria.Mensagens);
        // No limite exato, a chave é gravada inteira.
        await Servico().ReceberAsync(Dono, conversa.Id, "Oi.", limite);
        Assert.Equal(limite, memoria.Mensagens.Single().ChaveDeIdempotencia);
    }

    [Fact]
    public async Task CriarComProjetoGuardaOIdDoProjetoDoDonoERecusaAlheioArquivadoESemOAgente()
    {
        var loja = new DemandasEmMemoria.Loja();
        var agora = DateTimeOffset.UtcNow;
        ProjetoOperacional Projeto(string chave, ProprietarioDaExecucao dono, params string[] agentes) =>
            new(chave, "Projeto " + chave, dono.Canal, dono.IdDoUsuario, null, null, agentes, null, null, agora);
        var viagens = Projeto("viagens", Dono, "conselheiro");
        var arquivado = Projeto("arquivado", Dono, "conselheiro");
        arquivado.Arquivar(agora);
        lock (loja.Gate)
            loja.Projetos.AddRange([viagens, arquivado, Projeto("alheio", Outro, "conselheiro"),
                Projeto("sem-agente", Dono, "outro-agente")]);
        using var escopo = provider.CreateScope();
        var servico = new ConversasAppService(memoria, memoria, memoria,
            escopo.ServiceProvider.GetRequiredService<ICadastroDeAgentesAppService>(), new DemandasEmMemoria(loja));

        Assert.Contains("não existe", (await Assert.ThrowsAsync<InvalidOperationException>(() =>
            servico.CriarAsync(Dono, new NovaConversaDto("conselheiro", "alheio")))).Message);
        Assert.Contains("arquivado", (await Assert.ThrowsAsync<InvalidOperationException>(() =>
            servico.CriarAsync(Dono, new NovaConversaDto("conselheiro", "arquivado")))).Message);
        Assert.Contains("não participa", (await Assert.ThrowsAsync<InvalidOperationException>(() =>
            servico.CriarAsync(Dono, new NovaConversaDto("conselheiro", "sem-agente")))).Message);
        Assert.Contains("não existe", (await Assert.ThrowsAsync<InvalidOperationException>(() =>
            servico.CriarAsync(Dono, new NovaConversaDto("conselheiro", "inexistente")))).Message);
        Assert.Empty(memoria.Conversas);
        Assert.Equal(0, memoria.Confirmacoes);

        // A chave é normalizada como nos projetos; a mesma pessoa por outra interface alcança o projeto pelo vínculo.
        var criada = await servico.CriarAsync(Dono, new NovaConversaDto("conselheiro", " Viagens "));
        Assert.Equal(viagens.Id, criada.IdProjeto);
        Assert.Equal(viagens.Id, memoria.Conversas.Single().IdProjeto);
        var pelaCli = await servico.CriarAsync(DonoPelaCli, new NovaConversaDto("conselheiro", "viagens"));
        Assert.Equal(viagens.Id, pelaCli.IdProjeto);
        Assert.Equal(2, memoria.Conversas.Count);
        // Para outro dono, o projeto do dono é inexistente: nenhuma conversa nova.
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            servico.CriarAsync(Outro, new NovaConversaDto("conselheiro", "viagens")));
        Assert.Equal(2, memoria.Conversas.Count);
    }

    private sealed class Workspace(string caminho) : IWorkspaceGeral
    {
        public string Caminho => caminho;
    }

    private sealed class CotaLivre : IUsageQuotaReader
    {
        public Task<UsageReport> ReadAsync(AgentKind agent, CancellationToken cancellationToken = default)
        {
            var agora = DateTimeOffset.UtcNow;
            return Task.FromResult(new UsageReport(agent, agora,
                QuotaMetric.Of(new(10, agora.AddHours(2), TimeSpan.FromHours(5))),
                QuotaMetric.Of(new(5, agora.AddDays(3), TimeSpan.FromDays(7))), []));
        }
    }
}
