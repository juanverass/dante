using Dante.Application.Agentes;
using Dante.Application.Comum;
using Dante.Application.Contextos;
using Dante.Application.Demandas;
using Dante.Application.Execucoes;
using Dante.Domain.Agentes;
using Dante.Domain.Demandas;
using Dante.Domain.Execucoes;
using Dante.Infrastructure.Contextos;
using Dante.Infrastructure.Data.Orquestracao;
using Dante.Worker.Execucoes;
using Dante.Worker.Jobs;
using Dante.Worker.Sessions;
using Dante.Worker.Telegram;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging.Abstractions;
using static Dante.Tests.FilaDuravelPostgreSqlTests;

namespace Dante.Tests;

// #406 (AD-108) ponta a ponta contra PostgreSQL descartável (DANTE_TEST_POSTGRES): a demanda vira execução Tarefa e trabalho
// numa transação, o ProcessadorDaFila real reivindica e o executor de Tarefa monta o pedido do banco, numa sessão reservada
// de leitura isolada (o projeto não tem repositório). Um segundo boot, sem nada em memória do primeiro, retoma a leitura
// interrompida e grava um só resultado. Sessões usam drivers falsos; nenhuma CLI real roda.
[Collection("FilaDuravel")]
public sealed class DemandaPelaFilaEndToEndTests
{
    private static readonly ProprietarioDaExecucao Dono = new("telegram", 123);
    private const string Entrega = "A, B e C.\n<<<CONCLUSAO\n1: ATENDIDO | três nomes\n2: ATENDIDO | fontes citadas\nCONCLUSAO>>>";

    [PostgreSqlFact]
    public async Task WorkerDerrubadoNoMeioDaLeituraRetomaNumBootNovoEConcluiComUmSoResultado()
    {
        await using var banco = await FilaAsync();
        await using var mundo = await Mundo.CriarAsync(banco);
        var primeiroBoot = await mundo.LigarAsync();

        var criada = await primeiroBoot.Executor.IniciarDemandaAsync(Dono, "D1", CancellationToken.None);
        Assert.Null(criada.Recusa);
        var codigo = criada.Codigo!;
        var primeiro = await mundo.DriverComTurnoAsync();
        // Sem repositório: sessão reservada em plan, de leitura isolada, com o pedido montado da demanda.
        Assert.Equal((AgentPermissionProfile.Plan, true), (primeiro.StartOptions!.Profile, primeiro.StartOptions.LeituraIsolada));
        Assert.Contains("1. Três nomes.", primeiro.TurnInputs.Single().Text);
        await PollAsync(async () => (await ExecucaoAsync(mundo.Provider, criada.Numero!.Value)).Etapas[0].Estado ==
                                    EstadoDaEtapa.EmExecucao);
        Assert.Equal(EstadoDaDemanda.EmExecucao, (await mundo.DemandaAsync()).Estado);

        // O Worker cai no meio do turno: o primeiro boot some com tudo que tinha em memória.
        await primeiroBoot.DesligarAsync();
        Assert.True(primeiro.Disposed);
        primeiro.Emit(new MessageCompletedEvent("m1", Entrega));
        primeiro.Emit(new TurnCompletedEvent(AgentTurnOutcome.Completed));

        // Religado: outro executor, sem o pedido em memória, monta o pedido do banco e abre uma sessão nova.
        await using var segundoBoot = await mundo.LigarAsync();
        var segundo = await mundo.DriverComTurnoAsync(ignorar: primeiro);
        segundo.Emit(new MessageCompletedEvent("m1", Entrega));
        segundo.Emit(new TurnCompletedEvent(AgentTurnOutcome.Completed));

        await PollAsync(async () => (await mundo.DemandaAsync()).Estado == EstadoDaDemanda.Concluida);
        var final = await ExecucaoAsync(mundo.Provider, criada.Numero!.Value);
        Assert.Equal((EstadoDaExecucao.Concluida, 2), (final.Estado, final.Etapas[0].Tentativa));
        Assert.Equal(1L, await Escalar(banco, $"SELECT count(*) FROM {OrquestracaoDbContext.Schema}.eventos " +
            $"WHERE tipo = {(int)TipoDeEventoDeOrquestracao.ResultadoDaDemandaRegistrado}"));
        await using var escopo = mundo.Provider.CreateAsyncScope();
        var resultado = await escopo.ServiceProvider.GetRequiredService<IExecucaoDeDemandasAppService>()
            .ObterResultadoAsync(Dono, "D1");
        Assert.Equal(("A, B e C.", codigo, true), (resultado!.Resultado, resultado.CodigoDaExecucao,
            resultado.TodosOsCriteriosAtendidos));
        Assert.Equal(2, mundo.Drivers.Created.Count);
    }

