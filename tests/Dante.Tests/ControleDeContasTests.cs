using Dante.Application.Agentes;
using Dante.Application.Execucoes;
using Dante.Application.Uso;
using Dante.Domain.Agentes;
using Dante.Infrastructure.Agentes.Sandbox;
using Dante.Worker;
using Microsoft.Extensions.Configuration;
using static Dante.Tests.FilaDuravelPostgreSqlTests;

namespace Dante.Tests;

// #369 (AD-96): vagas, cota e credencial por conta, compartilhadas por todas as execuções. Sem CLI, rede ou banco.
public sealed class ControleDeContasTests
{
    private static readonly DateTimeOffset Inicio = new(2026, 12, 17, 12, 0, 0, TimeSpan.Zero);
    private readonly RelogioManual relogio = new(Inicio);
    private readonly Cotas cotas;

    public ControleDeContasTests() => cotas = new Cotas(relogio);

    [Fact]
    public async Task VagasSaoDaContaEVoltamNoDescarte()
    {
        var contas = Contas(claude: 2);
        var primeira = await contas.OcuparAsync(AgentKind.Claude, true, true, default);
        using var segunda = await contas.OcuparAsync(AgentKind.Claude, true, true, default);
        var cheia = await Recusa(contas, AgentKind.Claude);
        Assert.Contains("vaga", cheia.Message);
        Assert.Equal(Inicio + ControleDeContas.EsperaPorVaga, cheia.DisponivelEm);
        // A outra conta não é afetada, e descartar duas vezes libera uma vaga só.
        using var revisor = await contas.OcuparAsync(AgentKind.Codex, false, true, default);
        primeira.Dispose();
        primeira.Dispose();
        using var terceira = await contas.OcuparAsync(AgentKind.Claude, true, true, default);
        Assert.Equal(2, contas.Situacao().Single(c => c.Conta == AgentKind.Claude).SessoesAtivas);
        await Recusa(contas, AgentKind.Claude);
    }

    [Fact]
    public async Task CotaNoLimiarOuDesconhecidaNaoComecaEDevolveAVaga()
    {
        var contas = Contas();
        cotas.Sessao[AgentKind.Codex] = 95;
        var saturada = await Recusa(contas, AgentKind.Codex);
        // Reset em 2 h, mas a espera é limitada para reconsultar antes.
        Assert.Equal(Inicio + ControleDeContas.EsperaMaxima, saturada.DisponivelEm);
        cotas.Sessao[AgentKind.Codex] = null;
        relogio.Avancar(TimeSpan.FromMinutes(1));
        Assert.Equal(relogio.GetUtcNow() + ControleDeContas.Reconsulta, (await Recusa(contas, AgentKind.Codex)).DisponivelEm);
        Assert.All(contas.Situacao(), c => Assert.Equal(0, c.SessoesAtivas));
        // Com continuidade na execução, quem lê a cota é ela.
        using var vaga = await contas.OcuparAsync(AgentKind.Codex, true, conferirCota: false, default);
    }

    [Fact]
    public async Task LimiteRealSaturaAContaParaTodasMesmoComLeituraDizendoOContrario()
    {
        var contas = Contas();
        Assert.Equal(Inicio + ControleDeContas.EsperaSemReset, await contas.RegistrarLimiteAsync(AgentKind.Codex, default));
        Assert.Contains("limite do provider", (await Recusa(contas, AgentKind.Codex)).Message);
        using (await contas.OcuparAsync(AgentKind.Claude, true, true, default)) { }
        relogio.Avancar(ControleDeContas.EsperaSemReset);
        using (await contas.OcuparAsync(AgentKind.Codex, false, true, default)) { }
    }

