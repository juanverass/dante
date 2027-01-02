using System.Text.RegularExpressions;
using Dante.Application.Execucoes;
using Dante.Domain.Agentes;
using Dante.Domain.Execucoes;
using Dante.Worker.Sessions;
using static Dante.Tests.FilaDuravelPostgreSqlTests;

namespace Dante.Tests;

// #511 (AD-168) de ponta a ponta: a recusa de credencial do provider na sessão de escrita não falha a execução. O passo volta à fila em
// espera da conta, com o motivo no trabalho e no Telegram, e retoma sozinho na mesma worktree quando a credencial volta a valer.
public sealed partial class RoteiroPelaFilaEndToEndTests
{
    [PostgreSqlFact]
    public async Task RecusaDeCredencialNaEscritaEsperaSemFalharERetomaNaMesmaWorktree()
    {
        await using var banco = await FilaAsync();
        var cotas = new CotasFalsas();
        await using var a = await AmbienteParaleloAsync(banco, cotas, claude: 1, codex: 1);
        await a.GrupoComClaudeAsync(ativar: true);
        var codigo = Regex.Match(await a.Send("/grupo eng @first tarefa", 10), @"E\d+").Value;
        var claude = await a.DriverAsync(c => c.StartsWith("turn:Tarefa do grupo eng"));
        var worktree = claude.StartOptions!.WorkingDirectory;
        File.WriteAllText(Path.Combine(worktree, "a.txt"), "metade\n");

        // O driver vê o 401 e o fim do turno é genérico.
        claude.StartOptions.ProviderError!("HTTP 401 OAuth token revoked");
        claude.Emit(new TurnCompletedEvent(AgentTurnOutcome.Failed, "Execution error"));

        var aviso = await a.MensagemAsync(m => m.Contains(codigo) && m.Contains(ControleDeContas.AguardandoRenovacao));
        Assert.Contains("Nada falhou", aviso);
        Assert.DoesNotContain("401", aviso);
        await EsperarAsync(banco, "SELECT count(*) FROM orquestracao.trabalhos_da_fila WHERE " +
            $"estado = {(int)EstadoDoTrabalho.Pendente} AND disponivel_em > now() + interval '4 minutes' AND " +
            $"ultimo_erro LIKE '{ControleDeContas.AguardandoRenovacao}%'", 1);
        Assert.Equal(0L, await Escalar(banco, $"SELECT count(*) FROM orquestracao.execucoes WHERE estado = {(int)EstadoDaExecucao.Falhou}"));
        Assert.Equal(1L, await Escalar(banco, $"SELECT count(*) FROM orquestracao.etapas_da_execucao WHERE estado = {(int)EstadoDaEtapa.Pronta}"));
        Assert.True(a.Drivers.Created.Where(d => d.Calls.Any(c => c.StartsWith("turn:Tarefa do grupo eng"))).All(d => d.Disposed));
        // Nada consumido: a etapa segue na primeira tentativa e na mesma rodada, e o trabalho devolvido não contou tentativa.
        var tentativaERodada = "SELECT e.tentativa * 1000 + COALESCE(e.rodada, 0) FROM orquestracao.etapas_da_execucao e " +
            $"WHERE e.estado = {(int)EstadoDaEtapa.Pronta}";
        var antes = await Escalar(banco, tentativaERodada);
        Assert.Equal(1L, antes / 1000);
        Assert.Equal(0L, await Escalar(banco, "SELECT tentativas FROM orquestracao.trabalhos_da_fila WHERE " +
            $"estado = {(int)EstadoDoTrabalho.Pendente} AND ultimo_erro LIKE '{ControleDeContas.AguardandoRenovacao}%'"));

        // A credencial volta a valer: uma sessão aberta depois da recusa (a de teste da conferência) conclui um turno. O mesmo passo
        // retoma, na mesma worktree, com o que já estava lá, sem consumir tentativa nem rodada.
        a.Contas!.CredencialAceita(AgentKind.Claude, a.Contas.MarcaDaCredencial(AgentKind.Claude));
        await ReconsultarAsync(a, banco);
        var retomado = await a.DriverAsync(c => c.StartsWith("turn:Tarefa do grupo eng"), claude);
        Assert.Equal(worktree, retomado.StartOptions!.WorkingDirectory);
        Assert.Contains("Retomada: a sessão anterior", retomado.Calls.Single(c => c.StartsWith("turn:")));
        Assert.Equal("metade\n", File.ReadAllText(Path.Combine(worktree, "a.txt")));
        Assert.Equal(antes, await Escalar(banco, "SELECT e.tentativa * 1000 + COALESCE(e.rodada, 0) FROM " +
            $"orquestracao.etapas_da_execucao e WHERE e.estado = {(int)EstadoDaEtapa.EmExecucao}"));
        Assert.Equal(0L, await Escalar(banco, $"SELECT count(*) FROM orquestracao.execucoes WHERE estado = {(int)EstadoDaExecucao.Falhou}"));
    }