    [PostgreSqlFact]
    public async Task CancelarADemandaEncerraASessaoEGravaAutorEMotivo()
    {
        await using var banco = await FilaAsync();
        await using var mundo = await Mundo.CriarAsync(banco);
        await using var boot = await mundo.LigarAsync();
        var criada = await boot.Executor.IniciarDemandaAsync(Dono, "D1", CancellationToken.None);
        var driver = await mundo.DriverComTurnoAsync();
        await PollAsync(async () => (await ExecucaoAsync(mundo.Provider, criada.Numero!.Value)).Estado ==
                                    EstadoDaExecucao.EmExecucao);

        DemandaDto cancelada;
        await using (var escopo = mundo.Provider.CreateAsyncScope())
            cancelada = await escopo.ServiceProvider.GetRequiredService<IDemandasAppService>()
                .CancelarAsync(Dono, "D1", "mudou o escopo");

        Assert.Equal((EstadoDaDemanda.Cancelada, "mudou o escopo"), (cancelada.Estado, cancelada.Motivo));
        await Eventually(() => driver.Disposed);
        await PollAsync(async () => (await ExecucaoAsync(mundo.Provider, criada.Numero!.Value)).Estado ==
                                    EstadoDaExecucao.Cancelada);
        Assert.Equal(1L, await Escalar(banco, $"SELECT count(*) FROM {OrquestracaoDbContext.Schema}.eventos " +
            $"WHERE tipo = {(int)TipoDeEventoDeOrquestracao.CancelamentoSolicitado} " +
            "AND dados->>'autor' = 'telegram:123' AND dados->>'motivo' = 'mudou o escopo'"));
        driver.Emit(new MessageCompletedEvent("m1", Entrega));
        driver.Emit(new TurnCompletedEvent(AgentTurnOutcome.Completed));
        Assert.Equal((EstadoDaDemanda.Cancelada, "mudou o escopo"), ((await mundo.DemandaAsync()).Estado,
            (await mundo.DemandaAsync()).Motivo));
        Assert.Equal(0L, await Escalar(banco, $"SELECT count(*) FROM {OrquestracaoDbContext.Schema}.eventos " +
            $"WHERE tipo = {(int)TipoDeEventoDeOrquestracao.ResultadoDaDemandaRegistrado}"));
        Assert.Single(mundo.Drivers.Created);
    }

    [PostgreSqlFact]
    public async Task AgenteDesativadoDepoisDoInicioNaoAbreProcessoEADemandaAguardaPessoa()
    {
        await using var banco = await FilaAsync();
        await using var mundo = await Mundo.CriarAsync(banco);
        await using var boot = await mundo.LigarAsync(processador: false);
        var criada = await boot.Executor.IniciarDemandaAsync(Dono, "D1", CancellationToken.None);
        Assert.Null(criada.Recusa);
        await using (var escopo = mundo.Provider.CreateAsyncScope())
            await escopo.ServiceProvider.GetRequiredService<ICadastroDeAgentesAppService>().DesativarAsync("pesquisador");
        // Desativado antes do início também é recusado antes de gravar.
        var outra = await boot.Executor.IniciarDemandaAsync(Dono, "D2", CancellationToken.None);
        Assert.NotNull(outra.Recusa);

        await boot.IniciarProcessadorAsync();
        await PollAsync(async () => (await ExecucaoAsync(mundo.Provider, criada.Numero!.Value)).Estado ==
                                    EstadoDaExecucao.Falhou);
        Assert.Empty(mundo.Drivers.Created);
        var demanda = await mundo.DemandaAsync();
        Assert.Equal(EstadoDaDemanda.AguardandoPessoa, demanda.Estado);
        Assert.Contains($"{criada.Codigo} falhou", demanda.Motivo);
        Assert.Equal(EstadoDaDemanda.Pronta, (await mundo.DemandaAsync("D2")).Estado);
    }

