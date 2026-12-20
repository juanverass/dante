using System.Reflection;
using Dante.Application.Agentes;
using Dante.Application.Contextos;
using Dante.Application.Execucoes;
using Dante.Application.Uso;
using Dante.Domain.Agentes;
using Dante.Domain.Execucoes;
using Dante.Worker.Coordenacao;
using Dante.Worker.Execucoes;
using Dante.Worker.Sessions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using static Dante.Tests.FilaDuravelPostgreSqlTests;

namespace Dante.Tests;

// #403 (AD-133): vagas, cota e limite real do provider em toda execução que abre sessão pela fila, não só no roteiro. Sem banco
// nem CLI: os casos de uso são falsos (Falso<T>) e as sessões usam o driver falso; o controle de contas é o real.
public sealed class ContasEmTodaExecucaoTests : IAsyncDisposable
{
    private const string ErroDeLimite = "429 Too Many Requests: usage limit reached for this account.";
    private const string Resultado = """{"resposta":"Sim.","confianca":"alta","evidencias":[]}""";
    private static readonly string Hash = new('d', 64);

    private readonly string repositorio = Path.Combine(Path.GetTempPath(), "dante-contas-" + Guid.NewGuid().ToString("N"));
    private readonly Cotas cotas = new();
    private readonly Falso<IDelegacoesAppService> delegacoes;
    private readonly Falso<IFilaDeExecucoesAppService> fila;
    private readonly Falso<ICoordenacoesAppService> coordenacoes;
    private readonly ServiceProvider provider;
    private readonly EspelhoDoLedger espelho;
    private readonly FakeSessionDriverFactory drivers = new();
    private readonly FerramentasCapturadas ferramentas = new();
    private readonly SessionRegistry sessoes;
    private readonly Guid idDaSubordinada = Guid.NewGuid();
    private readonly Guid etapaDaCoordenacao = Guid.NewGuid();
    private readonly Guid etapaDaSintese = Guid.NewGuid();
    // A primeira etapa da tarefa confere a execução e a etapa do ledger com a versão do pedido.
    private readonly VersaoDoAgenteDto versaoDaTarefa = Versao();
    private readonly Execucao execucaoDaTarefa;
    private readonly EtapaDaExecucao etapaDaTarefa;

    public ContasEmTodaExecucaoTests()
    {
        Directory.CreateDirectory(repositorio);
        delegacoes = Falso<IDelegacoesAppService>.Criar(Delegacoes);
        fila = Falso<IFilaDeExecucoesAppService>.Criar((metodo, argumentos) => metodo.Name switch
        {
            nameof(IFilaDeExecucoesAppService.ConcluirEtapaAsync) => Task.FromResult(EstadoDaEtapa.Concluida),
            nameof(IFilaDeExecucoesAppService.EnfileirarTarefaAsync) => Task.FromResult(new ExecucaoNaFilaDto((long)argumentos[1]!,
                $"E{argumentos[1]}", execucaoDaTarefa!.Id, true)),
            _ => Padrao(metodo)
        });
        coordenacoes = Falso<ICoordenacoesAppService>.Criar(Coordenacoes);
        var cadastro = Falso<ICadastroDeAgentesAppService>.Criar((metodo, _) => metodo.Name == nameof(ICadastroDeAgentesAppService.ResolverAsync)
            ? Task.FromResult(new ResolucaoDeAgenteDto { Handle = "dev", Versao = Versao() }) : Padrao(metodo));
        var ledger = Falso<ILedgerDeExecucoesAppService>.Criar((metodo, _) => metodo.ReturnType == typeof(Task<long>)
            ? Task.FromResult(77L) : Padrao(metodo));
        execucaoDaTarefa = new Execucao(77, TipoDeExecucao.Tarefa, "telegram", 1001, Contexto, "Pedido.", DateTimeOffset.UtcNow,
            idVersaoDoAgente: versaoDaTarefa.Id);
        etapaDaTarefa = new EtapaDaExecucao(execucaoDaTarefa, 1, TipoDeEtapa.TurnoDeAgente, false, PoliticaDeRetomada.Automatica,
            DateTimeOffset.UtcNow, AgentKind.Codex, versaoDaTarefa.Configuracao.Modelo, versaoDaTarefa.Configuracao.Esforco);
        var etapas = Falso<IEtapaDaExecucaoRepository>.Criar((metodo, _) => metodo.Name == "ObterPorIdAsync"
            ? Task.FromResult<EtapaDaExecucao?>(etapaDaTarefa) : Padrao(metodo));
        var execucoes = Falso<IExecucaoRepository>.Criar((metodo, _) => metodo.Name == "ObterPorIdAsync"
            ? Task.FromResult<Execucao?>(execucaoDaTarefa) : Padrao(metodo));
        provider = new ServiceCollection()
            .AddSingleton(delegacoes.Servico).AddSingleton(fila.Servico).AddSingleton(coordenacoes.Servico)
            .AddSingleton(cadastro.Servico).AddSingleton(ledger.Servico).AddSingleton(etapas.Servico).AddSingleton(execucoes.Servico)
            .BuildServiceProvider();
        espelho = new EspelhoDoLedger(Escopos, NullLogger<EspelhoDoLedger>.Instance);
        sessoes = new SessionRegistry(drivers, NullLogger<SessionRegistry>.Instance, toolServers: ferramentas, ledger: espelho);
    }

