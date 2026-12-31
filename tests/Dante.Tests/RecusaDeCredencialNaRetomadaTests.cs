using System.Reflection;
using System.Text.Json;
using Dante.Application.Agentes;
using Dante.Application.Execucoes;
using Dante.Application.Uso;
using Dante.Domain.Agentes;
using Dante.Domain.Execucoes;
using Dante.Worker.Execucoes;
using Dante.Worker.Jobs;
using Dante.Worker.Sessions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Dante.Tests;

// #511 (AD-168) na retomada da /tarefa depois das delegações, sem banco: o ExecutorDeTarefasDaFila real, com o controle de contas
// real, sessões reservadas com driver falso e casos de uso falsos. A sessão da própria tarefa recebe o 401 pelo driver e o fim do
// turno é genérico: a etapa volta à fila em espera da conta (sem concluir, sem falhar, sem contar tentativa), o motivo nomeia a
// sessão, e a retomada roda de novo sozinha na conferência, só a partir do ledger, sem nenhuma delegação nova.
public sealed class RecusaDeCredencialNaRetomadaTests : IAsyncDisposable
{
    private static readonly DateTimeOffset Inicio = new(2026, 12, 21, 12, 0, 0, TimeSpan.Zero);
    private const string Segredo = "sk-ant-oat01-SEGREDO-DA-RETOMADA-511";

    private readonly string diretorio = Directory.CreateTempSubdirectory("dante-retomada-511-").FullName;
    private readonly FilaDuravelPostgreSqlTests.RelogioManual relogio = new(Inicio);
    private readonly FakeSessionDriverFactory drivers = new();
    private readonly SessionRegistry sessoes;
    private readonly TarefaPelaFilaEndToEndTests.BotDeTeste bot = new();
    private readonly TarefaPelaFilaEndToEndTests.LogsDeTeste logs = new();

    public RecusaDeCredencialNaRetomadaTests() =>
        sessoes = new SessionRegistry(drivers, NullLogger<SessionRegistry>.Instance);

    public async ValueTask DisposeAsync()
    {
        await sessoes.DisposeAsync();
        Directory.Delete(diretorio, true);
    }

