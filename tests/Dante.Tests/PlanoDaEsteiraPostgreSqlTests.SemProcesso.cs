using System.Text.Json.Nodes;
using Dante.Application.Agentes;
using Dante.Application.IntegracaoDeCodigo;
using Dante.Domain.Agentes;
using Dante.Domain.Execucoes;

namespace Dante.Tests;

// #369 (E4.5): com o grupo resolvido, o plano lia a cota de quem implementaria e revisaria mesmo quando (a) ou (b) já
// impediam a execução da Issue, e a leitura real é o codex app-server lançado pela WebApi. Agora a cota só é lida
// quando (a) e (b) não bloqueiam. Estes cenários usam o UsageQuotaReader da composição (o mesmo da WebApi) sobre o
// lançador falso, que conta e recusa qualquer processo: bloqueado em (a) ou (b), nenhuma tentativa; elegível, a
// tentativa do app-server aparece (o controle positivo prova que o detector enxerga o lançamento). (c) e (d) continuam
// fail-closed (Indeterminado), o grupo continua lido do banco e as recusas de estrutura continuam visíveis.
public sealed partial class PlanoDaEsteiraPostgreSqlTests
{
    private const string CotaNaoLida = "cota não lida";

    // Os bloqueios de (b) vistos no laboratório (#370 via App, #239 sem a label) e os demais motivos da seleção.
    [PostgreSqlTheory]
    [InlineData("autorizada_via_app", nameof(MotivoDaExclusaoDaCandidata.AutorizacaoDelegadaPorApp))]
    [InlineData("sem_label_autorizada", nameof(MotivoDaExclusaoDaCandidata.LabelExigidaAusente))]
    [InlineData("autorizada_por_outro", nameof(MotivoDaExclusaoDaCandidata.NaoAutorizadaPorHumano))]
    [InlineData("epic", nameof(MotivoDaExclusaoDaCandidata.LabelBloqueante))]
    public async Task IssueBloqueadaEmBNaoLeCotaNemLancaProcessoComOGrupoAtivo(string caso, string motivo)
    {
        var issue = github.Issues[7] = new GitHubSimulado.IssueSimulada(7);
        switch (caso)
        {
            case "autorizada_via_app":
                issue.Eventos = new JsonArray(
                    GitHubSimulado.Evento(3, "labeled", "status:ready", GitHubSimulado.Autorizador, viaApp: true),
                    GitHubSimulado.Evento(4, "labeled", "esteira:autorizada", GitHubSimulado.Autorizador, viaApp: true));
                break;
            case "sem_label_autorizada": issue.Labels.Remove("esteira:autorizada"); break;
            case "autorizada_por_outro":
                issue.Eventos = new JsonArray(GitHubSimulado.Evento(3, "labeled", "status:ready", GitHubSimulado.Autorizador),
                    GitHubSimulado.Evento(4, "labeled", "esteira:autorizada", 4242));
                break;
            case "epic": issue.Labels.Add("type:epic"); break;
        }
        await using var banco = await FilaDuravelPostgreSqlTests.FilaAsync();
        await using var provider = Provider(banco, cotaReal: true);
        await GrupoAsync(provider, "eng", "dev=codex-dev");
        var retrato = await RetratoAsync(banco);

        var plano = await PlanejarAsync(provider, new("@app", "eng", 7));

        Assert.Equal(SituacaoDoPlanoDaEsteira.Bloqueado, plano.Situacao);
        Assert.Contains($"({motivo}", plano.Gate(GateDaEsteira.PoliticaEIssueAutorizada).Motivo);
        Assert.Equal(0, lancador.Chamadas);
        Assert.Empty(lancador.Pedidos);
        CotaNaoLidaEmCeD(plano, "(b)");
        // O grupo continua lido do banco (sem processo): identidade e agentes iguais aos de um plano elegível.
        Assert.Equal(("eng", 1), (plano.Grupo, plano.VersaoDoGrupo));
        Assert.Equal(["dev", "rev"], plano.Agentes.Select(a => a.Papel).Order(StringComparer.Ordinal));
        Assert.All(plano.Agentes, a => Assert.Equal(SituacaoDaCota.Indeterminada, a.Cota!.Situacao));
        await SemEfeitosAsync(banco, retrato);
    }

    // Sem Issue candidata nenhuma (seleção sem número) também é (b) bloqueado; sem a App, (a) não configurado.
    [PostgreSqlTheory]
    [InlineData("nenhuma_candidata", "(b)")]
    [InlineData("sem_app", "(a)")]
    public async Task SemCandidataOuSemAppNaoLeCotaNemLancaProcesso(string caso, string gate)
    {
        github.Issues[7] = new GitHubSimulado.IssueSimulada(7);
        await using var banco = await FilaDuravelPostgreSqlTests.FilaAsync();
        await using (var cadastro = Provider(banco))
            await GrupoAsync(cadastro, "eng", "dev=codex-dev");
        var retrato = await RetratoAsync(banco);
        if (caso == "nenhuma_candidata") github.Issues.Clear();
        await using var provider = Provider(banco, comApp: caso != "sem_app", cotaReal: true);

        var plano = await PlanejarAsync(provider, new("@app", "eng", caso == "sem_app" ? 7 : null));

        Assert.Equal(SituacaoDoPlanoDaEsteira.Bloqueado, plano.Situacao);
        Assert.True(plano.Gate(caso == "sem_app" ? GateDaEsteira.GitHubAppDeLeitura : GateDaEsteira.PoliticaEIssueAutorizada).Bloqueia);
        Assert.Equal(0, lancador.Chamadas);
        CotaNaoLidaEmCeD(plano, gate);
        await SemEfeitosAsync(banco, retrato);
    }