    // #511 (AD-168): o revisor registra o veredito e, no mesmo turno, o provider recusa a credencial com fim genérico. O veredito vale e
    // o passo segue até o gate, e a recusa fica registrada na conta do revisor mesmo assim: diagnóstico ao dono e a conta em espera.
    [PostgreSqlFact]
    public async Task RecusaDeCredencialNaRevisaoComVereditoPreservaOVereditoERegistraAEsperaDaConta()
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
        await EntregarAsync(revisor, "aprovado", "ok", []);
        revisor.StartOptions!.ProviderError!("HTTP 401 Unauthorized");
        revisor.Emit(new TurnCompletedEvent(AgentTurnOutcome.Failed, "Execution error"));

        Assert.Contains(codigo, await a.MensagemAsync(m => m.Contains("aguarda sua decisão")));
        var aviso = await a.MensagemAsync(m => m.Contains(codigo) && m.Contains("registrou o veredito"));
        Assert.Contains(ControleDeContas.AguardandoRenovacao, aviso);
        Assert.Contains("conta Codex", aviso);
        Assert.DoesNotContain("401", aviso);
        Assert.Equal(0L, await Escalar(banco, $"SELECT count(*) FROM orquestracao.execucoes WHERE estado = {(int)EstadoDaExecucao.Falhou}"));
        Assert.Single(a.Drivers.Created, d => d.Calls.Any(c => c.StartsWith("turn:Revisão")));
        // A conta do revisor espera a conferência; a do Claude segue.
        await Eventually(() => a.Contas!.Situacao().Any(c => c is { Conta: AgentKind.Codex, SessoesAtivas: 0 }));
        var espera = await Assert.ThrowsAsync<ContaIndisponivelException>(() =>
            a.Contas!.OcuparAsync(AgentKind.Codex, false, false, default));
        Assert.StartsWith(ControleDeContas.AguardandoRenovacao, espera.Message);
    }

    // #511 (AD-168): sem veredito, a revisão recusada pela credencial volta à fila em espera da conta, sem falhar nem gastar rodada.
    [PostgreSqlFact]
    public async Task RecusaDeCredencialNaRevisaoSemVereditoVoltaAFilaEmEspera()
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
        revisor.StartOptions!.ProviderError!("HTTP 401 Unauthorized");
        revisor.Emit(new TurnCompletedEvent(AgentTurnOutcome.Failed, "Execution error"));

        var aviso = await a.MensagemAsync(m => m.Contains(codigo) && m.Contains("em espera"));
        Assert.Contains(ControleDeContas.AguardandoRenovacao, aviso);
        await EsperarAsync(banco, "SELECT count(*) FROM orquestracao.trabalhos_da_fila WHERE " +
            $"estado = {(int)EstadoDoTrabalho.Pendente} AND tentativas = 0 AND disponivel_em > now() + interval '4 minutes' AND " +
            $"ultimo_erro LIKE '{ControleDeContas.AguardandoRenovacao}%'", 1);
        Assert.Equal(0L, await Escalar(banco, $"SELECT count(*) FROM orquestracao.execucoes WHERE estado = {(int)EstadoDaExecucao.Falhou}"));
        Assert.Equal(0L, await Escalar(banco, "SELECT count(*) FROM orquestracao.vereditos_de_revisao"));
    }
    // A recusa chega já na abertura da sessão de escrita do passo: o registro devolve a sessão criada e o motivo, na fila e no Telegram,
    // a nomeia em vez de "em abertura". O passo espera sem falhar nem gastar tentativa.
    [PostgreSqlFact]
    public async Task RecusaDeCredencialNaAberturaDaEscritaNomeiaASessao()
    {
        await using var banco = await FilaAsync();
        var cotas = new CotasFalsas();
        await using var a = await AmbienteParaleloAsync(banco, cotas, claude: 1, codex: 1);
        await a.GrupoComClaudeAsync(ativar: true);
        a.Drivers.Configure = d => d.StartFailure = new InvalidOperationException("HTTP 401 OAuth token revoked");
        var codigo = Regex.Match(await a.Send("/grupo eng @first tarefa", 10), @"E\d+").Value;

        var aviso = await a.MensagemAsync(m => m.Contains(codigo) && m.Contains(ControleDeContas.AguardandoRenovacao));
        RecusaDeCredencialNaRetomadaTests.AssertSessaoDaAbertura(aviso);
        await EsperarAsync(banco, "SELECT count(*) FROM orquestracao.trabalhos_da_fila WHERE " +
            $"estado = {(int)EstadoDoTrabalho.Pendente} AND tentativas = 0 AND " +
            $"ultimo_erro LIKE '{ControleDeContas.AguardandoRenovacao}%na sessão S%' AND ultimo_erro NOT LIKE '%em abertura%'", 1);
        Assert.Equal(0L, await Escalar(banco, $"SELECT count(*) FROM orquestracao.execucoes WHERE estado = {(int)EstadoDaExecucao.Falhou}"));
    }

    // #513 (AD-170): o preparo da credencial por descritor falha na abertura da escrita. O passo espera a conta com o motivo seguro do
    // preparo, sem falhar nem gastar tentativa, sem registrar recusa na conta; a próxima abertura refaz o preparo do zero.
    [PostgreSqlFact]
    public async Task FalhaNoPreparoDaCredencialDaEscritaEsperaSemFalharERefazNaProxima()
    {
        await using var banco = await FilaAsync();
        var cotas = new CotasFalsas();
        await using var a = await AmbienteParaleloAsync(banco, cotas, claude: 1, codex: 1);
        await a.GrupoComClaudeAsync(ativar: true);
        a.Drivers.Configure = d => d.StartFailure = new Dante.Application.Agentes.PreparoDaCredencialDoSandboxException(
            "referência do token de longa duração recusada: arquivo ausente");
        var codigo = Regex.Match(await a.Send("/grupo eng @first tarefa", 10), @"E\d+").Value;

        var aviso = await a.MensagemAsync(m => m.Contains(codigo) && m.Contains(ControleDeContas.AguardandoRenovacao));
        Assert.Contains("arquivo ausente", aviso);
        Assert.Contains("Nada falhou", aviso);
        await EsperarAsync(banco, "SELECT count(*) FROM orquestracao.trabalhos_da_fila WHERE " +
            $"estado = {(int)EstadoDoTrabalho.Pendente} AND tentativas = 0 AND " +
            $"ultimo_erro LIKE '{ControleDeContas.AguardandoRenovacao}%arquivo ausente%'", 1);
        Assert.Equal(0L, await Escalar(banco, $"SELECT count(*) FROM orquestracao.execucoes WHERE estado = {(int)EstadoDaExecucao.Falhou}"));
        Assert.Equal(1L, await Escalar(banco, $"SELECT count(*) FROM orquestracao.etapas_da_execucao WHERE estado = {(int)EstadoDaEtapa.Pronta}"));
        Assert.DoesNotContain(a.Drivers.Created, d => d.Calls.Any(c => c.StartsWith("turn:", StringComparison.Ordinal)));

        // Corrigido o preparo, a próxima abertura do mesmo passo segue normalmente.
        a.Drivers.Configure = null;
        await ReconsultarAsync(a, banco);
        await a.DriverAsync(c => c.StartsWith("turn:Tarefa do grupo eng"));
        Assert.Equal(0L, await Escalar(banco, $"SELECT count(*) FROM orquestracao.execucoes WHERE estado = {(int)EstadoDaExecucao.Falhou}"));
    }
}