    [Fact]
    public async Task RecusaNoTurnoDaRetomadaEsperaSemConcluirERetomaSemRepetirAsDelegacoes()
    {
        var contas = new ControleDeContas(new Dictionary<AgentKind, OpcoesDaConta> { [AgentKind.Claude] = new() }, new CotaLivre(relogio),
            relogio: relogio);
        // A conclusão grava o estado pedido.
        var fila = Falso<IFilaDeExecucoesAppService>.Criar((m, a) => m.Name == nameof(IFilaDeExecucoesAppService.ConcluirEtapaAsync)
            ? Task.FromResult(((ResultadoDaEtapaDto)a[2]!).EstadoFinal) : Neutro(m));
        var delegacoes = Falso<IDelegacoesAppService>.Criar((m, _) => m.Name == nameof(IDelegacoesAppService.ObterRetomadaAsync)
            ? Task.FromResult<RetomadaDaOrigemDto?>(Retomada()) : throw new NotSupportedException(m.Name));
        var cadastro = Falso<ICadastroDeAgentesAppService>.Criar((m, _) => m.Name == nameof(ICadastroDeAgentesAppService.ResolverAsync)
            ? Task.FromResult(new ResolucaoDeAgenteDto { Handle = "pesquisador" }) : Neutro(m));
        await using var provider = new ServiceCollection().AddSingleton(fila.Servico).AddSingleton(delegacoes.Servico)
            .AddSingleton(cadastro.Servico).BuildServiceProvider();
        var escopos = provider.GetRequiredService<IServiceScopeFactory>();
        await using var espelho = new EspelhoDoLedger(escopos, NullLogger<EspelhoDoLedger>.Instance);
        var executor = new ExecutorDeTarefasDaFila(escopos, new JobRegistry(espelho), espelho, new SinalDaFila(),
            logs.Para<ExecutorDeTarefasDaFila>(), bot, registroDeSessoes: () => sessoes, contas: contas);
        var alvo = new AlvoDoTrabalhoDto(Guid.NewGuid(), 89, "E89", TipoDeExecucao.Tarefa, EstadoDaExecucao.Pendente, "telegram", 123,
            Guid.NewGuid(), 2, EstadoDaEtapa.Pronta, false, PoliticaDeRetomada.Automatica, 1);

        // 1. O turno da retomada recebe o 401 pelo driver e termina com "Execution error".
        var primeira = Controle(escopos, alvo);
        var execucao = executor.ExecutarAsync(alvo, primeira, CancellationToken.None);
        var retomada = await DriverAsync();
        retomada.StartOptions!.ProviderError!($"HTTP 401 Unauthorized ({Segredo})");
        retomada.Emit(new TurnCompletedEvent(AgentTurnOutcome.Failed, "Execution error"));
        var espera = await Assert.ThrowsAsync<ContaIndisponivelException>(() => execucao);
        Assert.StartsWith(ControleDeContas.AguardandoRenovacao, espera.Message);
        Assert.Contains("conta Claude na sessão ", espera.Message);
        Assert.DoesNotContain("em abertura", espera.Message);
        Assert.Equal(Inicio.AddMinutes(5), espera.DisponivelEm);
        Assert.DoesNotContain(Segredo, espera.Message);
        Assert.False(primeira.Concluida);
        Assert.False(primeira.Iniciada);
        Assert.Contains(fila.Chamadas, c => c.Metodo == nameof(IFilaDeExecucoesAppService.AguardarCredencialAsync) &&
                                            (Guid)c.Argumentos[1]! == alvo.IdEtapa && (string)c.Argumentos[2]! == espera.Message);
        Assert.DoesNotContain(fila.Chamadas, c => c.Metodo == nameof(IFilaDeExecucoesAppService.ConcluirEtapaAsync));
        var aviso = await bot.ProximaAsync();
        Assert.StartsWith("Tarefa E89 em espera (a retomada depois das delegações). " + espera.Message, aviso);
        Assert.DoesNotContain(Segredo, aviso);
        Assert.DoesNotContain("401", aviso);
        Assert.Contains(logs.Registros, r => r.Contains("Tarefa E89: credencial recusada pelo provider em a retomada"));
        Assert.DoesNotContain(logs.Registros, r => r.Contains(Segredo));

        // 2. Antes da conferência, a retomada espera sem abrir sessão nem gravar nada.
        var antes = Controle(escopos, alvo);
        Assert.Equal(espera.Message,
            (await Assert.ThrowsAsync<ContaIndisponivelException>(() => executor.ExecutarAsync(alvo, antes, CancellationToken.None))).Message);
        Assert.Single(drivers.Created);
        Assert.False(antes.Iniciada);

        // 3. Na conferência, a retomada roda de novo, só do ledger, e conclui; o turno concluído reabre a conta.
        relogio.Avancar(TimeSpan.FromMinutes(5));
        var segunda = Controle(escopos, alvo);
        execucao = executor.ExecutarAsync(alvo, segunda, CancellationToken.None);
        var outra = await DriverAsync(depoisDe: retomada);
        outra.Emit(new MessageCompletedEvent("m", "Resposta final"));
        outra.Emit(new TurnCompletedEvent(AgentTurnOutcome.Completed));
        await execucao;
        Assert.True(segunda.Concluida);
        Assert.StartsWith("Tarefa E89, retomada com 1 delegação(ões):\nResposta final", await bot.ProximaAsync());
        var concluida = Assert.Single(fila.Chamadas, c => c.Metodo == nameof(IFilaDeExecucoesAppService.ConcluirEtapaAsync));
        Assert.Equal(EstadoDaEtapa.Concluida, ((ResultadoDaEtapaDto)concluida.Argumentos[2]!).EstadoFinal);
        // Nenhuma delegação nova: só a leitura da retomada, uma por tentativa.
        Assert.All(delegacoes.Chamadas, c => Assert.Equal(nameof(IDelegacoesAppService.ObterRetomadaAsync), c.Metodo));
        Assert.Equal(2, drivers.Created.Count);
        (await contas.OcuparAsync(AgentKind.Claude, escrita: false, conferirCota: true, default)).Dispose();
    }