    private IServiceScopeFactory Escopos => provider.GetRequiredService<IServiceScopeFactory>();

    public async ValueTask DisposeAsync()
    {
        cotas.LiberarTodas();
        await sessoes.DisposeAsync();
        await espelho.DisposeAsync();
        await provider.DisposeAsync();
        Directory.Delete(repositorio, true);
    }

    [Fact]
    public async Task LimiteNoTurnoFechaAContaAntesDoDesfechoEnquantoOResetAindaEstaSendoLido()
    {
        var observadores = new (string Nome, Func<LimiteDaConta, IAgentSessionEventSink> Criar, Func<IAgentSessionEventSink, Task> Turno)[]
        {
            ("roteiro", l => new ObservadorDoRoteiro(sessoes, 1, l), o => ((ObservadorDoRoteiro)o).Turno),
            ("tarefa", l => new ObservadorDaTarefa(sessoes, 1, l), o => ((ObservadorDaTarefa)o).Turno)
        };
        foreach (var (nome, criar, turno) in observadores)
        {
            var contas = Contas(vagas: 2);
            cotas.Uso[AgentKind.Codex] = 10;
            // Turno que terminou bem não fecha nada, mesmo com a palavra "limit" no texto.
            var livre = criar(new LimiteDaConta(contas, AgentKind.Codex));
            await livre.PublishAsync(Sessao(), new TurnCompletedEvent(AgentTurnOutcome.Completed, ErroDeLimite), default);
            using (await contas.OcuparAsync(AgentKind.Codex, false, true, default)) { }

            cotas.Prender(AgentKind.Codex);
            var leiturasAntes = cotas.Leituras;
            var limite = new LimiteDaConta(contas, AgentKind.Codex);
            var observador = criar(limite);
            await observador.PublishAsync(Sessao(), new TurnCompletedEvent(AgentTurnOutcome.Failed, ErroDeLimite), default);
            // O desfecho só chega ao executor com a conta já fechada, e a leitura do reset ainda não terminou.
            Assert.True(turno(observador).IsCompleted, nome);
            Assert.Contains("limite do provider", RecusaImediata(contas, AgentKind.Codex)?.Message);
            // O registro é o do observador, uma vez por passo.
            var registro = limite.Registrar(ErroDeLimite)!;
            Assert.False(registro.IsCompleted, nome);
            // A recusa vem antes de a leitura do reset começar: espera o início dela antes de contar.
            await Eventually(async () => cotas.Leituras - leiturasAntes >= 1);
            Assert.Equal(1, cotas.Leituras - leiturasAntes);
            // A outra conta segue admitindo.
            using (await contas.OcuparAsync(AgentKind.Claude, false, true, default)) { }
            cotas.Uso[AgentKind.Codex] = 100;
            cotas.Liberar(AgentKind.Codex);
            var ate = await registro;
            Assert.True(ate > DateTimeOffset.UtcNow.AddHours(1), nome);
            Assert.Equal(ate, contas.Situacao().Single(c => c.Conta == AgentKind.Codex).SaturadaAte);
            await Recusa(contas, AgentKind.Codex);
        }

        // Falha da sessão inteira (sem turno) também fecha.
        var outras = Contas(vagas: 2);
        cotas.Prender(AgentKind.Codex);
        await new ObservadorDoRoteiro(sessoes, 1, new LimiteDaConta(outras, AgentKind.Codex))
            .PublishAsync(Sessao(), new ErrorEvent(ErroDeLimite), default);
        Assert.NotNull(RecusaImediata(outras, AgentKind.Codex));
    }

