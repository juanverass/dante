using Dante.Domain.Execucoes;
using static Dante.Tests.FilaDuravelPostgreSqlTests;

namespace Dante.Tests;

// #464 (AD-147) na operação permanente (AD-154): a ordem única convive com a fila no GitHub, as tentativas, o freio e o disco.
public sealed partial class RoteiroPelaFilaEndToEndTests
{
    [PostgreSqlFact]
    public async Task NaOperacaoARetomadaDisputaPelaPrioridadeESemDiscoNadaVolta()
    {
        await using var banco = await FilaAsync();
        await using var e = await EsteiraDeTeste.CriarAsync(banco);
        e.Politica(labelPorIssue: false);
        Pronta(e, 7).Labels.Add("prioridade:media");
        var operacao = await OperarAsync(e);
        await EncerrarNoPrazoAsync(e);
        await e.AteAsync(async () => (await e.IssuesAsync(operacao.Id)).Single().Estado == EstadoDaIssueDaEsteira.Encerrada);
        Pronta(e, 8).Labels.Add("prioridade:alta");
        e.Limites = new(RetomadasDeEscrita: 1);

        var nova = await e.ServicoAsync(s => s.EscolherAsync(operacao.Id));
        Assert.Equal((8, false, 1, "próxima: #8 (prioridade:alta)"), (nova.Issue, nova.Reaberta, nova.Tentativa, nova.Motivo));

        e.GitHub.Issues[7].Labels.Add("prioridade:alta");
        e.Espaco.Cheio = true;
        Assert.Null((await e.ServicoAsync(s => s.EscolherAsync(operacao.Id))).Issue);
        Assert.Equal(EstadoDaIssueDaEsteira.Encerrada, (await e.IssuesAsync(operacao.Id)).Single().Estado);
        e.Espaco.Cheio = false;
        var retomada = await e.ServicoAsync(s => s.EscolherAsync(operacao.Id));
        Assert.Equal((7, true), (retomada.Issue, retomada.Reaberta));
    }

    // Encerrada por fim de sessão, devolvida pelo dono e assumida de novo: a vez antiga continua recuperável e a Issue está em
    // status:in-progress, mas reabri-la poria duas execuções na mesma Issue.
    [PostgreSqlFact]
    public async Task VezAntigaNaoReabreComOutraVezDaMesmaIssueEmAndamento()
    {
        await using var banco = await FilaAsync();
        await using var e = await EsteiraDeTeste.CriarAsync(banco);
        e.Politica(labelPorIssue: false);
        Pronta(e, 7);
        var operacao = await OperarAsync(e, demandas: 2, sessoes: 2);
        var antiga = Path.GetFileName(await EncerrarNoPrazoAsync(e));
        await e.AteAsync(async () => (await e.IssuesAsync(operacao.Id)).Single().Estado == EstadoDaIssueDaEsteira.Encerrada);
        Reaplicar(e.GitHub.Issues[7]);
        await e.AteAsync(() => e.Implementando().Length == 1);
        Assert.Contains("status:in-progress", e.GitHub.Issues[7].Labels);

        e.Limites = new(RetomadasDeEscrita: 1);
        Assert.Null((await e.ServicoAsync(s => s.EscolherAsync(operacao.Id))).Issue);
        Assert.Contains("já recomeçou", (await Assert.ThrowsAsync<InvalidOperationException>(() =>
            e.ServicoAsync(s => s.RetomarAsync(DonoDaEsteira, antiga)))).Message);
        Assert.Equal("3,0", await TextoDoBancoAsync(banco, "SELECT string_agg(estado::text, ',' ORDER BY tentativa) FROM orquestracao.issues_da_esteira"));
    }

    [PostgreSqlFact]
    public async Task FreioDaOperacaoSeguraIssueNovaENaoARetomada()
    {
        await using var banco = await FilaAsync();
        await using var e = await EsteiraDeTeste.CriarAsync(banco);
        e.Politica(labelPorIssue: false);
        Pronta(e, 7).Labels.Add("prioridade:media");
        var operacao = await OperarAsync(e);
        await EncerrarNoPrazoAsync(e);
        await e.AteAsync(async () => (await e.IssuesAsync(operacao.Id)).Single().Estado == EstadoDaIssueDaEsteira.Encerrada);
        await EntregarNoBancoAsync(e, banco, operacao.Id, 4);
        await SemTriggersAsync(banco, "UPDATE orquestracao.issues_da_esteira SET estado = 3 WHERE issue >= 1000");
        Pronta(e, 8).Labels.Add("prioridade:alta");

        var freada = await e.ServicoAsync(s => s.EscolherAsync(operacao.Id));
        Assert.Null(freada.Issue);
        Assert.Contains("uma tentativa por hora", freada.Motivo);
        e.Limites = new(RetomadasDeEscrita: 1);
        var retomada = await e.ServicoAsync(s => s.EscolherAsync(operacao.Id));
        Assert.Equal((7, true), (retomada.Issue, retomada.Reaberta));
    }
}