    // A demanda (#406) também é uma /tarefa: a mesma sessão recusada no turno devolve a etapa à fila em espera, sem a conclusão que
    // levaria a demanda a AguardandoPessoa.
    [Fact]
    public async Task RecusaNoTurnoDaDemandaEsperaSemConcluir()
    {
        var contas = new ControleDeContas(new Dictionary<AgentKind, OpcoesDaConta> { [AgentKind.Claude] = new() }, new CotaLivre(relogio),
            relogio: relogio);
        var fila = Falso<IFilaDeExecucoesAppService>.Criar((m, _) => Neutro(m));
        var demandas = Falso<Dante.Application.Demandas.IExecucaoDeDemandasAppService>.Criar((m, _) => m.Name == "ObterPedidoAsync"
            ? Task.FromResult(new Dante.Application.Demandas.PedidoDaDemandaDto
            {
                IdDemanda = Guid.NewGuid(), CodigoDaDemanda = "D7", Titulo = "Índice", Objetivo = "Investigar o índice",
                CriteriosDeAceite = ["Citar o arquivo."], Handle = "pesquisador",
                Versao = AgentesDominioTests.Versao(AgentesDominioTests.Configuracao(repositorios: ["@dante"])), IdDoUsuarioNoCanal = 123,
                Contexto = JsonSerializer.Serialize(new { modo = "Repository", alias = "@dante", diretorio, vinculados = Array.Empty<object>() })
            }) : throw new NotSupportedException(m.Name));
        var cadastro = Falso<ICadastroDeAgentesAppService>.Criar((m, _) => Neutro(m));
        await using var provider = new ServiceCollection().AddSingleton(fila.Servico).AddSingleton(demandas.Servico)
            .AddSingleton(cadastro.Servico).BuildServiceProvider();
        var escopos = provider.GetRequiredService<IServiceScopeFactory>();
        await using var espelho = new EspelhoDoLedger(escopos, NullLogger<EspelhoDoLedger>.Instance);
        var executor = new ExecutorDeTarefasDaFila(escopos, new JobRegistry(espelho), espelho, new SinalDaFila(),
            logs.Para<ExecutorDeTarefasDaFila>(), bot, registroDeSessoes: () => sessoes, contas: contas);
        var alvo = new AlvoDoTrabalhoDto(Guid.NewGuid(), 91, "E91", TipoDeExecucao.Tarefa, EstadoDaExecucao.Pendente, "telegram", 123,
            Guid.NewGuid(), 1, EstadoDaEtapa.Pronta, false, PoliticaDeRetomada.Automatica, 1, IdDemanda: Guid.NewGuid());

        var controle = Controle(escopos, alvo);
        var execucao = executor.ExecutarAsync(alvo, controle, CancellationToken.None);
        var driver = await DriverAsync(chamada: "turn:");
        driver.StartOptions!.ProviderError!($"authentication_failed ({Segredo})");
        driver.Emit(new TurnCompletedEvent(AgentTurnOutcome.Failed, "Execution error"));
        var espera = await Assert.ThrowsAsync<ContaIndisponivelException>(() => execucao);
        Assert.StartsWith(ControleDeContas.AguardandoRenovacao, espera.Message);
        Assert.DoesNotContain("em abertura", espera.Message);
        Assert.False(controle.Concluida);
        Assert.Contains(fila.Chamadas, c => c.Metodo == nameof(IFilaDeExecucoesAppService.AguardarCredencialAsync));
        Assert.DoesNotContain(fila.Chamadas, c => c.Metodo == nameof(IFilaDeExecucoesAppService.ConcluirEtapaAsync));
        Assert.StartsWith("Tarefa E91 em espera (a demanda D7). " + espera.Message, await bot.ProximaAsync());
        Assert.DoesNotContain(logs.Registros, r => r.Contains(Segredo));
    }