    [PostgreSqlFact]
    public async Task InicioRecusadoNaGravacaoNaoDeixaRestoParaAProximaGravacaoDoMesmoEscopo()
    {
        await using var banco = await FilaAsync();
        await using var mundo = await Mundo.CriarAsync(banco);
        await using var boot = await mundo.LigarAsync(processador: false);
        var primeira = await boot.Executor.IniciarDemandaAsync(Dono, "D1", CancellationToken.None);
        Assert.Null(primeira.Recusa);

        await using (var escopo = mundo.Provider.CreateAsyncScope())
        {
            var servicos = escopo.ServiceProvider;
            var execucoes = servicos.GetRequiredService<IExecucaoDeDemandasAppService>();
            var preparo = await execucoes.PrepararAsync(Dono, "D2");
            // O número já é da primeira tentativa: a gravação da execução, etapa, evento, trabalho e demanda é recusada.
            await Assert.ThrowsAsync<ConflitoDeConcorrenciaException>(() => execucoes.IniciarAsync(Dono, "D2",
                preparo.Versao.Id, primeira.Numero!.Value, JobExecutionContext.General(Path.GetTempPath())));
            // Outra gravação no mesmo escopo não leva nada da recusada.
            await servicos.GetRequiredService<IDemandasAppService>().CriarAsync(Dono, new NovaDemandaDto("pesquisa",
                "Outra", "Outra demanda.", TipoDeDestinatario.Agente, "pesquisador", OrigemDaDemanda.Pessoa, "d-3")
            {
                CriteriosDeAceite = ["Um item."]
            });
        }

        Assert.Equal(1L, await Escalar(banco, $"SELECT count(*) FROM {OrquestracaoDbContext.Schema}.execucoes"));
        Assert.Equal(1L, await Escalar(banco, $"SELECT count(*) FROM {OrquestracaoDbContext.Schema}.trabalhos_da_fila"));
        Assert.Equal(1L, await Escalar(banco, $"SELECT count(*) FROM {OrquestracaoDbContext.Schema}.eventos " +
            $"WHERE tipo = {(int)TipoDeEventoDeOrquestracao.ExecucaoCriada}"));
        Assert.Equal(EstadoDaDemanda.Pronta, (await mundo.DemandaAsync("D2")).Estado);
        Assert.Equal(EstadoDaDemanda.Rascunho, (await mundo.DemandaAsync("D3")).Estado);
    }