    [Fact]
    public async Task VagaDaContaValeParaDelegacaoCoordenacaoETarefaJuntas()
    {
        var contas = Contas(vagas: 1);
        var delegacao = new ExecutorDeDelegacoesDaFila(Escopos, () => sessoes, NullLogger<ExecutorDeDelegacoesDaFila>.Instance,
            contas: contas);
        var executando = delegacao.ExecutarAsync(Alvo(TipoDeExecucao.Delegada, idDaSubordinada),
            Controle(Alvo(TipoDeExecucao.Delegada, idDaSubordinada)), CancellationToken.None);
        var driver = await TurnoAsync();
        Assert.Equal(1, contas.Situacao().Single(c => c.Conta == AgentKind.Codex).SessoesAtivas);

        // Com a única vaga da conta ocupada pela delegação, a coordenação e a retomada da tarefa esperam sem iniciar a etapa
        // nem abrir sessão; o processador as devolve sem contar tentativa.
        var coordenacao = new ExecutorDeCoordenacoesDaFila(Escopos, () => sessoes,
            NullLogger<ExecutorDeCoordenacoesDaFila>.Instance, contas: contas);
        var semVaga = await Assert.ThrowsAsync<ContaIndisponivelException>(() => coordenacao.ExecutarAsync(
            Coordenada(), Controle(Coordenada()), CancellationToken.None));
        Assert.Contains("vaga", semVaga.Message);
        var tarefa = new ExecutorDeTarefasDaFila(Escopos, new Dante.Worker.Jobs.JobRegistry(), espelho, new SinalDaFila(),
            NullLogger<ExecutorDeTarefasDaFila>.Instance, registroDeSessoes: () => sessoes, contas: contas);
        var retomada = Alvo(TipoDeExecucao.Tarefa) with { NumeroDaEtapa = 2 };
        Assert.Contains("vaga", (await Assert.ThrowsAsync<ContaIndisponivelException>(() =>
            tarefa.ExecutarAsync(retomada, Controle(retomada), CancellationToken.None))).Message);
        // Outra delegação também espera, antes de gravar o início (a espera não consome a duração máxima).
        await Assert.ThrowsAsync<ContaIndisponivelException>(() => delegacao.ExecutarAsync(Alvo(TipoDeExecucao.Delegada,
            idDaSubordinada), Controle(Alvo(TipoDeExecucao.Delegada, idDaSubordinada)), CancellationToken.None));
        Assert.Single(delegacoes.Chamadas, c => c.Metodo == nameof(IDelegacoesAppService.IniciarAsync));
        Assert.DoesNotContain(fila.Chamadas, c => c.Metodo == nameof(IFilaDeExecucoesAppService.IniciarEtapaAsync));
        Assert.Single(drivers.Created);

        await (await EntregaAsync()).EntregarAsync(Resultado, CancellationToken.None);
        driver.Emit(new TurnCompletedEvent(AgentTurnOutcome.Completed));
        await executando.WaitAsync(TimeSpan.FromSeconds(20));
        Assert.All(contas.Situacao(), c => Assert.Equal(0, c.SessoesAtivas));
        // Vaga livre: a retomada da tarefa abre a sessão dela.
        var segunda = tarefa.ExecutarAsync(retomada, Controle(retomada), CancellationToken.None);
        var daTarefa = await TurnoAsync(drivers.Created[0]);
        Assert.Equal(1, contas.Situacao().Single(c => c.Conta == AgentKind.Codex).SessoesAtivas);
        daTarefa.Emit(new TurnCompletedEvent(AgentTurnOutcome.Completed));
        await segunda.WaitAsync(TimeSpan.FromSeconds(20));
        Assert.All(contas.Situacao(), c => Assert.Equal(0, c.SessoesAtivas));
    }

