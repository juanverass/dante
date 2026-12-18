using System.Net;
using Dante.Application.Execucoes;
using Dante.Application.IntegracaoDeCi;
using Dante.Domain.Execucoes;
using Dante.Infrastructure.IntegracaoDeCodigo;
using Dante.Worker.Sessions;
using Npgsql;
using static Dante.Tests.FilaDuravelPostgreSqlTests;

namespace Dante.Tests;

// #454 (AD-144) de ponta a ponta: efeito incerto conferido no provedor e Issue encerrada por fim de sessão de volta ao andamento.
public sealed partial class RoteiroPelaFilaEndToEndTests
{
    // O caso da E12 do piloto.
    [PostgreSqlFact]
    public async Task PublicacaoIncertaConfirmadaNoProvedorSegueAteAPrSemOutroPush()
    {
        await using var banco = await FilaAsync();
        await using var e = await EsteiraDeTeste.CriarAsync(banco);
        e.Issue(7, "Única");
        var autorizacao = await e.AutorizarAsync();
        await e.EscreverAsync("turn:Tarefa do grupo", "a\n");
        // A leitura antes do push, todas as releituras e a primeira conferência da esteira não mostram a branch.
        e.GitHub.Falhar("GET", $"{GitHubSimulado.Repo}/git/ref/heads/dante/", HttpStatusCode.NotFound,
            vezes: 3 + MutacoesDeCodigoGitHub.EsperasDaReleitura.Length);
        await e.RevisarAsync("aprovado", "ok");
        await e.AteAsync(() => e.GitHub.Prs.Count == 1);

        string Publicacoes(EstadoDaAprovacaoDeAcao estado) => "SELECT count(*) FROM orquestracao.aprovacoes_de_acao WHERE " +
            $"acao = '{CatalogoDeAcoes.PublicarBranch.Nome}' AND estado = {(int)estado}";
        Assert.Equal(1L, await Escalar(banco, Publicacoes(EstadoDaAprovacaoDeAcao.Incerto)));
        Assert.Equal(0L, await Escalar(banco, Publicacoes(EstadoDaAprovacaoDeAcao.Executada)));
        Assert.Equal(1L, await Escalar(banco, "SELECT count(*) FROM orquestracao.pedidos_de_aprovacao"));
        e.Ci.Estado = EstadoDoCheckDeCi.Sucesso;
        await e.AteAsync(async () => (await e.IssuesAsync(autorizacao)).Single().Estado == EstadoDaIssueDaEsteira.Entregue);
    }

    // O caso das E9, E14, E16 e E17: encerradas por um build sem recuperação, com a autorização ainda em vigor.
    [PostgreSqlFact]
    public async Task IssueEncerradaPorFimDeSessaoVoltaSozinhaNaMesmaWorktreeQuandoHaVaga()
    {
        await using var banco = await FilaAsync();
        await using var e = await EsteiraDeTeste.CriarAsync(banco);
        e.Issue(7, "Encerrada no prazo");
        var autorizacao = await e.AutorizarAsync();
        async Task<IssueDaEsteiraDto> Sete() => (await e.IssuesAsync(autorizacao)).Single(i => i.Issue == 7);
        var pasta = await EncerrarNoPrazoAsync(e);
        await e.AteAsync(async () => (await Sete()).Estado == EstadoDaIssueDaEsteira.Encerrada);

        // Com outra Issue na vaga, nem a esteira, nem o dono, nem o banco a reabrem.
        e.Issue(8, "Na vaga");
        await e.AteAsync(() => e.Implementando().Length == 1);
        e.Limites = new(RetomadasDeEscrita: 1);
        await e.VoltaAsync();
        var recusa = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            e.ServicoAsync(s => s.RetomarAsync(DonoDaEsteira, Path.GetFileName(pasta))));
        Assert.Contains("em andamento", recusa.Message);
        Assert.Equal(PostgresErrorCodes.RestrictViolation, (await Assert.ThrowsAsync<PostgresException>(() =>
            Executar(banco, "UPDATE orquestracao.issues_da_esteira SET estado = 0 WHERE issue = 7"))).SqlState);
        Assert.Equal(EstadoDaIssueDaEsteira.Encerrada, (await Sete()).Estado);
        // Fora do andamento no GitHub, também não volta.
        e.GitHub.Issues[7].Labels.Remove("status:in-progress");
        var outra = e.Implementando().Single();
        outra.Emit(new TurnCompletedEvent(AgentTurnOutcome.Failed, "erro que ninguém conhece"));
        await e.AteAsync(() => outra.Disposed);

