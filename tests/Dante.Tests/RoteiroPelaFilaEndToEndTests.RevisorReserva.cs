using System.Text.RegularExpressions;
using Dante.Application.Agentes;
using Dante.Application.Execucoes;
using Dante.Application.Uso;
using Dante.Domain.Agentes;
using Dante.Domain.Execucoes;
using Dante.Worker.Sessions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using static Dante.Tests.FilaDuravelPostgreSqlTests;

namespace Dante.Tests;

// #518 (AD-173) de ponta a ponta: Claude implementa, Codex revisa e um segundo agente Claude é o revisor reserva por cota.
public sealed partial class RoteiroPelaFilaEndToEndTests
{
    private const string Saturado = "Codex usage limit reached. Try again later.";

    // Codex sem cota: a reserva revisa em sessão própria, confinada e sem nada do implementador além do diff; a correção volta ao
    // implementador, e a revisão seguinte volta ao Codex quando a cota dele volta. Nenhuma tentativa nem rodada a mais.
    [PostgreSqlFact]
    public async Task SemCotaDoCodexAReservaRevisaEAProximaRevisaoVoltaAoCodex()
    {
        await using var banco = await FilaAsync();
        var cotas = new CotasFalsas();
        await using var a = await AmbienteComReservaAsync(banco, cotas);
        var codigo = await RoteiroComReservaAsync(a);
        var implementador = await a.DriverAsync(c => c.StartsWith("turn:Tarefa do grupo eng"));
        var worktree = implementador.StartOptions!.WorkingDirectory;
        File.WriteAllText(Path.Combine(worktree, "a.txt"), "parcial\n");
        cotas.Definir(AgentKind.Codex, 99);
        Concluir(implementador, "Segredo só do implementador.");

        var aviso = await a.MensagemAsync(m => m.Contains("passa de rev (Codex) a reserva (Claude)"));
        Assert.Contains("sessão nova, confinada e somente leitura", aviso);
        var reserva = await a.DriverAsync(c => c.StartsWith("turn:Revisão da rodada 0"), implementador);
        Assert.NotSame(implementador, reserva);
        Assert.Same(AgentDriverCapabilities.Claude, reserva.Capabilities);
        Assert.Equal((true, false, AgentPermissionProfile.Plan, worktree), (reserva.StartOptions!.LeituraConfinada,
            reserva.StartOptions.EscritaConfinada, reserva.StartOptions.Profile, reserva.StartOptions.WorkingDirectory));
        var prompt = reserva.Calls.Single(c => c.StartsWith("turn:"));
        Assert.Contains("a.txt", prompt);
        Assert.DoesNotContain("Segredo só do implementador", prompt);
        await EntregarAsync(reserva, "requer_correcoes", "incompleto", ["termine"]);
        cotas.Definir(AgentKind.Codex, 10);
        Concluir(reserva, "ok");

        var corretor = await a.DriverAsync(c => c.StartsWith("turn:Rodada de correção 1"), reserva);
        File.WriteAllText(Path.Combine(worktree, "a.txt"), "pronto\n");
        Concluir(corretor, "Pronto.");
        var codex = await a.DriverAsync(c => c.StartsWith("turn:Revisão da rodada 1"), corretor);
        Assert.Same(AgentDriverCapabilities.Codex, codex.Capabilities);
        await EntregarAsync(codex, "aprovado", "ok", []);
        Concluir(codex, "ok");
        await a.MensagemAsync(m => m.Contains("aguarda sua decisão"));
        Assert.Equal([(0, VereditoDeRevisao.RequerCorrecoes), (1, VereditoDeRevisao.Aprovado)],
            (await a.VereditosAsync(codigo)).Select(v => (v.Rodada, v.Veredito)));
        Assert.Single(await EventosAsync(a, codigo), e => e.Tipo == TipoDeEventoDeOrquestracao.RevisorTrocado);
        Assert.Equal(0L, await Escalar(banco, "SELECT count(*) FROM orquestracao.trabalhos_da_fila WHERE tentativas > 1"));
        var detalhe = await a.Send($"/execucao {codigo}", 30);
        Assert.Contains("Revisores por cota: rev → reserva", detalhe);
        Assert.Contains("revisar por rev r0 (ignorada) → revisar por reserva r0", detalhe);
    }

