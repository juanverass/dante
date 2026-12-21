using Dante.Application.Execucoes;
using Dante.Domain.Agentes;
using Dante.Worker.Execucoes;

namespace Dante.Tests;

// #498 (AD-164): as vagas de um passo do roteiro ficam ocupadas só enquanto há sessão, e a segunda ocupação do mesmo passo segue as
// regras da admissão: o limite do projeto antes da conta, e nenhuma vaga presa quando uma das duas recusa. Sem banco nem CLI.
public sealed class VagasDoPassoTests
{
    private static ControleDeContas Contas(int sessoes = 1) => new(new Dictionary<AgentKind, OpcoesDaConta>
    {
        [AgentKind.Claude] = new(sessoes), [AgentKind.Codex] = new(sessoes)
    }, new CotasSempreLivres());

    private static int Ativas(ControleDeContas contas, AgentKind conta) => contas.Situacao().Single(c => c.Conta == conta).SessoesAtivas;

    [Fact]
    public async Task DevolverLiberaAContaEOProjetoParaOutroPassoEReocuparVoltaAContar()
    {
        var contas = Contas();
        var projetos = new SessoesPorProjeto();
        using var vagas = new VagasDoPasso(projetos, "@a", 1, contas, AgentKind.Claude, escrita: true, conferirCota: true);
        await vagas.OcuparAsync(CancellationToken.None);
        Assert.Equal((1, 1), (Ativas(contas, AgentKind.Claude), projetos.Ativas("@a")));

        var devolvida = contas.ProximaVagaDevolvida();
        vagas.Devolver();
        Assert.True(devolvida.IsCompleted);
        Assert.Equal((0, 0), (Ativas(contas, AgentKind.Claude), projetos.Ativas("@a")));
        // Outro passo do mesmo projeto e da mesma conta cabe enquanto este não tem sessão.
        using (var outro = new VagasDoPasso(projetos, "@a", 1, contas, AgentKind.Claude, escrita: true, conferirCota: true))
        {
            await outro.OcuparAsync(CancellationToken.None);
            var recusa = await Assert.ThrowsAsync<ContaIndisponivelException>(() => vagas.OcuparAsync(CancellationToken.None));
            Assert.Contains("o limite do projeto é 1", recusa.Message);
            Assert.False(vagas.Ocupadas);
        }

        await vagas.OcuparAsync(CancellationToken.None);
        Assert.True(vagas.Ocupadas);
        Assert.Equal((1, 1), (Ativas(contas, AgentKind.Claude), projetos.Ativas("@a")));
    }

    [Fact]
    public async Task ContaSemVagaNaoPrendeAVagaDoProjeto()
    {
        var contas = Contas();
        var projetos = new SessoesPorProjeto();
        using var deOutroProjeto = await contas.OcuparAsync(AgentKind.Codex, false, false, CancellationToken.None);
        using var vagas = new VagasDoPasso(projetos, "@a", 2, contas, AgentKind.Codex, escrita: true, conferirCota: false);

        var recusa = await Assert.ThrowsAsync<ContaIndisponivelException>(() => vagas.OcuparAsync(CancellationToken.None));
        Assert.Contains("vaga(s) da conta Codex estão ocupadas", recusa.Message);
        Assert.Equal(0, projetos.Ativas("@a"));
        Assert.False(vagas.Ocupadas);
    }

    [Fact]
    public async Task ContaSaturadaRecusaASegundaOcupacaoDoPasso()
    {
        var contas = Contas();
        using var vagas = new VagasDoPasso(new SessoesPorProjeto(), null, int.MaxValue, contas, AgentKind.Claude, escrita: true,
            conferirCota: false);
        await vagas.OcuparAsync(CancellationToken.None);
        vagas.Devolver();
        await contas.RegistrarLimiteAsync(AgentKind.Claude, CancellationToken.None);

        var recusa = await Assert.ThrowsAsync<ContaIndisponivelException>(() => vagas.OcuparAsync(CancellationToken.None));
        Assert.Contains("limite do provider", recusa.Message);
        Assert.Equal(0, Ativas(contas, AgentKind.Claude));
    }