    [Fact]
    public async Task EntregaGravadaNoTurnoDoLimiteFicaEAContaFechaAntesDeASessaoFechar()
    {
        var contas = Contas(vagas: 2);
        var delegacao = new ExecutorDeDelegacoesDaFila(Escopos, () => sessoes, NullLogger<ExecutorDeDelegacoesDaFila>.Instance,
            contas: contas);
        var alvo = Alvo(TipoDeExecucao.Delegada, idDaSubordinada);
        var executando = delegacao.ExecutarAsync(alvo, Controle(alvo), CancellationToken.None);
        var driver = await TurnoAsync();
        // Daqui em diante, a leitura do reset fica pendente.
        cotas.Prender(AgentKind.Codex);
        // O agente entrega pela ferramenta e, no mesmo turno, o provider recusa por limite.
        await (await EntregaAsync()).EntregarAsync(Resultado, CancellationToken.None);
        ContaIndisponivelException? noFechamento = null;
        driver.OnDispose = () => noFechamento = RecusaImediata(contas, AgentKind.Codex);
        driver.Emit(new TurnCompletedEvent(AgentTurnOutcome.Failed, ErroDeLimite));
        await executando.WaitAsync(TimeSpan.FromSeconds(20));

        // Durante o fechamento da sessão, com a leitura do reset ainda pendente, a conta já recusava.
        Assert.Contains("limite do provider", noFechamento?.Message);
        // Uma leitura na admissão e a do reset, ainda presa (espera o início dela antes de contar).
        await Eventually(async () => cotas.Leituras >= 2);
        Assert.Equal(2, cotas.Leituras);
        // A entrega gravada vale: nada a encerra como falha.
        Assert.Single(delegacoes.Chamadas, c => c.Metodo == nameof(IDelegacoesAppService.ConcluirAsync));
        Assert.DoesNotContain(delegacoes.Chamadas, c => c.Metodo is nameof(IDelegacoesAppService.FalharAsync)
            or nameof(IDelegacoesAppService.ExpirarAsync));
        Assert.All(contas.Situacao(), c => Assert.Equal(0, c.SessoesAtivas));
        await Recusa(contas, AgentKind.Codex);
        cotas.Uso[AgentKind.Codex] = 100;
        cotas.Liberar(AgentKind.Codex);
        await Eventually(async () => contas.Situacao().Single(c => c.Conta == AgentKind.Codex).SaturadaAte > DateTimeOffset.UtcNow.AddHours(1));
        await Recusa(contas, AgentKind.Codex);
    }

    [Fact]
    public async Task AberturaDaSessaoRecusadaPorLimiteFechaAConta()
    {
        var contas = Contas(vagas: 2);
        drivers.Configure = driver => driver.StartFailure = new AgentProtocolException(ErroDeLimite);
        var delegacao = new ExecutorDeDelegacoesDaFila(Escopos, () => sessoes, NullLogger<ExecutorDeDelegacoesDaFila>.Instance,
            contas: contas);
        var alvo = Alvo(TipoDeExecucao.Delegada, idDaSubordinada);
        await delegacao.ExecutarAsync(alvo, Controle(alvo), CancellationToken.None);
        Assert.Contains(delegacoes.Chamadas, c => c.Metodo == nameof(IDelegacoesAppService.FalharAsync));
        Assert.Contains("limite do provider", (await Recusa(contas, AgentKind.Codex)).Message);
        using (await contas.OcuparAsync(AgentKind.Claude, false, true, default)) { }
    }