    // A recusa pode chegar já na abertura: o driver lança o 401 e o registro devolve a abertura recusada com a sessão criada. O motivo
    // nomeia essa sessão (não "em abertura"), na fila e no Telegram, tanto na retomada depois das delegações quanto na demanda.
    [Fact]
    public async Task RecusaNaAberturaDaRetomadaNomeiaASessaoDevolvidaPeloRegistro()
    {
        var contas = new ControleDeContas(new Dictionary<AgentKind, OpcoesDaConta> { [AgentKind.Claude] = new() }, new CotaLivre(relogio),
            relogio: relogio);
        var fila = Falso<IFilaDeExecucoesAppService>.Criar((m, _) => Neutro(m));
        var delegacoes = Falso<IDelegacoesAppService>.Criar((m, _) => m.Name == nameof(IDelegacoesAppService.ObterRetomadaAsync)
            ? Task.FromResult<RetomadaDaOrigemDto?>(Retomada()) : throw new NotSupportedException(m.Name));
        var cadastro = Falso<ICadastroDeAgentesAppService>.Criar((m, _) => m.Name == nameof(ICadastroDeAgentesAppService.ResolverAsync)
            ? Task.FromResult(new ResolucaoDeAgenteDto { Handle = "pesquisador" }) : Neutro(m));
        await using var provider = new ServiceCollection().AddSingleton(fila.Servico).AddSingleton(delegacoes.Servico)
            .AddSingleton(cadastro.Servico).BuildServiceProvider();
        var escopos = provider.GetRequiredService<IServiceScopeFactory>();
        await using var espelho = new EspelhoDoLedger(escopos, NullLogger<EspelhoDoLedger>.Instance);
        var executor = new ExecutorDeTarefasDaFila(escopos, new JobRegistry(espelho), espelho, new SinalDaFila(),
            logs.Para<ExecutorDeTarefasDaFila>(), bot, registroDeSessoes: () => sessoes, contas: contas);
        var alvo = new AlvoDoTrabalhoDto(Guid.NewGuid(), 89, "E89", TipoDeExecucao.Tarefa, EstadoDaExecucao.Pendente, "telegram", 123,
            Guid.NewGuid(), 2, EstadoDaEtapa.Pronta, false, PoliticaDeRetomada.Automatica, 1);
        drivers.Configure = d => d.StartFailure = new InvalidOperationException($"HTTP 401 Unauthorized ({Segredo})");

        var controle = Controle(escopos, alvo);
        var espera = await Assert.ThrowsAsync<ContaIndisponivelException>(() =>
            executor.ExecutarAsync(alvo, controle, CancellationToken.None));
        AssertSessaoDaAbertura(espera.Message);
        Assert.False(controle.Concluida);
        Assert.Contains(fila.Chamadas, c => c.Metodo == nameof(IFilaDeExecucoesAppService.AguardarCredencialAsync) &&
                                            (string)c.Argumentos[2]! == espera.Message);
        Assert.DoesNotContain(fila.Chamadas, c => c.Metodo == nameof(IFilaDeExecucoesAppService.ConcluirEtapaAsync));
        var aviso = await bot.ProximaAsync();
        Assert.StartsWith("Tarefa E89 em espera (a retomada depois das delegações). " + espera.Message, aviso);
        AssertSessaoDaAbertura(aviso);
        Assert.DoesNotContain(logs.Registros, r => r.Contains(Segredo));
    }

    [Fact]
    public async Task RecusaNaAberturaDaDemandaNomeiaASessaoDevolvidaPeloRegistro()
    {
        var contas = new ControleDeContas(new Dictionary<AgentKind, OpcoesDaConta> { [AgentKind.Claude] = new() }, new CotaLivre(relogio),
            relogio: relogio);
        var fila = Falso<IFilaDeExecucoesAppService>.Criar((m, _) => Neutro(m));
        var demandas = Falso<Dante.Application.Demandas.IExecucaoDeDemandasAppService>.Criar((m, _) => m.Name == "ObterPedidoAsync"
            ? Task.FromResult(new Dante.Application.Demandas.PedidoDaDemandaDto
            {
                IdDemanda = Guid.NewGuid(), CodigoDaDemanda = "D7", Titulo = "Índice", Objetivo = "Investigar o índice",
                CriteriosDeAceite = ["Citar o arquivo."], Handle = "pesquisador",
                Versao = AgentesDominioTests.Versao(AgentesDominioTests.Configuracao(repositorios: ["@dante"])), IdDoUsuarioNoCanal = 123,
                Contexto = JsonSerializer.Serialize(new { modo = "Repository", alias = "@dante", diretorio, vinculados = Array.Empty<object>() })
            }) : throw new NotSupportedException(m.Name));
        var cadastro = Falso<ICadastroDeAgentesAppService>.Criar((m, _) => Neutro(m));
        await using var provider = new ServiceCollection().AddSingleton(fila.Servico).AddSingleton(demandas.Servico)
            .AddSingleton(cadastro.Servico).BuildServiceProvider();
        var escopos = provider.GetRequiredService<IServiceScopeFactory>();
        await using var espelho = new EspelhoDoLedger(escopos, NullLogger<EspelhoDoLedger>.Instance);
        var executor = new ExecutorDeTarefasDaFila(escopos, new JobRegistry(espelho), espelho, new SinalDaFila(),
            logs.Para<ExecutorDeTarefasDaFila>(), bot, registroDeSessoes: () => sessoes, contas: contas);
        var alvo = new AlvoDoTrabalhoDto(Guid.NewGuid(), 91, "E91", TipoDeExecucao.Tarefa, EstadoDaExecucao.Pendente, "telegram", 123,
            Guid.NewGuid(), 1, EstadoDaEtapa.Pronta, false, PoliticaDeRetomada.Automatica, 1, IdDemanda: Guid.NewGuid());
        drivers.Configure = d => d.StartFailure = new InvalidOperationException($"authentication_failed ({Segredo})");

        var controle = Controle(escopos, alvo);
        var espera = await Assert.ThrowsAsync<ContaIndisponivelException>(() =>
            executor.ExecutarAsync(alvo, controle, CancellationToken.None));
        AssertSessaoDaAbertura(espera.Message);
        Assert.False(controle.Concluida);
        Assert.Contains(fila.Chamadas, c => c.Metodo == nameof(IFilaDeExecucoesAppService.AguardarCredencialAsync) &&
                                            (string)c.Argumentos[2]! == espera.Message);
        Assert.DoesNotContain(fila.Chamadas, c => c.Metodo == nameof(IFilaDeExecucoesAppService.ConcluirEtapaAsync));
        var aviso = await bot.ProximaAsync();
        Assert.StartsWith("Tarefa E91 em espera (a demanda D7). " + espera.Message, aviso);
        AssertSessaoDaAbertura(aviso);
        Assert.DoesNotContain(logs.Registros, r => r.Contains(Segredo));
    }

