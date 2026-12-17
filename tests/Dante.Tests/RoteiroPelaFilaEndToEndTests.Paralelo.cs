using System.Text.RegularExpressions;
using Dante.Application.Execucoes;
using Dante.Application.Uso;
using Dante.Domain.Agentes;
using Dante.Domain.Execucoes;
using Dante.Worker.Sessions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using static Dante.Tests.FilaDuravelPostgreSqlTests;

namespace Dante.Tests;

// #369 (AD-96) de ponta a ponta: vários Claude escrevendo ao mesmo tempo no mesmo projeto, cada um na sua worktree, e as
// revisões do Codex em fila pela vaga e pela cota da conta. PostgreSQL descartável, Git real, drivers e cotas falsos.
public sealed partial class RoteiroPelaFilaEndToEndTests
{
    [PostgreSqlFact]
    public async Task ClaudesEscrevemEmParaleloEAsRevisoesDoCodexEsperamAVagaDaConta()
    {
        await using var banco = await FilaAsync();
        var cotas = new CotasFalsas();
        await using var a = await AmbienteParaleloAsync(banco, cotas, claude: 2, codex: 1);
        await a.GrupoComClaudeAsync(ativar: true);
        var codigos = new List<string>();
        for (var i = 0; i < 3; i++)
            codigos.Add(Regex.Match(await a.Send($"/grupo eng @first tarefa {i}", 10 + i), @"E\d+").Value);

        FakeSessionDriver[] Implementando() => a.Drivers.Created.Where(d => !d.Disposed &&
            d.Calls.Any(c => c.StartsWith("turn:Tarefa do grupo eng"))).ToArray();
        FakeSessionDriver[] Revisando() => a.Drivers.Created.Where(d => !d.Disposed &&
            d.Calls.Any(c => c.StartsWith("turn:Revisão"))).ToArray();

        // Dois ao mesmo tempo, em worktrees diferentes; o terceiro espera a vaga da conta.
        await Eventually(() => Implementando().Length == 2);
        await Task.Delay(300);
        var dupla = Implementando();
        Assert.Equal(2, dupla.Length);
        Assert.All(dupla, d => Assert.Same(AgentDriverCapabilities.Claude, d.Capabilities));
        Assert.Equal(2, dupla.Select(d => d.StartOptions!.WorkingDirectory).Distinct().Count());

        foreach (var driver in dupla)
        {
            File.WriteAllText(Path.Combine(driver.StartOptions!.WorkingDirectory, "a.txt"), "feito\n");
            Concluir(driver, "Feito.");
        }
        // Um revisor por vez (vaga da conta Codex), sempre somente leitura; a revisão em fila não segura slot de escrita.
        await Eventually(() => Revisando().Length == 1);
        await Executar(banco, $"UPDATE orquestracao.trabalhos_da_fila SET disponivel_em = now() WHERE estado = {(int)EstadoDoTrabalho.Pendente}");
        a.Sinal.Sinalizar();
        await Eventually(() => Implementando().Length == 1);
        Assert.Single(Revisando());
        Assert.Equal(1L, await Escalar(banco, "SELECT count(*) FROM orquestracao.reservas_de_worktree " +
            $"WHERE estado IN ({(int)EstadoDaReservaDeWorktree.Reservada},{(int)EstadoDaReservaDeWorktree.Pronta})"));

        var vistos = new HashSet<FakeSessionDriver>();
        for (var i = 0; i < 2; i++)
        {
            await Eventually(() => Revisando().Any(d => !vistos.Contains(d)));
            var revisor = Assert.Single(Revisando());
            vistos.Add(revisor);
            Assert.Equal((true, false), (revisor.StartOptions!.LeituraConfinada, revisor.StartOptions.EscritaConfinada));
            await EntregarAsync(revisor, "aprovado", "ok", []);
            Concluir(revisor, "ok");
            await Eventually(() => revisor.Disposed);
            await Executar(banco, $"UPDATE orquestracao.trabalhos_da_fila SET disponivel_em = now() WHERE estado = {(int)EstadoDoTrabalho.Pendente}");
            a.Sinal.Sinalizar();
        }
        await EsperarAsync(banco, "SELECT count(*) FROM orquestracao.pedidos_de_aprovacao", 2);
        // Esperar vaga não conta tentativa nem falha execução.
        Assert.Equal(0L, await Escalar(banco, $"SELECT count(*) FROM orquestracao.execucoes WHERE estado = {(int)EstadoDaExecucao.Falhou}"));
    }