    // O limite no meio da revisão, sem veredito: a sessão do Codex acaba e a reserva refaz a revisão inteira, sem falhar a execução.
    [PostgreSqlFact]
    public async Task LimiteNoMeioDaRevisaoPassaAReservaSemFalharAExecucao()
    {
        await using var banco = await FilaAsync();
        var cotas = new CotasFalsas();
        await using var a = await AmbienteComReservaAsync(banco, cotas);
        var codigo = await RoteiroComReservaAsync(a);
        var implementador = await a.DriverAsync(c => c.StartsWith("turn:Tarefa do grupo eng"));
        File.WriteAllText(Path.Combine(implementador.StartOptions!.WorkingDirectory, "a.txt"), "pronto\n");
        Concluir(implementador, "Pronto.");
        var codex = await a.DriverAsync(c => c.StartsWith("turn:Revisão da rodada 0"), implementador);
        Assert.Same(AgentDriverCapabilities.Codex, codex.Capabilities);
        cotas.Definir(AgentKind.Codex, 100);
        codex.Emit(new TurnCompletedEvent(AgentTurnOutcome.Failed, Saturado));

        var reserva = await a.DriverAsync(c => c.StartsWith("turn:Revisão da rodada 0"), codex);
        Assert.Same(AgentDriverCapabilities.Claude, reserva.Capabilities);
        Assert.True(codex.Disposed);
        await EntregarAsync(reserva, "aprovado", "ok", []);
        Concluir(reserva, "ok");
        await a.MensagemAsync(m => m.Contains("aguarda sua decisão"));
        Assert.Equal([(0, VereditoDeRevisao.Aprovado)], (await a.VereditosAsync(codigo)).Select(v => (v.Rodada, v.Veredito)));
        Assert.Equal(3, a.Drivers.Created.Count);
    }

    // Ninguém com cota: a revisão espera na fila, sem sessão e sem gastar tentativa; recuperada a reserva, ela revisa.
    [PostgreSqlFact]
    public async Task SemCotaDeNenhumRevisorARevisaoEsperaSemGastarTentativa()
    {
        await using var banco = await FilaAsync();
        var cotas = new CotasFalsas();
        await using var a = await AmbienteComReservaAsync(banco, cotas);
        var codigo = await RoteiroComReservaAsync(a);
        var implementador = await a.DriverAsync(c => c.StartsWith("turn:Tarefa do grupo eng"));
        File.WriteAllText(Path.Combine(implementador.StartOptions!.WorkingDirectory, "a.txt"), "pronto\n");
        cotas.Definir(AgentKind.Codex, 99);
        cotas.Definir(AgentKind.Claude, 99);
        Concluir(implementador, "Pronto.");
        await EsperarAsync(banco, $"SELECT count(*) FROM orquestracao.trabalhos_da_fila WHERE estado = {(int)EstadoDoTrabalho.Pendente} " +
            "AND tentativas = 0 AND disponivel_em > now() AND ultimo_erro LIKE '%nenhum revisor com cota%'", 1);
        Assert.Single(a.Drivers.Created);
        Assert.Empty((await EventosAsync(a, codigo)).Where(e => e.Tipo == TipoDeEventoDeOrquestracao.RevisorTrocado));

        // O reinício do Worker mantém a espera.
        await a.ReiniciarProcessadorAsync();
        await Task.Delay(300);
        Assert.Single(a.Drivers.Created);

        cotas.Definir(AgentKind.Claude, 10);
        await ReconsultarAsync(a, banco);
        Assert.Same(AgentDriverCapabilities.Claude,
            (await a.DriverAsync(c => c.StartsWith("turn:Revisão da rodada 0"), implementador)).Capabilities);
    }