    [PostgreSqlFact]
    public async Task ResultadoNoLimiteDocumentadoPassaPeloBancoEVoltaInteiro()
    {
        await using var banco = await FilaAsync();
        await using var mundo = await Mundo.CriarAsync(banco);
        await using var boot = await mundo.LigarAsync();
        var criada = await boot.Executor.IniciarDemandaAsync(Dono, "D1", CancellationToken.None);
        var driver = await mundo.DriverComTurnoAsync();
        var pedaco = "\"\\\u0001ção😀 ";
        var resultado = string.Concat(Enumerable.Repeat(pedaco, ConclusaoDaDemanda.TamanhoMaximoDoResultado / pedaco.Length))
            .TrimEnd();
        var justificativa = new string('j', ConclusaoDaDemanda.TamanhoMaximoDaJustificativa - 2) + "ã\"";
        driver.Emit(new MessageCompletedEvent("m1",
            $"{resultado}\n<<<CONCLUSAO\n1: ATENDIDO | {justificativa}\n2: ATENDIDO | ok\nCONCLUSAO>>>"));
        driver.Emit(new TurnCompletedEvent(AgentTurnOutcome.Completed));

        await PollAsync(async () => (await mundo.DemandaAsync()).Estado == EstadoDaDemanda.Concluida);
        Assert.Equal(1L, await Escalar(banco, $"SELECT count(*) FROM {OrquestracaoDbContext.Schema}.eventos " +
            $"WHERE tipo = {(int)TipoDeEventoDeOrquestracao.ResultadoDaDemandaRegistrado}"));
        await using var escopo = mundo.Provider.CreateAsyncScope();
        var lido = await escopo.ServiceProvider.GetRequiredService<IExecucaoDeDemandasAppService>()
            .ObterResultadoAsync(Dono, "D1");
        Assert.Equal((resultado, criada.Codigo, true), (lido!.Resultado, lido.CodigoDaExecucao, lido.TodosOsCriteriosAtendidos));
        Assert.Equal([justificativa, "ok"], lido.Conclusoes!.Select(c => c.Justificativa));
    }

    // Rodada 2: com o rastreamento real do EF, a consulta das dependências não pode desanexar a demanda que o início grava.
    [PostgreSqlFact]
    public async Task DemandaComDependenciaConcluidaIniciaAtomicamenteEComPendenteContinuaRecusada()
    {
        await using var banco = await FilaAsync();
        await using var mundo = await Mundo.CriarAsync(banco);
        await using var boot = await mundo.LigarAsync();
        Assert.Null((await boot.Executor.IniciarDemandaAsync(Dono, "D1", CancellationToken.None)).Recusa);
        var driver = await mundo.DriverComTurnoAsync();
        driver.Emit(new MessageCompletedEvent("m1", Entrega));
        driver.Emit(new TurnCompletedEvent(AgentTurnOutcome.Completed));
        await PollAsync(async () => (await mundo.DemandaAsync()).Estado == EstadoDaDemanda.Concluida);
        await mundo.NovaDemandaAsync("d-3", "D1");
        await mundo.NovaDemandaAsync("d-4", "D2");

        var liberada = await boot.Executor.IniciarDemandaAsync(Dono, "D3", CancellationToken.None);
        var bloqueada = await boot.Executor.IniciarDemandaAsync(Dono, "D4", CancellationToken.None);

        Assert.Null(liberada.Recusa);
        Assert.Equal(EstadoDaDemanda.EmExecucao, (await mundo.DemandaAsync("D3")).Estado);
        var execucao = await ExecucaoAsync(mundo.Provider, liberada.Numero!.Value);
        Assert.Equal((TipoDeExecucao.Tarefa, 1), (execucao.Tipo, execucao.Etapas.Count));
        Assert.Contains("D2", bloqueada.Recusa);
        Assert.Equal(EstadoDaDemanda.Pronta, (await mundo.DemandaAsync("D4")).Estado);
        Assert.Equal(2L, await Escalar(banco, $"SELECT count(*) FROM {OrquestracaoDbContext.Schema}.execucoes"));
        Assert.Equal(2L, await Escalar(banco, $"SELECT count(*) FROM {OrquestracaoDbContext.Schema}.trabalhos_da_fila"));
        Assert.Equal(2L, await Escalar(banco, $"SELECT count(*) FROM {OrquestracaoDbContext.Schema}.eventos " +
            $"WHERE tipo = {(int)TipoDeEventoDeOrquestracao.ExecucaoCriada}"));
    }