    // O motivo nomeia a sessão criada pelo registro na abertura recusada, sem o texto genérico nem trecho da credencial.
    internal static void AssertSessaoDaAbertura(string texto)
    {
        Assert.Matches(@"na sessão S\d+ em ", texto);
        Assert.DoesNotContain("em abertura", texto);
        Assert.DoesNotContain(Segredo, texto);
    }

    private async Task<FakeSessionDriver> DriverAsync(FakeSessionDriver? depoisDe = null, string chamada = "turn:Retomada da tarefa")
    {
        FakeSessionDriver? achado = null;
        await FilaDuravelPostgreSqlTests.Eventually(() => Task.FromResult((achado = drivers.Created.FirstOrDefault(d => d != depoisDe &&
            d.Calls.Any(c => c.StartsWith(chamada, StringComparison.Ordinal)))) is not null), TimeSpan.FromSeconds(20));
        return achado!;
    }

    private static ExecucaoSobPosse Controle(IServiceScopeFactory escopos, AlvoDoTrabalhoDto alvo) => new(escopos,
        new TrabalhoReivindicado(Guid.NewGuid(), TipoDeTrabalho.AvancarExecucao, alvo.IdExecucao, alvo.IdEtapa, null,
            "retomada:" + Guid.NewGuid().ToString("N"), 1, 5, 4, DateTimeOffset.UtcNow.AddMinutes(5), "teste", Guid.NewGuid()),
        alvo, CancellationToken.None, () => Task.CompletedTask);

    private RetomadaDaOrigemDto Retomada() => new(Guid.NewGuid(), "E89", "telegram", 123,
        JsonSerializer.Serialize(new { modo = "General", diretorio }), "Investigar o índice", "pesquisador",
        AgentesDominioTests.Versao(AgentesDominioTests.Configuracao()),
        [new DesfechoEntregueDto("E90", "revisor", "consulta.v1", EstadoDaDelegacao.Respondida, "{\"resposta\":\"ok\"}", null)]);

    private static object? Neutro(MethodInfo metodo)
    {
        if (metodo.ReturnType == typeof(Task)) return Task.CompletedTask;
        var tipo = metodo.ReturnType.GetGenericArguments()[0];
        return typeof(Task).GetMethod(nameof(Task.FromResult))!.MakeGenericMethod(tipo)
            .Invoke(null, [tipo.IsValueType ? Activator.CreateInstance(tipo) : null]);
    }

    // Cota disponível no relógio do teste.
    private sealed class CotaLivre(TimeProvider relogio) : IUsageQuotaReader
    {
        public Task<UsageReport> ReadAsync(AgentKind agent, CancellationToken cancellationToken = default)
        {
            var agora = relogio.GetUtcNow();
            return Task.FromResult(new UsageReport(agent, agora,
                QuotaMetric.Of(new QuotaWindow(10, agora.AddHours(2), TimeSpan.FromHours(5))),
                QuotaMetric.Of(new QuotaWindow(10, agora.AddDays(3), TimeSpan.FromDays(7))), []));
        }
    }
}