    // A revisão refeita pelo dono (AD-95) vale só para o conteúdo autorizado, também quando a reserva assume a etapa refeita.
    [PostgreSqlFact]
    public async Task RevisaoRefeitaPelaReservaContinuaPresaAoConteudoAutorizado()
    {
        await using var banco = await FilaAsync();
        var cotas = new CotasFalsas();
        await using var a = await AmbienteComReservaAsync(banco, cotas);
        await RoteiroComReservaAsync(a, pedir: false);
        var f = await FalharSemVereditoAsync(a);
        // Ninguém com cota enquanto o conteúdo muda: a etapa refeita espera antes de qualquer sessão.
        cotas.Definir(AgentKind.Codex, 99);
        cotas.Definir(AgentKind.Claude, 99);
        await RefazerAsync(a, f.Codigo, f.Hash);
        a.Sinal.Sinalizar();
        await EsperarAsync(banco, $"SELECT count(*) FROM orquestracao.trabalhos_da_fila WHERE estado = {(int)EstadoDoTrabalho.Pendente} " +
            "AND ultimo_erro LIKE '%nenhum revisor com cota%'", 1);
        File.WriteAllText(Path.Combine(f.Worktree, "a.txt"), "outro conteúdo\n");
        cotas.Definir(AgentKind.Claude, 10);
        var sessoes = a.Drivers.Created.Count;
        await ReconsultarAsync(a, banco);
        await AguardarAsync(a, f.Codigo, EstadoDaExecucao.Falhou);
        Assert.Single(await EventosAsync(a, f.Codigo), e => e.Tipo == TipoDeEventoDeOrquestracao.RevisorTrocado);
        Assert.Equal(sessoes, a.Drivers.Created.Count);
    }

    private static async Task<Ambiente> AmbienteComReservaAsync(Banco banco, CotasFalsas cotas)
    {
        var a = await Ambiente.CriarAsync(banco, confinamento: new ConfinamentoDeEscrita([AgentKind.Claude], [AgentKind.Claude]),
            configurar: s => s.Replace(ServiceDescriptor.Singleton<IUsageQuotaReader>(cotas)));
        a.Contas = new ControleDeContas(new Dictionary<AgentKind, OpcoesDaConta>
        {
            [AgentKind.Claude] = new(), [AgentKind.Codex] = new()
        }, cotas);
        await a.IniciarAsync();
        return a;
    }

    private static async Task<string> RoteiroComReservaAsync(Ambiente a, bool pedir = true)
    {
        var mensagem = 0;
        foreach (var criar in new[] { CriarClaudeDev, CriarDev, CriarRev, CriarClaudeRev })
            Assert.Contains("criado (v1)", await a.Send(criar, ++mensagem));
        var criado = await a.Send("/grupo criar eng roteiro=implementar:impl-claude,revisar:rev,corrigir:impl-claude,aprovar rodadas=1 " +
            "repos=@first continuidade=impl-claude,impl-codex revisores=rev,reserva\nimpl-claude=claude-dev escrita\n" +
            "impl-codex=codex-dev escrita\nrev=codex-rev: revisa\nreserva=claude-rev: revisa na falta do Codex", ++mensagem);
        Assert.Contains("Grupo eng criado (v1)", criado);
        Assert.Contains("Revisores: rev → reserva", criado + await a.Send("/grupo ver eng", ++mensagem));
        var comando = criado.Split('\n').Single(l => l.StartsWith("Para usá-la", StringComparison.Ordinal));
        Assert.Contains("v1 ativada", await a.Send(comando[comando.IndexOf("/grupo ativar", StringComparison.Ordinal)..], ++mensagem));
        return pedir ? Regex.Match(await a.Send("/grupo eng @first crie o arquivo", 20), @"E\d+").Value : "";
    }
}