    // Rodada 2: sem posse, o cancelamento da execução é direto e leva a demanda junto noutra gravação do mesmo escopo; a
    // demanda é relida e cancelada, sem exceção, com autor e motivo uma vez e nenhuma sessão.
    [PostgreSqlFact]
    public async Task CancelarAntesDaReivindicacaoCancelaDemandaEExecucaoSemAbrirSessao()
    {
        await using var banco = await FilaAsync();
        await using var mundo = await Mundo.CriarAsync(banco);
        await using var boot = await mundo.LigarAsync(processador: false);
        var criada = await boot.Executor.IniciarDemandaAsync(Dono, "D1", CancellationToken.None);
        Assert.Null(criada.Recusa);

        DemandaDto cancelada;
        await using (var escopo = mundo.Provider.CreateAsyncScope())
            cancelada = await escopo.ServiceProvider.GetRequiredService<IDemandasAppService>()
                .CancelarAsync(Dono, "D1", "mudou o escopo");

        Assert.Equal((EstadoDaDemanda.Cancelada, "mudou o escopo"), (cancelada.Estado, cancelada.Motivo));
        var lida = await mundo.DemandaAsync();
        Assert.Equal((EstadoDaDemanda.Cancelada, "mudou o escopo"), (lida.Estado, lida.Motivo));
        Assert.Equal(EstadoDaExecucao.Cancelada, (await ExecucaoAsync(mundo.Provider, criada.Numero!.Value)).Estado);
        Assert.Equal(1L, await Escalar(banco, $"SELECT count(*) FROM {OrquestracaoDbContext.Schema}.eventos " +
            $"WHERE tipo = {(int)TipoDeEventoDeOrquestracao.CancelamentoSolicitado}"));
        Assert.Equal(1L, await Escalar(banco, $"SELECT count(*) FROM {OrquestracaoDbContext.Schema}.eventos " +
            $"WHERE tipo = {(int)TipoDeEventoDeOrquestracao.CancelamentoSolicitado} " +
            "AND dados->>'autor' = 'telegram:123' AND dados->>'motivo' = 'mudou o escopo'"));
        await boot.IniciarProcessadorAsync();
        await Task.Delay(300);
        Assert.Empty(mundo.Drivers.Created);
        Assert.Equal(EstadoDaDemanda.Cancelada, (await mundo.DemandaAsync()).Estado);
    }