    [PostgreSqlFact]
    public async Task LimiteDoCodexDuranteARevisaoAdiaERecomecaSemFalharAExecucao()
    {
        await using var banco = await FilaAsync();
        var cotas = new CotasFalsas();
        await using var a = await AmbienteParaleloAsync(banco, cotas, claude: 1, codex: 1);
        await a.GrupoComClaudeAsync(ativar: true);
        var codigo = Regex.Match(await a.Send("/grupo eng @first tarefa", 10), @"E\d+").Value;
        var claude = await a.DriverAsync(c => c.StartsWith("turn:Tarefa do grupo eng"));
        File.WriteAllText(Path.Combine(claude.StartOptions!.WorkingDirectory, "a.txt"), "feito\n");
        Concluir(claude, "Feito.");

        var revisor = await a.DriverAsync(c => c.StartsWith("turn:Revisão"));
        revisor.Emit(new TurnCompletedEvent(AgentTurnOutcome.Failed, "You've hit your usage limit."));
        await EsperarAsync(banco, "SELECT count(*) FROM orquestracao.trabalhos_da_fila WHERE " +
            $"estado = {(int)EstadoDoTrabalho.Pendente} AND disponivel_em > now() + interval '10 minutes'", 1);
        Assert.Single(a.Contas!.Situacao(), c => c is { Conta: AgentKind.Codex, SaturadaAte: not null, SessoesAtivas: 0 });

        // A conta volta: a mesma execução ganha uma revisão nova, em outra sessão, e chega ao gate.
        a.Contas = null;
        await a.ReiniciarProcessadorAsync();
        await ReconsultarAsync(a, banco);
        var segundo = await a.DriverAsync(c => c.StartsWith("turn:Revisão"), revisor);
        await EntregarAsync(segundo, "aprovado", "ok", []);
        Concluir(segundo, "ok");
        Assert.Contains(codigo, await a.MensagemAsync(m => m.Contains("aguarda sua decisão")));
    }

    // Um implementador só na continuidade: sem cota, pausa com checkpoint e retoma com ele mesmo; nunca troca.
    [PostgreSqlFact]
    public async Task GrupoSoComClaudePausaPelaCotaERetomaNaMesmaWorktree()
    {
        await using var banco = await FilaAsync();
        var cotas = new CotasFalsas();
        await using var a = await AmbienteParaleloAsync(banco, cotas, claude: 1, codex: 1);
        Assert.Contains("criado (v1)", await a.Send(CriarClaudeDev, 1));
        Assert.Contains("criado (v1)", await a.Send(CriarRev, 2));
        var criado = await a.Send("/grupo criar eng roteiro=implementar:dev,revisar:rev,aprovar rodadas=0 repos=@first " +
            "continuidade=dev\ndev=claude-dev escrita\nrev=codex-rev: revisa", 3);
        var comando = criado.Split('\n').Single(l => l.StartsWith("Para usá-la", StringComparison.Ordinal));
        Assert.Contains("v1 ativada", await a.Send(comando[comando.IndexOf("/grupo ativar", StringComparison.Ordinal)..], 4));
        var codigo = Regex.Match(await a.Send("/grupo eng @first tarefa", 10), @"E\d+").Value;

        var claude = await a.DriverAsync(c => c.StartsWith("turn:Tarefa do grupo eng"));
        var worktree = claude.StartOptions!.WorkingDirectory;
        File.WriteAllText(Path.Combine(worktree, "a.txt"), "metade\n");
        claude.Emit(new TurnCompletedEvent(AgentTurnOutcome.Failed, "Claude usage limit reached."));
        Assert.Contains(codigo, await a.MensagemAsync(m => m.Contains("pausado aguardando cota")));

        a.Contas = null;
        await a.ReiniciarProcessadorAsync();
        await Executar(banco, "UPDATE orquestracao.continuidades_da_execucao SET saturacoes = '{}'");
        await ReconsultarAsync(a, banco);
        var retomado = await a.DriverAsync(c => c.StartsWith("turn:Tarefa do grupo eng"), claude);
        Assert.Equal(worktree, retomado.StartOptions!.WorkingDirectory);
        Assert.Contains("Continuação (checkpoint", retomado.Calls.Single(c => c.StartsWith("turn:")));
        Assert.Equal("metade\n", File.ReadAllText(Path.Combine(worktree, "a.txt")));
        Assert.Equal(0L, await Escalar(banco, "SELECT sum(trocas)::bigint FROM orquestracao.continuidades_da_execucao"));
    }

    private static async Task<Ambiente> AmbienteParaleloAsync(Banco banco, CotasFalsas cotas, int claude, int codex)
    {
        var a = await Ambiente.CriarAsync(banco, confinamento: SandboxDeSoTests.ClaudeAutorizado,
            configurar: s => s.Replace(ServiceDescriptor.Singleton<IUsageQuotaReader>(cotas)), slots: 6, limitesDeWorktree: (4, 4));
        a.Contas = new ControleDeContas(new Dictionary<AgentKind, OpcoesDaConta>
        {
            [AgentKind.Claude] = new(claude), [AgentKind.Codex] = new(codex)
        }, cotas);
        a.Monitoramento = _ => TimeSpan.FromMinutes(5);
        await a.IniciarAsync();
        return a;
    }

    private static async Task EsperarAsync(Banco banco, string sql, long valor)
    {
        var limite = DateTime.UtcNow.AddSeconds(20);
        while (await Escalar(banco, sql) is var atual && atual != valor)
        {
            if (DateTime.UtcNow > limite) throw new TimeoutException($"{sql}: {atual}, esperado {valor}.");
            await Task.Delay(50);
        }
    }
}