    // A admissão recusada (por cota, credencial ou limite) devolve a vaga que contou, mas não houve capacidade nova: quem espera vaga não
    // acorda por ela, nem pela própria recusa nem pela de outro. A devolução de uma vaga que existia antes, sim.
    [Fact]
    public async Task AdmissaoRecusadaNaoAcordaQuemEsperaVagaEADevolucaoDeVerdadeAcorda()
    {
        var cotas = new CotasSempreLivres();
        var contas = new ControleDeContas(new Dictionary<AgentKind, OpcoesDaConta>
        {
            [AgentKind.Claude] = new(2), [AgentKind.Codex] = new(1)
        }, cotas);
        var ocupada = await contas.OcuparAsync(AgentKind.Claude, escrita: true, conferirCota: true, CancellationToken.None);
        var devolvida = contas.ProximaVagaDevolvida();

        cotas.Sessao = 99;
        var porCota = await Assert.ThrowsAsync<ContaIndisponivelException>(() =>
            contas.OcuparAsync(AgentKind.Claude, escrita: true, conferirCota: true, CancellationToken.None));
        Assert.False(porCota.PorFaltaDeVaga);
        await contas.RegistrarLimiteAsync(AgentKind.Codex, CancellationToken.None);
        var porLimite = await Assert.ThrowsAsync<ContaIndisponivelException>(() =>
            contas.OcuparAsync(AgentKind.Codex, escrita: false, conferirCota: false, CancellationToken.None));
        Assert.False(porLimite.PorFaltaDeVaga);
        Assert.False(devolvida.IsCompleted);
        Assert.Equal(1, Ativas(contas, AgentKind.Claude));

        ocupada.Dispose();
        Assert.True(devolvida.IsCompleted);
    }

    [Fact]
    public async Task RecusaPorCapacidadeDizQueUmaVagaDevolvidaAtende()
    {
        var contas = Contas();
        var projetos = new SessoesPorProjeto();
        using var vagas = new VagasDoPasso(projetos, "@a", 1, contas, AgentKind.Claude, escrita: true, conferirCota: true);
        await vagas.OcuparAsync(CancellationToken.None);

        using var outro = new VagasDoPasso(projetos, "@b", 1, contas, AgentKind.Claude, escrita: true, conferirCota: true);
        Assert.True((await Assert.ThrowsAsync<ContaIndisponivelException>(() => outro.OcuparAsync(CancellationToken.None))).PorFaltaDeVaga);
        using var doMesmoProjeto = new VagasDoPasso(projetos, "@a", 1, contas, AgentKind.Codex, escrita: true, conferirCota: true);
        Assert.True((await Assert.ThrowsAsync<ContaIndisponivelException>(() => doMesmoProjeto.OcuparAsync(CancellationToken.None)))
            .PorFaltaDeVaga);
    }

    // AD-154 na readmissão: o limite do projeto é o vigente, não o da primeira admissão. Reduzido de 2 para 1 com outra sessão do projeto
    // aberta, a segunda ocupação do passo espera; fora de vigor (nulo), o passo termina com o último limite; leitura que falha espera.
    [Fact]
    public async Task ReadmissaoUsaOLimiteVigenteDoProjeto()
    {
        var contas = Contas(sessoes: 4);
        var projetos = new SessoesPorProjeto();
        int? vigente = 2;
        var leituras = 0;
        Exception? falha = null;
        using var vagas = new VagasDoPasso(projetos, "@a", 2, contas, AgentKind.Claude, escrita: true, conferirCota: true,
            limiteVigente: _ =>
            {
                leituras++;
                return falha is null ? Task.FromResult(vigente) : Task.FromException<int?>(falha);
            });
        await vagas.OcuparAsync(CancellationToken.None);
        Assert.Equal(0, leituras);
        vagas.Devolver();
        using var outra = projetos.Ocupar("@a", 2);

        vigente = 1;
        var recusa = await Assert.ThrowsAsync<ContaIndisponivelException>(() => vagas.OcuparAsync(CancellationToken.None));
        Assert.Contains("o limite do projeto é 1", recusa.Message);
        Assert.True(recusa.PorFaltaDeVaga);
        Assert.Equal((1, 0), (projetos.Ativas("@a"), Ativas(contas, AgentKind.Claude)));

        falha = new InvalidOperationException("banco fora");
        recusa = await Assert.ThrowsAsync<ContaIndisponivelException>(() => vagas.OcuparAsync(CancellationToken.None));
        Assert.Contains("não pôde ser lido", recusa.Message);
        Assert.Equal(1, projetos.Ativas("@a"));

        // Pausada ou revogada: o último limite lido (1) continua valendo, sem voltar ao da primeira admissão.
        falha = null;
        vigente = null;
        await Assert.ThrowsAsync<ContaIndisponivelException>(() => vagas.OcuparAsync(CancellationToken.None));
        outra.Dispose();
        await vagas.OcuparAsync(CancellationToken.None);
        Assert.Equal((1, 1), (projetos.Ativas("@a"), Ativas(contas, AgentKind.Claude)));
        Assert.Equal(4, leituras);
    }

    private sealed class CotasSempreLivres : Dante.Application.Uso.IUsageQuotaReader
    {
        public decimal Sessao { get; set; } = 10;

        public Task<Dante.Application.Uso.UsageReport> ReadAsync(AgentKind agent, CancellationToken cancellationToken = default)
        {
            var agora = DateTimeOffset.UtcNow;
            return Task.FromResult(new Dante.Application.Uso.UsageReport(agent, agora,
                Dante.Application.Uso.QuotaMetric.Of(new(Sessao, agora.AddHours(2), TimeSpan.FromHours(5))),
                Dante.Application.Uso.QuotaMetric.Of(new(5, agora.AddDays(3), TimeSpan.FromDays(7))), []));
        }
    }
}