        e.Issue(9, "Nova");
        await e.AteAsync(async () => (await e.IssuesAsync(autorizacao)).Any(i => i.Issue == 9));
        Assert.Equal(EstadoDaIssueDaEsteira.Encerrada, (await Sete()).Estado);
        // De volta ao andamento, continua antes de qualquer Issue nova.
        e.GitHub.Issues[7].Labels.Add("status:in-progress");
        e.Issue(10, "Mais nova");
        await e.EscreverAsync("turn:Tarefa do grupo", "nove\n");
        await e.RevisarAsync("aprovado", "ok");
        await e.AteAsync(() => e.GitHub.Prs.Count == 1);
        e.Ci.Estado = EstadoDoCheckDeCi.Sucesso;
        await e.AteAsync(() => e.Implementando().Length == 1);
        var retomada = e.Implementando().Single();
        Assert.Equal(pasta, retomada.StartOptions!.WorkingDirectory);
        Assert.Contains("Retomada: a sessão anterior", retomada.Calls.Single(c => c.StartsWith("turn:")));
        Assert.Equal("metade\n", File.ReadAllText(Path.Combine(pasta, "parcial.txt")));
        Assert.DoesNotContain(await e.IssuesAsync(autorizacao), i => i.Issue == 10);
        Concluir(retomada, "Feito.");
        await e.RevisarAsync("aprovado", "ok");
        await e.AteAsync(async () => (await Sete()).Estado == EstadoDaIssueDaEsteira.Entregue);
        Assert.Single(e.GitHub.Issues[7].Comentarios, c => c.ToString().Contains("reivindicada"));
        // A que falhou no próprio trabalho continua encerrada.
        Assert.Equal(EstadoDaIssueDaEsteira.Encerrada, (await e.IssuesAsync(autorizacao)).Single(i => i.Issue == 8).Estado);
        Assert.Equal(1L, await EventosAsync(banco, TipoDeEventoDeOrquestracao.EscritaRetomada));
    }

    [PostgreSqlFact]
    public async Task ReaberturaQueNaoPodeContinuarNaoSeRepeteSozinhaENemForaDeVigor()
    {
        await using var banco = await FilaAsync();
        await using var e = await EsteiraDeTeste.CriarAsync(banco);
        e.Issue(7, "Encerrada no prazo");
        var autorizacao = await e.AutorizarAsync();
        async Task<IssueDaEsteiraDto> Sete() => (await e.IssuesAsync(autorizacao)).Single();
        var pasta = await EncerrarNoPrazoAsync(e);
        await e.AteAsync(async () => (await Sete()).Estado == EstadoDaIssueDaEsteira.Encerrada);

        Directory.Move(pasta, pasta + ".fora");
        e.Limites = new(RetomadasDeEscrita: 1);
        await e.AteAsync(async () => (await Sete()).Motivo?.Contains("Não foi recuperada") == true);
        var parada = (await Sete()).AtualizadaEm;
        for (var i = 0; i < 3; i++) await e.VoltaAsync();
        Assert.Equal((EstadoDaIssueDaEsteira.Encerrada, parada), ((await Sete()).Estado, (await Sete()).AtualizadaEm));

        // Resolvida a causa, o dono a devolve; com a autorização pausada, não.
        Directory.Move(pasta + ".fora", pasta);
        await e.AutorizacoesAsync(s => s.PausarAsync(DonoDaEsteira, autorizacao, null));
        await Assert.ThrowsAsync<InvalidOperationException>(() => e.ServicoAsync(s => s.RetomarAsync(DonoDaEsteira, Path.GetFileName(pasta))));
        Assert.Equal(PostgresErrorCodes.RestrictViolation, (await Assert.ThrowsAsync<PostgresException>(() =>
            Executar(banco, "UPDATE orquestracao.issues_da_esteira SET estado = 0"))).SqlState);
        await e.AutorizacoesAsync(s => s.RetomarAsync(DonoDaEsteira, autorizacao));
        await e.ServicoAsync(s => s.RetomarAsync(DonoDaEsteira, Path.GetFileName(pasta)));
        await e.AteAsync(() => e.Implementando().Length == 1);
        Assert.Equal(pasta, e.Implementando().Single().StartOptions!.WorkingDirectory);
    }

    // Trabalho pela metade e a sessão morta no prazo, sem limite de retomada: a esteira encerra a Issue.
    private static async Task<string> EncerrarNoPrazoAsync(EsteiraDeTeste e)
    {
        await e.AteAsync(() => e.Implementando().Length == 1);
        var viva = e.Implementando().Single();
        var pasta = viva.StartOptions!.WorkingDirectory;
        File.WriteAllText(Path.Combine(pasta, "parcial.txt"), "metade\n");
        viva.Crash(new AgentProtocolException(MortaNoPrazo));
        await e.AteAsync(() => viva.Disposed);
        return pasta;
    }
}