    [Fact]
    public async Task LeituraDeCotaEhCompartilhadaPorPoucoTempoEFalhaNaoEhGuardada()
    {
        var leitor = new LeitorDeCotaCompartilhado(cotas, relogio);
        var leituras = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => leitor.ReadAsync(AgentKind.Claude)));
        Assert.Single(leituras.Distinct());
        Assert.Equal(1, cotas.Leituras);
        leitor.Esquecer(AgentKind.Claude);
        await leitor.ReadAsync(AgentKind.Claude);
        relogio.Avancar(LeitorDeCotaCompartilhado.ValidadePadrao);
        cotas.Sessao[AgentKind.Claude] = null;
        await Assert.ThrowsAsync<UsageQueryException>(() => leitor.ReadAsync(AgentKind.Claude));
        cotas.Sessao[AgentKind.Claude] = 10;
        await leitor.ReadAsync(AgentKind.Claude);
        Assert.Equal(4, cotas.Leituras);
    }

    [Fact]
    public async Task CredencialPertoDoVencimentoEsperaARenovacaoDoHost()
    {
        var credencial = new Credencial { VenceEm = Inicio.AddMinutes(40) };
        var contas = Contas(credencial: credencial);
        var longe = await Recusa(contas, AgentKind.Claude);
        Assert.Equal(Inicio.AddMinutes(40) - ControleDeContas.JanelaDeRenovacao, longe.DisponivelEm);
        // A revisão não recebe credencial do host: não espera por ela.
        using (await contas.OcuparAsync(AgentKind.Claude, escrita: false, true, default)) { }
        // Na janela de renovação, a leitura de cota usa a CLI do host, que renova o login.
        relogio.Avancar(TimeSpan.FromMinutes(37));
        cotas.AoLer = () => credencial.VenceEm = null;
        using (await contas.OcuparAsync(AgentKind.Claude, true, conferirCota: false, default)) { }
        credencial.VenceEm = relogio.GetUtcNow().AddMinutes(-1);
        cotas.AoLer = null;
        Assert.Equal(relogio.GetUtcNow() + ControleDeContas.Reconsulta, (await Recusa(contas, AgentKind.Claude)).DisponivelEm);
    }

    [Fact]
    public async Task CredencialCurtaEhRenovadaNoHostAntesDeDespacharASessao()
    {
        // AD-141: 40 min de validade não cobrem a sessão; o host renova antes, sem esperar a janela da CLI.
        var credencial = new Credencial { VenceEm = Inicio.AddMinutes(40), AoRenovar = c => { c.VenceEm = null; return true; } };
        var contas = Contas(credencial: credencial);
        using (await contas.OcuparAsync(AgentKind.Claude, true, conferirCota: false, default)) { }
        Assert.Equal(1, credencial.Renovacoes);
        Assert.Equal(0, cotas.Leituras);
        // Credencial válida não renova de novo.
        using (await contas.OcuparAsync(AgentKind.Claude, true, conferirCota: false, default)) { }
        Assert.Equal(1, credencial.Renovacoes);
    }

    [Fact]
    public async Task RenovacoesConcorrentesDaMesmaContaSaoSerializadasEUmaSoTrocaORefreshToken()
    {
        var liberar = new TaskCompletionSource();
        var credencial = new Credencial { VenceEm = Inicio.AddMinutes(10) };
        var emCurso = 0;
        var maximo = 0;
        credencial.AoRenovarAsync = async c =>
        {
            maximo = Math.Max(maximo, Interlocked.Increment(ref emCurso));
            await liberar.Task;
            c.VenceEm = null;
            Interlocked.Decrement(ref emCurso);
            return true;
        };
        var contas = Contas(claude: 4, credencial: credencial);
        var pedidos = Enumerable.Range(0, 4).Select(_ => contas.OcuparAsync(AgentKind.Claude, true, conferirCota: false, default)).ToArray();
        await Task.Delay(50);
        liberar.SetResult();
        foreach (var vaga in await Task.WhenAll(pedidos)) vaga.Dispose();
        Assert.Equal((1, 1), (credencial.Renovacoes, maximo));
    }

    [Fact]
    public async Task RenovacaoEsperaAsEscritasAtivasPorqueATrocaRevogaOTokenDelas()
    {
        var credencial = new Credencial { AoRenovar = c => { c.VenceEm = null; return true; } };
        var contas = Contas(claude: 3, credencial: credencial);
        var ativa = await contas.OcuparAsync(AgentKind.Claude, true, conferirCota: false, default);
        // A revisão não leva a credencial do host e não segura a renovação.
        using var revisao = await contas.OcuparAsync(AgentKind.Claude, escrita: false, conferirCota: false, default);
        credencial.VenceEm = Inicio.AddMinutes(20);
        var espera = await Recusa(contas, AgentKind.Claude);
        Assert.StartsWith(ControleDeContas.AguardandoRenovacao, espera.Message);
        Assert.Contains("1 sessão(ões) de escrita", espera.Message);
        Assert.Equal(Inicio + ControleDeContas.EsperaPorSessoesAtivas, espera.DisponivelEm);
        Assert.Equal(0, credencial.Renovacoes);
        // Escrita recusada não conta como ativa; terminada a ativa, a próxima renova e começa.
        ativa.Dispose();
        using (await contas.OcuparAsync(AgentKind.Claude, true, conferirCota: false, default)) { }
        Assert.Equal(1, credencial.Renovacoes);
    }

    [Fact]
    public async Task ConferenciaEReservaDaEscritaSaoAtomicasDianteDaRenovacao()
    {
        // O intervalo exato do TOCTOU: a primeira aquisição conferiu uma credencial que ainda serve e para antes de devolver a
        // resposta. A credencial cruza o limiar, e a segunda chega querendo renovar.
        using var conferiu = new SemaphoreSlim(0);
        using var seguir = new ManualResetEventSlim();
        var conferencias = 0;
        var credencial = new Credencial { AoRenovar = c => { c.VenceEm = null; return true; } };
        credencial.AposConferir = () =>
        {
            if (Interlocked.Increment(ref conferencias) != 1) return;
            conferiu.Release();
            Assert.True(seguir.Wait(TimeSpan.FromSeconds(30)));
        };
        var contas = Contas(claude: 2, credencial: credencial);
        var primeira = Task.Run(() => contas.OcuparAsync(AgentKind.Claude, true, conferirCota: false, default));
        Assert.True(await conferiu.WaitAsync(TimeSpan.FromSeconds(30)));
        credencial.VenceEm = Inicio.AddMinutes(20);
        // Sem cota a ler, a chamada roda até o semáforo da conta antes de devolver a tarefa.
        var segunda = contas.OcuparAsync(AgentKind.Claude, true, conferirCota: false, default);
        Assert.False(segunda.IsCompleted);
        Assert.Equal((1, 0), (Volatile.Read(ref conferencias), credencial.Renovacoes));
        seguir.Set();
        var escrita = await primeira;
        // A escrita reservada primeiro segura a renovação até o descarte.
        Assert.Contains("1 sessão(ões) de escrita", (await Assert.ThrowsAsync<ContaIndisponivelException>(() => segunda)).Message);
        Assert.Equal(0, credencial.Renovacoes);
        escrita.Dispose();
        using (await contas.OcuparAsync(AgentKind.Claude, true, conferirCota: false, default)) { }
        Assert.Equal(1, credencial.Renovacoes);
    }

    [Fact]
    public async Task NenhumaEscritaComecaDuranteARenovacaoMesmoComACredencialJaServindo()
    {
        var renovando = new TaskCompletionSource();
        var terminar = new TaskCompletionSource();
        var credencial = new Credencial { VenceEm = Inicio.AddMinutes(20) };
        credencial.AoRenovarAsync = async c =>
        {
            // O arquivo já tem o login novo, mas a troca ainda não terminou.
            c.VenceEm = null;
            renovando.SetResult();
            await terminar.Task;
            return true;
        };
        var contas = Contas(claude: 3, credencial: credencial);
        var primeira = contas.OcuparAsync(AgentKind.Claude, true, conferirCota: false, default);
        await renovando.Task;
        var segunda = contas.OcuparAsync(AgentKind.Claude, true, conferirCota: false, default);
        // Quem desiste da espera devolve a vaga e não fica contado como escrita.
        using var desistencia = new CancellationTokenSource();
        var cancelada = contas.OcuparAsync(AgentKind.Claude, true, conferirCota: false, desistencia.Token);
        await desistencia.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelada);
        Assert.False(primeira.IsCompleted);
        Assert.False(segunda.IsCompleted);
        terminar.SetResult();
        (await primeira).Dispose();
        (await segunda).Dispose();
        Assert.All(contas.Situacao(), c => Assert.Equal(0, c.SessoesAtivas));
        // Sem reserva esquecida: a próxima credencial curta volta a renovar.
        credencial.AoRenovarAsync = c => { c.VenceEm = null; return Task.FromResult(true); };
        credencial.VenceEm = Inicio.AddMinutes(20);
        using (await contas.OcuparAsync(AgentKind.Claude, true, conferirCota: false, default)) { }
        Assert.Equal(2, credencial.Renovacoes);
    }

    [Fact]
    public async Task RenovacaoCanceladaOuComErroNaoDeixaReservaNemTravaAConta()
    {
        var credencial = new Credencial { VenceEm = Inicio.AddMinutes(20) };
        var contas = Contas(credencial: credencial);
        foreach (Exception erro in new Exception[] { new OperationCanceledException(), new InvalidOperationException("falha") })
        {
            credencial.AoRenovarAsync = _ => Task.FromException<bool>(erro);
            Assert.Same(erro, await Record.ExceptionAsync(() => contas.OcuparAsync(AgentKind.Claude, true, conferirCota: false, default)));
            Assert.All(contas.Situacao(), c => Assert.Equal(0, c.SessoesAtivas));
        }
        credencial.AoRenovarAsync = c => { c.VenceEm = null; return Task.FromResult(true); };
        using (await contas.OcuparAsync(AgentKind.Claude, true, conferirCota: false, default)) { }
        Assert.Equal(3, credencial.Renovacoes);
    }

    [Fact]
    public async Task RenovacaoQueFalhaEsperaComMotivoDeCredencialSemRepetirATroca()
    {
        var credencial = new Credencial { VenceEm = Inicio.AddMinutes(30), AoRenovar = _ => false };
        var contas = Contas(credencial: credencial);
        var recusa = await Recusa(contas, AgentKind.Claude);
        Assert.StartsWith(ControleDeContas.AguardandoRenovacao, recusa.Message);
        Assert.Equal(Inicio + ControleDeContas.EsperaAposFalhaDaRenovacao, recusa.DisponivelEm);
        Assert.All(contas.Situacao(), c => Assert.Equal(0, c.SessoesAtivas));
        // Dentro da espera, ninguém troca o refresh token de novo; depois dela, tenta outra vez.
        relogio.Avancar(TimeSpan.FromMinutes(5));
        await Recusa(contas, AgentKind.Claude);
        Assert.Equal(1, credencial.Renovacoes);
        relogio.Avancar(ControleDeContas.EsperaAposFalhaDaRenovacao);
        credencial.AoRenovar = c => { c.VenceEm = null; return true; };
        using (await contas.OcuparAsync(AgentKind.Claude, true, true, default)) { }
        Assert.Equal(2, credencial.Renovacoes);
    }

    [Fact]
    public void CredencialDoSandboxInformaOVencimentoSemOToken()
    {
        if (!OperatingSystem.IsLinux()) return;
        var pasta = Directory.CreateTempSubdirectory("dante-conta-").FullName;
        try
        {
            var origem = Path.Combine(pasta, "credencial.json");
            File.WriteAllText(origem, "{\"claudeAiOauth\":{\"accessToken\":\"segredo-de-teste\",\"expiresAt\":" +
                Inicio.AddMinutes(30).ToUnixTimeMilliseconds() + "}}");
            var sandbox = new SandboxDeSo(new OpcoesSandboxDeSo
            {
                RaizDoEstado = "/tmp/dante-sb", HomeDoHost = pasta,
                Provedores = new Dictionary<AgentKind, PerfilDeSandboxDoProvedor>
                {
                    [AgentKind.Claude] = OpcoesSandboxDeSo.PerfilDoClaude(pasta) with { OrigemDaCredencial = origem }
                }
            }, new SemExecutavel(), relogio);
            var recusa = sandbox.Conferir(AgentKind.Claude)!;
            Assert.Equal(Inicio.AddMinutes(30), recusa.VenceEm);
            Assert.DoesNotContain("segredo-de-teste", recusa.Motivo);
            Assert.Null(sandbox.Conferir(AgentKind.Codex));
        }
        finally
        {
            Directory.Delete(pasta, true);
        }
    }

    [Fact]
    public void OpcoesDasContasSaoConservadorasERecusamValorInvalido()
    {
        var padrao = WorkerComposition.OpcoesDasContas(new ConfigurationBuilder().Build());
        Assert.All(padrao.Values, o => Assert.Equal(new OpcoesDaConta(1, 95), o));
        var lidas = WorkerComposition.OpcoesDasContas(Configuracao(("Orquestracao:Contas:Claude:SessoesSimultaneas", "4"),
            ("Orquestracao:Contas:Codex:LimiarPercentual", "90")));
        Assert.Equal((new OpcoesDaConta(4), new OpcoesDaConta(1, 90)), (lidas[AgentKind.Claude], lidas[AgentKind.Codex]));
        foreach (var (chave, valor) in new[] { ("Claude:SessoesSimultaneas", "0"), ("Claude:SessoesSimultaneas", "17"),
                     ("Codex:LimiarPercentual", "101"), ("claude:SessoesSimultaneas", "2"), ("Outro:SessoesSimultaneas", "2") })
            Assert.Throws<ArgumentException>(() => WorkerComposition.OpcoesDasContas(Configuracao(("Orquestracao:Contas:" + chave, valor))));
    }

    private ControleDeContas Contas(int claude = 1, int codex = 1, ICredencialDoAgente? credencial = null) =>
        new(new Dictionary<AgentKind, OpcoesDaConta> { [AgentKind.Claude] = new(claude), [AgentKind.Codex] = new(codex) }, cotas,
            credencial, relogio);

    private static Task<ContaIndisponivelException> Recusa(ControleDeContas contas, AgentKind conta) =>
        Assert.ThrowsAsync<ContaIndisponivelException>(() => contas.OcuparAsync(conta, true, true, default));

    private static IConfiguration Configuracao(params (string, string)[] valores) => new ConfigurationBuilder()
        .AddInMemoryCollection(valores.Select(v => KeyValuePair.Create<string, string?>(v.Item1, v.Item2))).Build();

    private sealed class Credencial : ICredencialDoAgente
    {
        private int renovacoes;
        public DateTimeOffset? VenceEm { get; set; }
        // Nulos: o host não renova (padrão da interface).
        public Func<Credencial, bool>? AoRenovar { get; set; }
        public Func<Credencial, Task<bool>>? AoRenovarAsync { get; set; }
        public int Renovacoes => renovacoes;

        // Roda depois de ler a credencial e antes de devolver a resposta.
        public Action? AposConferir { get; set; }

        public CredencialInsuficiente? Conferir(AgentKind agente)
        {
            var resposta = agente == AgentKind.Claude && VenceEm is { } em
                ? new CredencialInsuficiente("O access token vence em breve.", em) : null;
            AposConferir?.Invoke();
            return resposta;
        }

        public async Task<bool?> RenovarAsync(AgentKind agente, CancellationToken cancellationToken)
        {
            if (AoRenovar is null && AoRenovarAsync is null) return null;
            Interlocked.Increment(ref renovacoes);
            return AoRenovarAsync is not null ? await AoRenovarAsync(this) : AoRenovar!(this);
        }
    }

    private sealed class SemExecutavel : Dante.Infrastructure.Agentes.IAgentExecutableResolver
    {
        public string? Resolve(AgentKind agent) => null;
    }

    private sealed class Cotas(TimeProvider relogio) : IUsageQuotaReader
    {
        private int leituras;
        public Dictionary<AgentKind, decimal?> Sessao { get; } = new() { [AgentKind.Claude] = 10, [AgentKind.Codex] = 10 };
        public Action? AoLer { get; set; }
        public int Leituras => leituras;

        public async Task<UsageReport> ReadAsync(AgentKind agent, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref leituras);
            await Task.Yield();
            AoLer?.Invoke();
            var agora = relogio.GetUtcNow();
            return Sessao[agent] is { } uso
                ? new UsageReport(agent, agora, QuotaMetric.Of(new(uso, agora.AddHours(2), TimeSpan.FromHours(5))),
                    QuotaMetric.Of(new(5, agora.AddDays(3), TimeSpan.FromDays(7))), [])
                : throw new UsageQueryException(UsageQueryFailure.Timeout, "sem leitura");
        }
    }
}