    // Erro do provider dentro do turno (com TurnId, como o do Codex sem nova tentativa): a conta fecha na hora, antes do fim do
    // turno, e continua fechada mesmo que o fim chegue sem a mensagem.
    [Fact]
    public async Task ErroDeLimiteDentroDoTurnoFechaAContaAntesDoFimDoTurno()
    {
        // Vagas de sobra: a recusa vem do limite, não da falta de vaga.
        var contas = Contas(vagas: 8);
        var delegacao = new ExecutorDeDelegacoesDaFila(Escopos, () => sessoes, NullLogger<ExecutorDeDelegacoesDaFila>.Instance,
            contas: contas);
        var alvo = Alvo(TipoDeExecucao.Delegada, idDaSubordinada);
        var executando = delegacao.ExecutarAsync(alvo, Controle(alvo), CancellationToken.None);
        var driver = await TurnoAsync();
        cotas.Prender(AgentKind.Codex);
        // Um erro do provider que não é limite não fecha nada.
        driver.Emit(new ErrorEvent("stream disconnected"));
        driver.Emit(new ErrorEvent(ErroDeLimite));
        // Admissões concorrentes, enquanto o turno segue aberto e a leitura do reset está presa. A sincronização é pelo início
        // da leitura do reset (a da admissão e a do limite), que só começa depois de a conta marcar o limite como pendente:
        // nenhuma sondagem disputa antes disso, então nenhuma abre outra leitura de cota presa.
        await Eventually(async () => cotas.Leituras >= 2);
        Assert.Equal(2, cotas.Leituras);
        var concorrentes = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => Task.Run(() => RecusaImediata(contas, AgentKind.Codex))));
        Assert.All(concorrentes, r => Assert.Contains("limite do provider", r?.Message));
        Assert.False(executando.IsCompleted);
        Assert.Equal(1, contas.Situacao().Single(c => c.Conta == AgentKind.Codex).SessoesAtivas);

        // O fim do turno vem sem a mensagem: a conta segue fechada pelo mesmo registro (uma leitura de reset só).
        driver.Emit(new TurnCompletedEvent(AgentTurnOutcome.Failed));
        await executando.WaitAsync(TimeSpan.FromSeconds(20));
        Assert.Equal(2, cotas.Leituras);
        await Recusa(contas, AgentKind.Codex);
        cotas.Uso[AgentKind.Codex] = 100;
        cotas.Liberar(AgentKind.Codex);
        await Eventually(async () => contas.Situacao().Single(c => c.Conta == AgentKind.Codex).SaturadaAte > DateTimeOffset.UtcNow.AddHours(1));
    }

    // Recusa por RPC (429 no thread/start ou no turn/start): o registro entrega o texto do provider ao observador antes da
    // limpeza da sessão e antes de trocar o erro. Com o descarte do driver bloqueado, admissões concorrentes já são recusadas.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RecusaRpcPorLimiteFechaAContaAntesDoDescarteDaSessao(bool naAbertura)
    {
        // Vagas de sobra: a recusa vem do limite, não da falta de vaga.
        var contas = Contas(vagas: 8);
        var recusa = AgentProviderRefusal.Create($"O Codex recusou a solicitação: {ErroDeLimite}.", ErroDeLimite);
        using var descartando = new SemaphoreSlim(0);
        using var liberar = new ManualResetEventSlim();
        drivers.Configure = driver =>
        {
            if (naAbertura) driver.StartFailure = recusa;
            else driver.TurnFailure = recusa;
            driver.OnDispose = () =>
            {
                descartando.Release();
                Assert.True(liberar.Wait(TimeSpan.FromSeconds(30)));
            };
        };
        cotas.Prender(AgentKind.Codex);
        var delegacao = new ExecutorDeDelegacoesDaFila(Escopos, () => sessoes, NullLogger<ExecutorDeDelegacoesDaFila>.Instance,
            contas: contas);
        var alvo = Alvo(TipoDeExecucao.Delegada, idDaSubordinada);
        // A admissão lê a cota antes de prender: troca o portão numa operação só, então só essa leitura é solta e a seguinte (a do
        // reset) já encontra o portão novo, sem janela entre soltar e prender.
        var executando = Task.Run(() => delegacao.ExecutarAsync(alvo, Controle(alvo), CancellationToken.None));
        await Eventually(async () => cotas.Leituras >= 1);
        cotas.Trocar(AgentKind.Codex);
        Assert.True(await descartando.WaitAsync(TimeSpan.FromSeconds(20)));
        // A leitura do reset começou e está presa no portão novo.
        await Eventually(async () => cotas.Leituras >= 2);
        Assert.Equal((2, 1), (cotas.Leituras, cotas.Concluidas));
        // O descarte está parado e a leitura do reset também: a conta já recusa, inclusive em admissões simultâneas.
        var concorrentes = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => Task.Run(() => RecusaImediata(contas, AgentKind.Codex))));
        Assert.All(concorrentes, r => Assert.Contains("limite do provider", r?.Message));
        // Durante as admissões a leitura do reset continuou presa: nenhuma terminou além da admissão.
        Assert.Equal((2, 1), (cotas.Leituras, cotas.Concluidas));
        Assert.False(executando.IsCompleted);
        liberar.Set();
        await executando.WaitAsync(TimeSpan.FromSeconds(20));
        // O texto do limite chega a quem grava o desfecho, em vez do erro genérico.
        var falha = Assert.Single(delegacoes.Chamadas, c => c.Metodo == nameof(IDelegacoesAppService.FalharAsync));
        Assert.Contains("usage limit", (string)falha.Argumentos[2]!);
        await Recusa(contas, AgentKind.Codex);
    }

    // As admissões independentes da primeira etapa da tarefa e da síntese da coordenação também conferem a cota: com vaga livre
    // e cota no limiar, nada inicia a etapa nem abre sessão, e o trabalho volta à fila. A primeira tarefa continua disponível
    // neste processo para a nova tentativa, que roda quando a cota volta.
    [Fact]
    public async Task PrimeiraEtapaDaTarefaESinteseEsperamACotaComVagaLivre()
    {
        var contas = Contas(vagas: 4);
        cotas.Uso[AgentKind.Codex] = 99;
        var tarefa = new ExecutorDeTarefasDaFila(Escopos, new Dante.Worker.Jobs.JobRegistry(), espelho, new SinalDaFila(),
            NullLogger<ExecutorDeTarefasDaFila>.Instance, registroDeSessoes: () => sessoes, contas: contas);
        var plano = new PlanoDaTarefa("dev", versaoDaTarefa, JobExecutionContext.General(repositorio), "Pedido.", "Pedido.",
            AgentPermissionProfile.Plan, []);
        var criada = await tarefa.CriarAsync(plano, 1001, "contas:" + Guid.NewGuid().ToString("N"), CancellationToken.None);
        var numero = Assert.IsType<long>(criada.Numero);
        var rodadas = 0;
        tarefa.Liberar(numero, (_, _, _) =>
        {
            Interlocked.Increment(ref rodadas);
            return Task.CompletedTask;
        });
        var primeira = Alvo(TipoDeExecucao.Tarefa, execucaoDaTarefa.Id) with { NumeroDaExecucao = numero, IdEtapa = etapaDaTarefa.Id };
        var semCota = await Assert.ThrowsAsync<ContaIndisponivelException>(() =>
            tarefa.ExecutarAsync(primeira, Controle(primeira), CancellationToken.None));
        Assert.Contains("conta Codex", semCota.Message);

        var coordenacao = new ExecutorDeCoordenacoesDaFila(Escopos, () => sessoes,
            NullLogger<ExecutorDeCoordenacoesDaFila>.Instance, contas: contas);
        var sintese = Alvo(TipoDeExecucao.Coordenada) with { IdEtapa = etapaDaSintese };
        Assert.Contains("conta Codex", (await Assert.ThrowsAsync<ContaIndisponivelException>(() =>
            coordenacao.ExecutarAsync(sintese, Controle(sintese), CancellationToken.None))).Message);

        Assert.Equal(0, rodadas);
        Assert.DoesNotContain(fila.Chamadas, c => c.Metodo == nameof(IFilaDeExecucoesAppService.IniciarEtapaAsync));
        Assert.DoesNotContain(coordenacoes.Chamadas, c => c.Metodo == nameof(ICoordenacoesAppService.FalharSinteseAsync));
        Assert.Empty(drivers.Created);
        Assert.All(contas.Situacao(), c => Assert.Equal(0, c.SessoesAtivas));
        Assert.True(tarefa.PodeExecutar(primeira));

        // A cota volta: a mesma tarefa roda na nova tentativa.
        cotas.Uso[AgentKind.Codex] = 10;
        await tarefa.ExecutarAsync(primeira, Controle(primeira), CancellationToken.None);
        Assert.Equal(1, rodadas);
        Assert.All(contas.Situacao(), c => Assert.Equal(0, c.SessoesAtivas));
    }

    // ---- apoio ----

    private ControleDeContas Contas(int vagas) => new(new Dictionary<AgentKind, OpcoesDaConta>
    {
        [AgentKind.Claude] = new(vagas), [AgentKind.Codex] = new(vagas)
    }, cotas);

    private static Task<ContaIndisponivelException> Recusa(ControleDeContas contas, AgentKind conta) =>
        Assert.ThrowsAsync<ContaIndisponivelException>(() => contas.OcuparAsync(conta, false, true, default)
            .WaitAsync(TimeSpan.FromSeconds(10)));

    // A recusa por limite acontece antes de qualquer espera: a tarefa já sai concluída com o erro.
    private static ContaIndisponivelException? RecusaImediata(ControleDeContas contas, AgentKind conta)
    {
        var tentativa = contas.OcuparAsync(conta, false, true, default);
        if (tentativa.IsCompletedSuccessfully) tentativa.Result.Dispose();
        return tentativa.Exception?.InnerException as ContaIndisponivelException;
    }

    private static Task Eventually(Func<Task<bool>> condicao) => FilaDuravelPostgreSqlTests.Eventually(condicao);

    private async Task<FakeSessionDriver> TurnoAsync(FakeSessionDriver? ignorar = null)
    {
        FakeSessionDriver? achado = null;
        await Eventually(async () => (achado = drivers.Created.LastOrDefault(d => d != ignorar && d.Calls.Any(c => c.StartsWith("turn:"))))
            is not null);
        return achado!;
    }

    private async Task<EntregaPelaFerramenta> EntregaAsync()
    {
        await Eventually(async () => ferramentas.Ultima is not null);
        return ((CoordenacaoDaDelegacao)ferramentas.Ultima!.RegisteredAgent!.Coordenacao!).Entrega;
    }

    private ExecucaoSobPosse Controle(AlvoDoTrabalhoDto alvo) =>
        new(Escopos, new TrabalhoReivindicado(Guid.NewGuid(), TipoDeTrabalho.AvancarExecucao, alvo.IdExecucao, alvo.IdEtapa, null,
            "contas:" + Guid.NewGuid().ToString("N"), 1, 3, 4, DateTimeOffset.UtcNow.AddMinutes(5), "teste", Guid.NewGuid()), alvo,
            CancellationToken.None, () => Task.CompletedTask);

    private static AlvoDoTrabalhoDto Alvo(TipoDeExecucao tipo, Guid? idExecucao = null) =>
        new(idExecucao ?? Guid.NewGuid(), 7, "E7", tipo, EstadoDaExecucao.EmExecucao, "telegram", 1001, Guid.NewGuid(), 1,
            EstadoDaEtapa.Pendente, false, PoliticaDeRetomada.Automatica, 1);

    private AlvoDoTrabalhoDto Coordenada() => Alvo(TipoDeExecucao.Coordenada) with { IdEtapa = etapaDaCoordenacao };

    private static AgentSessionSnapshot Sessao() => new("S000001", AgentKind.Codex, 1001, JobExecutionContext.General("/tmp"),
        AgentPermissionProfile.Plan, AgentSessionState.Running, "T000001", 0, [], true, DateTimeOffset.UtcNow, null, null);

    private static VersaoDoAgenteDto Versao() => new()
    {
        Id = Guid.NewGuid(), Numero = 1,
        Configuracao = new ConfiguracaoDoAgente(AgentKind.Codex, AgentPermissionProfile.Plan, AgentPermissionProfile.Plan, false,
            capacidades: [CapacidadeDoAgente.Pesquisar], repositorios: ["*"]),
        HashDaConfiguracao = Hash
    };

    private string Contexto => System.Text.Json.JsonSerializer.Serialize(new { diretorio = repositorio });

    private object? Delegacoes(MethodInfo metodo, object?[] argumentos) => metodo.Name switch
    {
        nameof(IDelegacoesAppService.ConferirAsync) => Task.FromResult(new ConferenciaDaDelegacaoDto(new ExecucaoDelegadaDto(
            new DelegacaoDto(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), idDaSubordinada, "E8", "pesquisador",
                Guid.NewGuid(), "consulta.v1", EstadoDaDelegacao.Aceita, null, null, null, null, DateTimeOffset.UtcNow,
                DateTimeOffset.UtcNow, null, null),
            "E7", "telegram", 1001, Contexto, "Responda.", null, """{"pergunta":"?"}""", "{}", 30, Versao()), null)),
        nameof(IDelegacoesAppService.IniciarAsync) => Task.FromResult(DateTimeOffset.UtcNow.AddMinutes(30)),
        nameof(IDelegacoesAppService.ValidarResultadoAsync) => Task.FromResult<string?>(null),
        nameof(IDelegacoesAppService.ConcluirAsync) => Task.FromResult(new DesfechoDaDelegacaoDto(EstadoDaDelegacao.Respondida, null, true)),
        nameof(IDelegacoesAppService.FalharAsync) or nameof(IDelegacoesAppService.ExpirarAsync) =>
            Task.FromResult(new DesfechoDaDelegacaoDto(EstadoDaDelegacao.Falhou, (string)argumentos[2]!, true)),
        nameof(IDelegacoesAppService.ObterRetomadaAsync) => Task.FromResult<RetomadaDaOrigemDto?>(new RetomadaDaOrigemDto(
            Guid.NewGuid(), "E7", "telegram", 1001, Contexto, "Pedido.", "dev", Versao(), [])),
        _ => Padrao(metodo)
    };

    private object? Coordenacoes(MethodInfo metodo, object?[] argumentos) => metodo.Name switch
    {
        nameof(ICoordenacoesAppService.ObterAsync) => Task.FromResult<CoordenacaoDaExecucaoDto?>(new CoordenacaoDaExecucaoDto
        {
            IdExecucao = (Guid)argumentos[0]!,
            Etapas = [new EtapaDaCoordenacaoDto(etapaDaCoordenacao, 1, PassoDaCoordenacao.Planejamento, EstadoDaEtapa.Pendente, 1, 1, null,
                null, null, null, null),
                new EtapaDaCoordenacaoDto(etapaDaSintese, 2, PassoDaCoordenacao.Sintese, EstadoDaEtapa.Pendente, 1, 1, null,
                null, null, null, null)]
        }),
        // Sem cota, a síntese para antes de usar a trilha.
        nameof(ICoordenacoesAppService.ObterSinteseAsync) => Task.FromResult(new SinteseParaRedigirDto((Guid)argumentos[0]!, "E7",
            "telegram", 1001, Contexto, "Objetivo.", "grupo", 1, "coordenador", "coord", Versao(), null!, 0)),
        nameof(ICoordenacoesAppService.ConferirIntegridadeAsync) => Task.FromResult<string?>(null),
        nameof(ICoordenacoesAppService.ObterPlanejamentoAsync) => Task.FromResult(new PlanejamentoDaCoordenacaoDto(
            (Guid)argumentos[0]!, "E7", "telegram", 1001, Contexto, "Objetivo.", "grupo", 1, "coordenador", "coord", Versao(), [],
            3, 1, MotivoDoPlano.Inicial, null, [], null, 0)),
        _ => Padrao(metodo)
    };

    // Resposta neutra: Task concluída, ou Task<T> com o valor padrão.
    private static object? Padrao(MethodInfo metodo)
    {
        if (metodo.ReturnType == typeof(Task)) return Task.CompletedTask;
        if (!metodo.ReturnType.IsGenericType || metodo.ReturnType.GetGenericTypeDefinition() != typeof(Task<>))
            throw new NotSupportedException(metodo.Name);
        var tipo = metodo.ReturnType.GetGenericArguments()[0];
        return typeof(Task).GetMethod(nameof(Task.FromResult))!.MakeGenericMethod(tipo)
            .Invoke(null, [tipo.IsValueType ? Activator.CreateInstance(tipo) : null]);
    }

    // Guarda o pedido da sessão com o escopo de coordenação, para o teste entregar como a ferramenta faria.
    private sealed class FerramentasCapturadas : IAgentToolServers
    {
        public volatile SessionStartRequest? Ultima;

        public Task<IReadOnlyList<AgentToolServer>> ForAsync(long ownerUserId, AgentKind agent, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<AgentToolServer>>([]);

        public Task<IReadOnlyList<AgentToolServer>> ForSessionAsync(string sessionId, SessionStartRequest request,
            CancellationToken cancellationToken = default)
        {
            if (request.RegisteredAgent?.Coordenacao is CoordenacaoDaDelegacao) Ultima = request;
            return Task.FromResult<IReadOnlyList<AgentToolServer>>([]);
        }
    }

    // Leitura de cota por conta: a sessão em Uso (10% por padrão; 100% dá reset em 2 h). Prender segura as leituras da conta.
    private sealed class Cotas : IUsageQuotaReader
    {
        private readonly Dictionary<AgentKind, TaskCompletionSource> portoes = [];
        private int leituras;
        private int concluidas;

        public Dictionary<AgentKind, decimal> Uso { get; } = new() { [AgentKind.Claude] = 10, [AgentKind.Codex] = 10 };
        public int Leituras => Volatile.Read(ref leituras);
        // Leituras que passaram do portão e responderam.
        public int Concluidas => Volatile.Read(ref concluidas);

        public void Prender(AgentKind conta)
        {
            lock (portoes) portoes[conta] = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        public void Liberar(AgentKind conta)
        {
            lock (portoes)
                if (portoes.Remove(conta, out var portao)) portao.TrySetResult();
        }

        // Solta as leituras presas no portão atual e prende as próximas, sob o mesmo lock que as leituras usam para capturar o
        // portão: nenhuma leitura começa entre soltar e prender.
        public void Trocar(AgentKind conta)
        {
            lock (portoes)
            {
                if (portoes.Remove(conta, out var portao)) portao.TrySetResult();
                portoes[conta] = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            }
        }

        public void LiberarTodas()
        {
            foreach (var conta in Enum.GetValues<AgentKind>()) Liberar(conta);
        }

        // A leitura captura o portão e só então conta, sob o mesmo lock: quem vê Leituras chegar a n sabe que a leitura n já está
        // presa ao portão vigente. Liberar solta exatamente as leituras já contadas, e o Prender seguinte só vale para as próximas.
        public async Task<UsageReport> ReadAsync(AgentKind agent, CancellationToken cancellationToken = default)
        {
            Task espera;
            lock (portoes)
            {
                espera = portoes.TryGetValue(agent, out var portao) ? portao.Task : Task.CompletedTask;
                Interlocked.Increment(ref leituras);
            }
            await espera.WaitAsync(cancellationToken);
            Interlocked.Increment(ref concluidas);
            var agora = DateTimeOffset.UtcNow;
            return new UsageReport(agent, agora, QuotaMetric.Of(new(Uso[agent], agora.AddHours(2), TimeSpan.FromHours(5))),
                QuotaMetric.Of(new(5, agora.AddDays(3), TimeSpan.FromDays(7))), []);
        }
    }
}
