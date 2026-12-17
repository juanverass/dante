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
        public DateTimeOffset? VenceEm { get; set; }
        public CredencialInsuficiente? Conferir(AgentKind agente) =>
            agente == AgentKind.Claude && VenceEm is { } em ? new("O access token vence em breve.", em) : null;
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