    // Rodada 2: a recusa antes da gravação (número inválido, contexto acima do limite) acontece depois de a demanda rastreada
    // já ter mudado em memória; outra gravação do mesmo escopo não leva a transição nem inclusão parcial.
    [PostgreSqlTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RecusaAntesDaGravacaoNaoDeixaTransicaoParaOutraGravacaoDoMesmoEscopo(bool contextoGrande)
    {
        await using var banco = await FilaAsync();
        await using var mundo = await Mundo.CriarAsync(banco);

        await using (var escopo = mundo.Provider.CreateAsyncScope())
        {
            var servicos = escopo.ServiceProvider;
            var execucoes = servicos.GetRequiredService<IExecucaoDeDemandasAppService>();
            var preparo = await execucoes.PrepararAsync(Dono, "D1");
            var contexto = JobExecutionContext.General(contextoGrande
                ? "/" + new string('a', Execucao.TamanhoMaximoDoContexto + 1) : Path.GetTempPath());
            await Assert.ThrowsAnyAsync<ArgumentException>(() => execucoes.IniciarAsync(Dono, "D1", preparo.Versao.Id,
                contextoGrande ? 1 : 0, contexto));
            await servicos.GetRequiredService<IDemandasAppService>().CriarAsync(Dono, new NovaDemandaDto("pesquisa",
                "Outra", "Outra demanda.", TipoDeDestinatario.Agente, "pesquisador", OrigemDaDemanda.Pessoa, "d-3")
            {
                CriteriosDeAceite = ["Um item."]
            });
        }

        Assert.Equal(EstadoDaDemanda.Pronta, (await mundo.DemandaAsync("D1")).Estado);
        Assert.Equal(EstadoDaDemanda.Rascunho, (await mundo.DemandaAsync("D3")).Estado);
        Assert.Equal(0L, await Escalar(banco, $"SELECT count(*) FROM {OrquestracaoDbContext.Schema}.execucoes"));
        Assert.Equal(0L, await Escalar(banco, $"SELECT count(*) FROM {OrquestracaoDbContext.Schema}.trabalhos_da_fila"));
        Assert.Equal(0L, await Escalar(banco, $"SELECT count(*) FROM {OrquestracaoDbContext.Schema}.etapas_da_execucao"));
        Assert.Equal(0L, await Escalar(banco, $"SELECT count(*) FROM {OrquestracaoDbContext.Schema}.eventos " +
            $"WHERE tipo = {(int)TipoDeEventoDeOrquestracao.ExecucaoCriada}"));
    }

    // Rodada 3: o corte do objetivo da execução no limite não parte um par substituto (emoji na posição 2.000). O início
    // grava no PostgreSQL e o pedido ao agente leva o objetivo integral da demanda.
    [PostgreSqlFact]
    public async Task ObjetivoComParSubstitutoNoLimiteIniciaEOPedidoLevaOObjetivoIntegral()
    {
        await using var banco = await FilaAsync();
        await using var mundo = await Mundo.CriarAsync(banco);
        var objetivo = new string('a', Execucao.TamanhoMaximoDoObjetivo - 1) + "\uD83D\uDE00 e mais um pouco.";
        await using (var escopo = mundo.Provider.CreateAsyncScope())
            await escopo.ServiceProvider.GetRequiredService<IDemandasAppService>().CriarAsync(Dono, new NovaDemandaDto(
                "pesquisa", "Longa", objetivo, TipoDeDestinatario.Agente, "pesquisador", OrigemDaDemanda.Pessoa, "d-3")
            {
                CriteriosDeAceite = ["Um item."],
                Pronta = true
            });
        await using var boot = await mundo.LigarAsync();

        var criada = await boot.Executor.IniciarDemandaAsync(Dono, "D3", CancellationToken.None);

        Assert.Null(criada.Recusa);
        Assert.Equal(EstadoDaDemanda.EmExecucao, (await mundo.DemandaAsync("D3")).Estado);
        Assert.Equal(1L, await Escalar(banco, $"SELECT count(*) FROM {OrquestracaoDbContext.Schema}.execucoes " +
            $"WHERE objetivo = '{new string('a', Execucao.TamanhoMaximoDoObjetivo - 1)}'"));
        FakeSessionDriver? driver = null;
        await Eventually(() => (driver = mundo.Drivers.Created.FirstOrDefault(d =>
            d.Calls.Any(chamada => chamada.StartsWith("turn:Demanda D3.", StringComparison.Ordinal)))) is not null);
        Assert.Contains(objetivo, driver!.TurnInputs.Single().Text);
    }

    // Rodada 3: o motivo do cancelamento direto (antes da reivindicação) é cortado em 200 sem partir um par substituto, e um
    // substituto solto vindo de fora vira o caractere de substituição; nada chega inválido ao PostgreSQL. Autor e motivo
    // ficam gravados uma vez; a demanda guarda o motivo inteiro.
    [PostgreSqlTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CancelarAntesDaReivindicacaoComSubstitutoNoMotivoGravaAutorEMotivo(bool parNoLimite)
    {
        await using var banco = await FilaAsync();
        await using var mundo = await Mundo.CriarAsync(banco);
        await using var boot = await mundo.LigarAsync(processador: false);
        var criada = await boot.Executor.IniciarDemandaAsync(Dono, "D1", CancellationToken.None);
        Assert.Null(criada.Recusa);
        var prefixo = new string('x', PedidoDeCancelamento.TamanhoMaximoDoMotivo - 1);
        var motivo = parNoLimite ? prefixo + "\uD83D\uDE00 fim" : "solto \uD83D aqui";
        var naDemanda = parNoLimite ? motivo : "solto \uFFFD aqui";
        var noEvento = parNoLimite ? prefixo : naDemanda;

        DemandaDto cancelada;
        await using (var escopo = mundo.Provider.CreateAsyncScope())
            cancelada = await escopo.ServiceProvider.GetRequiredService<IDemandasAppService>()
                .CancelarAsync(Dono, "D1", motivo);

        Assert.Equal((EstadoDaDemanda.Cancelada, naDemanda), (cancelada.Estado, cancelada.Motivo));
        var lida = await mundo.DemandaAsync();
        Assert.Equal((EstadoDaDemanda.Cancelada, naDemanda), (lida.Estado, lida.Motivo));
        var execucao = await ExecucaoAsync(mundo.Provider, criada.Numero!.Value);
        Assert.Equal(EstadoDaExecucao.Cancelada, execucao.Estado);
        Assert.Equal(1L, await Escalar(banco, $"SELECT count(*) FROM {OrquestracaoDbContext.Schema}.execucoes " +
            $"WHERE motivo = 'Cancelada pelo dono: {noEvento}'"));
        Assert.Equal(1L, await Escalar(banco, $"SELECT count(*) FROM {OrquestracaoDbContext.Schema}.eventos " +
            $"WHERE tipo = {(int)TipoDeEventoDeOrquestracao.CancelamentoSolicitado}"));
        Assert.Equal(1L, await Escalar(banco, $"SELECT count(*) FROM {OrquestracaoDbContext.Schema}.eventos " +
            $"WHERE tipo = {(int)TipoDeEventoDeOrquestracao.CancelamentoSolicitado} " +
            $"AND dados->>'autor' = 'telegram:123' AND dados->>'motivo' = '{noEvento}'"));
        Assert.Empty(mundo.Drivers.Created);
    }

    private static Task PollAsync(Func<Task<bool>> condicao) => FilaDuravelPostgreSqlTests.Eventually(condicao);

    private static async Task Eventually(Func<bool> condicao)
    {
        for (var i = 0; i < 600 && !condicao(); i++) await Task.Delay(25);
        Assert.True(condicao(), "A condição esperada não ocorreu a tempo.");
    }

    // Banco, cadastro e demandas reais; cada boot tem o seu registro de sessões, executor e processador, como um processo
    // novo do Worker.
    private sealed class Mundo : IAsyncDisposable
    {
        private readonly string raiz = Path.Combine(Path.GetTempPath(), "dante-demanda-" + Guid.NewGuid().ToString("N"));

        public ServiceProvider Provider { get; private set; } = null!;
        public FakeSessionDriverFactory Drivers { get; } = new();
        public TarefaPelaFilaEndToEndTests.BotDeTeste Api { get; } = new();

        public static async Task<Mundo> CriarAsync(Banco banco)
        {
            var mundo = new Mundo();
            mundo.Provider = FilaDuravelPostgreSqlTests.Provider(banco.ConnectionString, configurar: services =>
            {
                services.Replace(ServiceDescriptor.Singleton<IAgentModelCatalog>(new CatalogoDeModelosFixo()));
                services.Replace(ServiceDescriptor.Singleton<IWorkspaceGeral>(
                    new GeneralWorkspace(Path.Combine(mundo.raiz, "geral"))));
                services.Replace(ServiceDescriptor.Singleton<ICatalogoDeRepositorios>(
                    new RepositoryRegistry(Path.Combine(mundo.raiz, "config", "repositories.json"))));
            });
            await using var escopo = mundo.Provider.CreateAsyncScope();
            var s = escopo.ServiceProvider;
            await s.GetRequiredService<ICadastroDeAgentesAppService>().CriarAsync(new NovoAgenteDto("pesquisador",
                new ConfiguracaoDoAgenteDto
                {
                    Driver = AgentKind.Claude, Modelo = "opus", Capacidades = [CapacidadeDoAgente.Pesquisar]
                }, 123));
            await s.GetRequiredService<IProjetosOperacionaisAppService>().CriarAsync(Dono,
                new NovoProjetoOperacionalDto("pesquisa", "Pesquisa de mercado") { Agentes = ["pesquisador"] });
            foreach (var chave in new[] { "d-1", "d-2" })
                await s.GetRequiredService<IDemandasAppService>().CriarAsync(Dono, new NovaDemandaDto("pesquisa",
                    "Concorrentes", "Liste três concorrentes.", TipoDeDestinatario.Agente, "pesquisador",
                    OrigemDaDemanda.Pessoa, chave)
                {
                    CriteriosDeAceite = ["Três nomes.", "Uma fonte por nome."],
                    Pronta = true
                });
            return mundo;
        }

        public async Task<Boot> LigarAsync(bool processador = true)
        {
            var boot = new Boot(this);
            if (processador) await boot.IniciarProcessadorAsync();
            return boot;
        }

        public async Task<DemandaDto> DemandaAsync(string codigo = "D1")
        {
            await using var escopo = Provider.CreateAsyncScope();
            return (await escopo.ServiceProvider.GetRequiredService<IDemandasAppService>().ObterAsync(Dono, codigo))!;
        }

        public async Task NovaDemandaAsync(string chave, string dependeDe)
        {
            await using var escopo = Provider.CreateAsyncScope();
            await escopo.ServiceProvider.GetRequiredService<IDemandasAppService>().CriarAsync(Dono, new NovaDemandaDto(
                "pesquisa", "Seguinte", "Continue a pesquisa.", TipoDeDestinatario.Agente, "pesquisador",
                OrigemDaDemanda.Pessoa, chave)
            {
                CriteriosDeAceite = ["Um item."],
                Dependencias = [dependeDe],
                Pronta = true
            });
        }

        public async Task<FakeSessionDriver> DriverComTurnoAsync(FakeSessionDriver? ignorar = null)
        {
            FakeSessionDriver? achado = null;
            await Eventually(() => (achado = Drivers.Created.FirstOrDefault(d => d != ignorar &&
                d.Calls.Any(chamada => chamada.StartsWith("turn:Demanda D1.", StringComparison.Ordinal)))) is not null);
            return achado!;
        }

        public async ValueTask DisposeAsync()
        {
            await Provider.DisposeAsync();
            if (Directory.Exists(raiz)) Directory.Delete(raiz, true);
        }
    }

    private sealed class Boot : IAsyncDisposable
    {
        private readonly Mundo mundo;
        private readonly SinalDaFila sinal = new();
        private readonly IdentidadeDoProcessador identidade = Processador();
        private readonly EspelhoDoLedger espelho;
        private readonly SessionRegistry sessoes;
        private ProcessadorDaFila? processador;
        private bool desligado;

        public Boot(Mundo mundo)
        {
            this.mundo = mundo;
            var escopos = mundo.Provider.GetRequiredService<IServiceScopeFactory>();
            espelho = new EspelhoDoLedger(escopos, NullLogger<EspelhoDoLedger>.Instance);
            sessoes = new SessionRegistry(mundo.Drivers, NullLogger<SessionRegistry>.Instance,
                new TelegramDeliveryService(mundo.Api, NullLogger<TelegramDeliveryService>.Instance), ledger: espelho);
            Executor = new ExecutorDeTarefasDaFila(escopos, new JobRegistry(espelho), espelho, sinal,
                NullLogger<ExecutorDeTarefasDaFila>.Instance, mundo.Api, identidade, registroDeSessoes: () => sessoes);
        }

        public ExecutorDeTarefasDaFila Executor { get; }

        public async Task IniciarProcessadorAsync()
        {
            processador = new ProcessadorDaFila(mundo.Provider.GetRequiredService<IServiceScopeFactory>(), identidade,
                Rapidas, sinal, [Executor], new MetricasDaFila(), NullLogger<ProcessadorDaFila>.Instance);
            await processador.StartAsync(CancellationToken.None);
        }

        public async Task DesligarAsync()
        {
            if (desligado) return;
            desligado = true;
            if (processador is not null) await processador.StopAsync(CancellationToken.None);
            await sessoes.DisposeAsync();
            await espelho.DisposeAsync();
        }

        public async ValueTask DisposeAsync() => await DesligarAsync();
    }
}