    // Controle positivo: a mesma composição com a Issue elegível tenta o codex app-server (aqui recusado pelo lançador
    // falso, então a cota é indeterminada e o plano segue bloqueado, fail-closed). Prova que a ausência acima é real.
    [PostgreSqlFact]
    public async Task IssueElegivelTentaACotaRealUmaVezPorDriver()
    {
        github.Issues[7] = new GitHubSimulado.IssueSimulada(7);
        await using var banco = await FilaDuravelPostgreSqlTests.FilaAsync();
        await using var provider = Provider(banco, cotaReal: true);
        await GrupoAsync(provider, "eng", "dev=codex-dev");
        var retrato = await RetratoAsync(banco);

        var plano = await PlanejarAsync(provider, new("@app", "eng", 7));

        Assert.Equal(SituacaoDoGateDaEsteira.Satisfeito, plano.Gate(GateDaEsteira.PoliticaEIssueAutorizada).Situacao);
        Assert.Equal(["Codex app-server --listen stdio://"], lancador.Pedidos);
        Assert.Equal(SituacaoDoPlanoDaEsteira.Bloqueado, plano.Situacao);
        foreach (var gate in new[] { GateDaEsteira.AgenteEscritor, GateDaEsteira.RevisorIndependente })
        {
            Assert.Equal(SituacaoDoGateDaEsteira.Indeterminado, plano.Gate(gate).Situacao);
            Assert.DoesNotContain(CotaNaoLida, plano.Gate(gate).Motivo);
        }
        await SemEfeitosAsync(banco, retrato, processos: 1);
    }

    // Com (b) bloqueado, a cota falsa também não é consultada; recusas que não dependem de cota continuam no plano
    // (aqui, o implementador Claude sem confinamento autorizado na continuidade), e os agentes do plano são os mesmos
    // com a cota lida ou não.
    [PostgreSqlFact]
    public async Task RecusaDeEstruturaContinuaVisivelSemLerCota()
    {
        var issue = github.Issues[7] = new GitHubSimulado.IssueSimulada(7);
        await using var banco = await FilaDuravelPostgreSqlTests.FilaAsync();
        await using (var autorizado = Provider(banco, ClaudeAutorizado))
            await GrupoAsync(autorizado, "dupla", "impl-codex=codex-dev", "impl-claude=claude-dev",
                continuidade: ["impl-claude", "impl-codex"], implementar: "impl-codex");
        var retrato = await RetratoAsync(banco);
        await using var provider = Provider(banco, ConfinamentoDeEscrita.Padrao);

        issue.Labels.Remove("esteira:autorizada");
        var bloqueado = await PlanejarAsync(provider, new("@app", "dupla", 7));

        Assert.Equal(0, cotas.Leituras);
        Assert.Equal(0, lancador.Chamadas);
        Assert.Contains(ConfinamentoDeEscrita.RecusaDoClaude, bloqueado.Agentes.Single(a => a.Papel == "impl-claude").Recusa);
        CotaNaoLidaEmCeD(bloqueado, "(b)");

        // Mesma Issue elegível de novo: agora a cota é lida (uma por driver), e só a cota muda no plano.
        issue.Labels.Add("esteira:autorizada");
        var elegivel = await PlanejarAsync(provider, new("@app", "dupla", 7));
        Assert.Equal(2, cotas.Leituras);
        Assert.Equal(SituacaoDoGateDaEsteira.Satisfeito, elegivel.Gate(GateDaEsteira.AgenteEscritor).Situacao);
        Assert.Equal(bloqueado.Agentes.Select(a => (a.Papel, a.Handle, a.HashDaVersao, a.Recusa)),
            elegivel.Agentes.Select(a => (a.Papel, a.Handle, a.HashDaVersao, a.Recusa)));
        Assert.Equal(0, lancador.Chamadas);
        await SemEfeitosAsync(banco, retrato);
    }

    private static void CotaNaoLidaEmCeD(PlanoDaEsteiraDto plano, string gate)
    {
        foreach (var g in new[] { GateDaEsteira.AgenteEscritor, GateDaEsteira.RevisorIndependente })
        {
            // Fail-closed: nunca Satisfeito nem Pendente sem cota lida.
            Assert.Equal(SituacaoDoGateDaEsteira.Indeterminado, plano.Gate(g).Situacao);
            Assert.True(plano.Gate(g).Bloqueia);
            Assert.Contains($"{CotaNaoLida}, porque o gate {gate} já impede a execução", plano.Gate(g).Motivo);
            Assert.Contains("nenhum processo de agente foi iniciado", plano.Gate(g).Motivo);
        }
        Assert.Null(plano.Implementador);
        Assert.Null(plano.Revisor);
    }
}
