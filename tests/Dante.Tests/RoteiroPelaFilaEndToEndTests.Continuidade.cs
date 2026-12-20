using System.Collections.Concurrent;
using System.Text.RegularExpressions;
using Dante.Application.Uso;
using Dante.Domain.Agentes;
using Dante.Domain.Execucoes;
using Dante.Worker.Sessions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Npgsql;
using static Dante.Tests.FilaDuravelPostgreSqlTests;

namespace Dante.Tests;

// #344 de ponta a ponta: continuidade por cota bidirecional num roteiro, contra PostgreSQL descartável, Git real,
// processador e executor reais, drivers falsos e cotas falsas (nenhuma CLI real é consultada). O host autoriza a escrita
// do Claude por sandbox de SO (AD-79) e o Codex escreve pelo sandbox da própria CLI; a revisão é sempre de um terceiro
// papel, Codex somente leitura.
public sealed partial class RoteiroPelaFilaEndToEndTests
{
    private const string CriarClaudeDev = "/agente criar claude-dev driver=claude model=opus modo=auto maximo=auto escrita=sim " +
        "capacidades=implementar repos=@first\nImplemente com testes.";

    // Claude em 98% durante o passo: a leitura marca a troca sem interromper o turno; na fronteira seguinte (corrigir),
    // o Codex assume com o checkpoint, na mesma worktree; a revisão continua de outro papel, somente leitura.
    [PostgreSqlFact]
    public async Task ClaudeNoLimiarTransfereParaCodexNaFronteiraComCheckpoint()
    {
        await using var banco = await FilaAsync();
        var cotas = new CotasFalsas();
        await using var a = await AmbienteComCotasAsync(banco, cotas);
        var codigo = await RoteiroComContinuidadeAsync(a, "impl-claude", "impl-claude,impl-codex");
        var worktree = Path.Combine(a.RaizDasWorktrees, "first", codigo);

        var claude = await a.DriverAsync(c => c.StartsWith("turn:Tarefa do grupo eng para o papel impl-claude"));
        Assert.Same(AgentDriverCapabilities.Claude, claude.Capabilities);
        Assert.Equal((true, worktree), (claude.StartOptions!.EscritaConfinada, claude.StartOptions.WorkingDirectory));
        File.WriteAllText(Path.Combine(worktree, "a.txt"), "parcial\n");
        cotas.Definir(AgentKind.Claude, 98);
        var pendente = await a.MensagemAsync(m => m.Contains(codigo) && m.Contains("troca na próxima fronteira"));
        Assert.Contains("impl-claude no limiar", pendente);
        // A leitura não interrompeu nem encerrou a sessão.
        Assert.False(claude.Disposed);
        Concluir(claude, "Parte feita.");

        var revisor = await a.DriverAsync(c => c.StartsWith("turn:Revisão da rodada 0"), claude);
        Assert.Equal((true, false, AgentPermissionProfile.Plan), (revisor.StartOptions!.LeituraConfinada,
            revisor.StartOptions.EscritaConfinada, revisor.StartOptions.Profile));
        Assert.Same(AgentDriverCapabilities.Codex, revisor.Capabilities);
        await EntregarAsync(revisor, "requer_correcoes", "incompleto", ["termine o arquivo"]);
        Concluir(revisor, "ok");

        var troca = await a.MensagemAsync(m => m.Contains("troca de implementador impl-claude → impl-codex"));
        Assert.Contains("checkpoint 1", troca);
        Assert.Contains("revisão continua independente", troca);
        var codex = await a.DriverAsync(c => c.StartsWith("turn:Rodada de correção 1"), revisor);
        Assert.Same(AgentDriverCapabilities.Codex, codex.Capabilities);
        Assert.Equal((true, false, worktree), (codex.StartOptions!.EscritaConfinada, codex.StartOptions.LeituraConfinada,
            codex.StartOptions.WorkingDirectory));
        var prompt = codex.Calls.Single(c => c.StartsWith("turn:"));
        Assert.Contains("papel impl-codex", prompt);
        Assert.Contains("Continuação (checkpoint 1)", prompt);
        Assert.Contains("\"a.txt\"", prompt);
        Assert.Contains("termine o arquivo", prompt);
        // Nunca dois escritores: as sessões anteriores já estavam encerradas quando o Codex começou.
        Assert.True(claude.Disposed && revisor.Disposed);
        Assert.Equal("parcial\n", File.ReadAllText(Path.Combine(worktree, "a.txt")));

        Assert.Equal(1L, await Escalar(banco, "SELECT count(*) FROM orquestracao.checkpoints_de_continuidade " +
            $"WHERE motivo = {(int)MotivoDoCheckpoint.CotaNoLimiar} AND papel_de_origem = 'impl-claude' AND " +
            "papel_de_destino = 'impl-codex' AND 'a.txt' = ANY(arquivos_alterados) AND hash_das_alteracoes IS NOT NULL"));
        Assert.Equal(1L, await Escalar(banco, "SELECT count(*) FROM orquestracao.continuidades_da_execucao " +
            "WHERE papel_ativo = 'impl-codex' AND trocas = 1 AND NOT troca_pendente AND 'impl-claude' = ANY(sairam_por_cota)"));
        foreach (var sql in new[] { "UPDATE orquestracao.checkpoints_de_continuidade SET numero = 9",
                     "DELETE FROM orquestracao.checkpoints_de_continuidade" })
            Assert.Equal(PostgresErrorCodes.RestrictViolation,
                (await Assert.ThrowsAsync<PostgresException>(() => Executar(banco, sql))).SqlState);
        var detalhe = await a.Send($"/execucao {codigo}", 30);
        Assert.Contains("ativo: impl-codex", detalhe);
        Assert.Contains("Checkpoint 1", detalhe);
    }

    // #403 (AD-133): o limite chega num erro do turno e o fim do turno vem sem mensagem. A escrita não perde a continuidade: o
    // limite visto no turno decide, e o Claude continua na mesma worktree.
    [PostgreSqlFact]
    public async Task LimiteEmEventoSeparadoComFimSemMensagemAindaTransfereParaClaude()
    {
        await using var banco = await FilaAsync();
        var cotas = new CotasFalsas();
        await using var a = await AmbienteComCotasAsync(banco, cotas);
        var codigo = await RoteiroComContinuidadeAsync(a, "impl-codex", "impl-codex,impl-claude");
        var worktree = Path.Combine(a.RaizDasWorktrees, "first", codigo);

        var codex = await a.DriverAsync(c => c.StartsWith("turn:Tarefa do grupo eng para o papel impl-codex"));
        File.WriteAllText(Path.Combine(worktree, "b.txt"), "metade\n");
        codex.Emit(new ErrorEvent("You've hit your usage limit. Try again later."));
        codex.Emit(new TurnCompletedEvent(AgentTurnOutcome.Failed));

        Assert.Contains("limite", await a.MensagemAsync(m => m.Contains("troca de implementador impl-codex → impl-claude")));
        var claude = await a.DriverAsync(c => c.StartsWith("turn:Tarefa do grupo eng para o papel impl-claude"), codex);
        Assert.Equal(worktree, claude.StartOptions!.WorkingDirectory);
        Assert.Equal("metade\n", File.ReadAllText(Path.Combine(worktree, "b.txt")));
        Assert.Equal(1L, await Escalar(banco, "SELECT count(*) FROM orquestracao.checkpoints_de_continuidade " +
            $"WHERE motivo = {(int)MotivoDoCheckpoint.ErroDeLimite} AND papel_de_origem = 'impl-codex' AND papel_de_destino = 'impl-claude'"));
    }

    // #403 (AD-133): com continuidade, a vaga é ocupada antes de a continuidade ler a cota. Outra execução recebe o limite do
    // provider enquanto essa leitura está presa; a leitura volta com folga e a continuidade mantém o passo, mas a leitura do reset
    // segue pendente. A conta está fechada: nenhuma sessão é aberta, a etapa não inicia e o trabalho volta à fila sem contar
    // tentativa, com o motivo visível. Nenhuma leitura do reset a mais.
    [PostgreSqlFact]
    public async Task LimiteRecebidoDuranteALeituraDaContinuidadeNaoAbreASessaoDoPassoMantido()
    {
        await using var banco = await FilaAsync();
        var cotas = new CotasQuePrendem();
        using var reset = new ContaComResetPreso();
        await using var a = await Ambiente.CriarAsync(banco, confinamento: SandboxDeSoTests.ClaudeAutorizado,
            configurar: s => s.Replace(ServiceDescriptor.Singleton<IUsageQuotaReader>(cotas)));
        a.Monitoramento = _ => TimeSpan.FromMilliseconds(100);
        a.Contas = reset.Contas;
        await a.IniciarAsync();
        cotas.Prender();
        await RoteiroComContinuidadeAsync(a, "impl-codex", "impl-codex,impl-claude");

        // A continuidade já ocupou a vaga e está lendo a cota.
        await Eventually(() => cotas.Presas > 0);
        Assert.Single(reset.Contas.Situacao(), c => c is { Conta: AgentKind.Codex, SessoesAtivas: 1 });
        _ = reset.Contas.RegistrarLimiteAsync(AgentKind.Codex, CancellationToken.None);
        await reset.AguardarLeiturasAsync(1);
        cotas.Soltar();

        await EsperarAsync(banco, "SELECT count(*) FROM orquestracao.trabalhos_da_fila WHERE " +
            $"estado = {(int)EstadoDoTrabalho.Pendente} AND ultimo_erro LIKE '%limite do provider%'", 1);
        Assert.Equal(0L, await Escalar(banco, "SELECT max(tentativas) FROM orquestracao.trabalhos_da_fila"));
        Assert.Empty(a.Drivers.Created);
        Assert.Equal(0L, await Escalar(banco, "SELECT count(*) FROM orquestracao.etapas_da_execucao " +
            $"WHERE estado <> {(int)EstadoDaEtapa.Pendente}"));
        Assert.Equal(0L, await Escalar(banco, $"SELECT count(*) FROM orquestracao.execucoes WHERE estado = {(int)EstadoDaExecucao.Falhou}"));
        await Eventually(() => reset.Contas.Situacao().All(c => c.SessoesAtivas == 0));
        // O reset continua pendente: a conta segue fechada e só a leitura do limite começou.
        Assert.Single(reset.Contas.Situacao(), c => c is { Conta: AgentKind.Codex, SaturadaAte: not null });
        Assert.Equal(1, reset.Leituras);
        Assert.Empty(a.Drivers.Created);
    }

    // Leituras de cota com folga; entre Prender e Soltar, presas.
    private sealed class CotasQuePrendem : IUsageQuotaReader
    {
        private readonly TaskCompletionSource portao = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private volatile bool presa;
        private int presas;

        public int Presas => Volatile.Read(ref presas);

        public void Prender() => presa = true;

        public void Soltar()
        {
            presa = false;
            portao.TrySetResult();
        }

        public async Task<UsageReport> ReadAsync(AgentKind agent, CancellationToken cancellationToken = default)
        {
            if (presa)
            {
                Interlocked.Increment(ref presas);
                await portao.Task.WaitAsync(cancellationToken);
            }
            var agora = DateTimeOffset.UtcNow;
            return new UsageReport(agent, agora, QuotaMetric.Of(new QuotaWindow(10, agora.AddHours(2), TimeSpan.FromHours(5))),
                QuotaMetric.Of(new QuotaWindow(5, agora.AddDays(3), TimeSpan.FromDays(7))), []);
        }
    }

    // Codex primeiro (ordem configurável) recebe erro real de limite no meio do passo, com a leitura ainda dizendo que
    // há cota (divergência): o erro vale, a saturação é registrada e o Claude continua a implementação da mesma worktree.
    [PostgreSqlFact]
    public async Task ErroRealDeLimiteDoCodexTransfereParaClaudeSemPerderAsAlteracoes()
    {
        await using var banco = await FilaAsync();
        var cotas = new CotasFalsas();
        await using var a = await AmbienteComCotasAsync(banco, cotas);
        var codigo = await RoteiroComContinuidadeAsync(a, "impl-codex", "impl-codex,impl-claude");
        var worktree = Path.Combine(a.RaizDasWorktrees, "first", codigo);

        var codex = await a.DriverAsync(c => c.StartsWith("turn:Tarefa do grupo eng para o papel impl-codex"));
        Assert.Same(AgentDriverCapabilities.Codex, codex.Capabilities);
        File.WriteAllText(Path.Combine(worktree, "b.txt"), "metade\n");
        codex.Emit(new TurnCompletedEvent(AgentTurnOutcome.Failed, "You've hit your usage limit. Try again later."));

        var troca = await a.MensagemAsync(m => m.Contains("troca de implementador impl-codex → impl-claude"));
        Assert.Contains("limite", troca);
        var claude = await a.DriverAsync(c => c.StartsWith("turn:Tarefa do grupo eng para o papel impl-claude"), codex);
        Assert.Same(AgentDriverCapabilities.Claude, claude.Capabilities);
        Assert.True(codex.Disposed);
        Assert.Equal((true, worktree), (claude.StartOptions!.EscritaConfinada, claude.StartOptions.WorkingDirectory));
        var prompt = claude.Calls.Single(c => c.StartsWith("turn:"));
        Assert.Contains("Continuação (checkpoint 1)", prompt);
        Assert.Contains("\"b.txt\"", prompt);
        Assert.Contains("estava com o papel impl-codex", prompt);
        Assert.Equal("metade\n", File.ReadAllText(Path.Combine(worktree, "b.txt")));
        File.AppendAllText(Path.Combine(worktree, "b.txt"), "fim\n");
        Concluir(claude, "Terminado.");

        // A revisão continua de outro papel, Codex e somente leitura, sobre o trabalho dos dois.
        var revisor = await a.DriverAsync(c => c.StartsWith("turn:Revisão da rodada 0"), claude);
        Assert.Equal((true, false), (revisor.StartOptions!.LeituraConfinada, revisor.StartOptions.EscritaConfinada));
        Assert.Contains("b.txt", revisor.Calls.Single(c => c.StartsWith("turn:")));
        await EntregarAsync(revisor, "aprovado", "ok", []);
        Concluir(revisor, "ok");
        await a.MensagemAsync(m => m.Contains("aguarda sua decisão"));

        Assert.Equal(1L, await Escalar(banco, "SELECT count(*) FROM orquestracao.checkpoints_de_continuidade " +
            $"WHERE motivo = {(int)MotivoDoCheckpoint.ErroDeLimite} AND papel_de_origem = 'impl-codex' AND papel_de_destino = 'impl-claude'"));
        // A etapa interrompida falhou pelo limite; a execução não, e nenhuma etapa ficou com dois escritores.
        Assert.Equal(1L, await Escalar(banco, $"SELECT count(*) FROM orquestracao.etapas_da_execucao WHERE estado = {(int)EstadoDaEtapa.Falhou}"));
        Assert.Equal(EstadoDaExecucao.AguardandoAprovacao, (await ExecucaoAsync(a.Provider, long.Parse(codigo[1..]))).Estado);
        Assert.Equal(1L, await Escalar(banco, "SELECT count(*) FROM orquestracao.continuidades_da_execucao " +
            "WHERE papel_ativo = 'impl-claude' AND trocas = 1 AND array_length(saturacoes, 1) = 1"));
    }

    // Os dois no limiar: pausa durável sem nenhum processo, sem consumir tentativas; quando a cota volta, o roteiro
    // retoma sozinho pelo implementador preferido.
    [PostgreSqlFact]
    public async Task AmbosNoLimiarPausamERetomamQuandoACotaVolta()
    {
        await using var banco = await FilaAsync();
        var cotas = new CotasFalsas();
        cotas.Definir(AgentKind.Claude, 99);
        cotas.Definir(AgentKind.Codex, 100);
        await using var a = await AmbienteComCotasAsync(banco, cotas);
        var codigo = await RoteiroComContinuidadeAsync(a, "impl-claude", "impl-claude,impl-codex");

        var pausa = await a.MensagemAsync(m => m.Contains($"Roteiro {codigo} pausado aguardando cota"));
        Assert.Contains("retomada automática", pausa);
        Assert.Empty(a.Drivers.Created);
        Assert.Equal(EstadoDaExecucao.Pendente, (await ExecucaoAsync(a.Provider, long.Parse(codigo[1..]))).Estado);
        Assert.Equal(1L, await Escalar(banco, "SELECT count(*) FROM orquestracao.continuidades_da_execucao " +
            $"WHERE estado = {(int)EstadoDaContinuidade.AguardandoCota} AND aguardando_ate > now()"));
        Assert.Equal(1L, await Escalar(banco, "SELECT count(*) FROM orquestracao.trabalhos_da_fila " +
            $"WHERE estado = {(int)EstadoDoTrabalho.Pendente} AND disponivel_em > now() AND tentativas = 0"));
        Assert.Contains("Pausado aguardando cota", await a.Send($"/execucao {codigo}", 30));

        // Reconsulta sem recuperação: continua pausado e não repete o aviso nem o checkpoint.
        await ReconsultarAsync(a, banco);
        await Eventually(() => cotas.Leituras >= 4);
        await Task.Delay(300);
        Assert.Empty(a.Drivers.Created);
        Assert.Equal(1L, await Escalar(banco, "SELECT count(*) FROM orquestracao.checkpoints_de_continuidade"));

        cotas.Definir(AgentKind.Claude, 10);
        await ReconsultarAsync(a, banco);
        Assert.Contains("retomado", await a.MensagemAsync(m => m.Contains($"Roteiro {codigo} retomado")));
        var claude = await a.DriverAsync(c => c.StartsWith("turn:Tarefa do grupo eng para o papel impl-claude"));
        Assert.Same(AgentDriverCapabilities.Claude, claude.Capabilities);
        Assert.Single(a.Drivers.Created);
        Assert.Equal(1L, await Escalar(banco, "SELECT count(*) FROM orquestracao.continuidades_da_execucao " +
            $"WHERE estado = {(int)EstadoDaContinuidade.Ativa} AND papel_ativo = 'impl-claude' AND trocas = 0"));
    }

    // Claude para por limite no meio da implementação com o Codex também saturado: pausa com checkpoint e a worktree
    // fora da capacidade. O Worker reinicia (processador e executor novos, outro boot). O Codex recupera primeiro e
    // continua a implementação da mesma worktree e branch, a partir do checkpoint gravado antes do reinício.
    [PostgreSqlFact]
    public async Task RetomadaDepoisDeReinicioContinuaAMesmaWorktreeComOutroImplementador()
    {
        await using var banco = await FilaAsync();
        var cotas = new CotasFalsas();
        cotas.Definir(AgentKind.Codex, 99);
        await using var a = await AmbienteComCotasAsync(banco, cotas);
        var codigo = await RoteiroComContinuidadeAsync(a, "impl-claude", "impl-claude,impl-codex");
        var worktree = Path.Combine(a.RaizDasWorktrees, "first", codigo);

        var claude = await a.DriverAsync(c => c.StartsWith("turn:Tarefa do grupo eng para o papel impl-claude"));
        File.WriteAllText(Path.Combine(worktree, "c.txt"), "início\n");
        var branch = RepositorioGitDeTeste.Git(worktree, "rev-parse", "--abbrev-ref", "HEAD");
        cotas.Definir(AgentKind.Claude, 99);
        claude.Emit(new TurnCompletedEvent(AgentTurnOutcome.Failed, "Claude AI usage limit reached|1764597600"));
        var pausa = await a.MensagemAsync(m => m.Contains($"Roteiro {codigo} pausado aguardando cota"));
        Assert.Contains("1 arquivo(s) alterado(s) preservado(s)", pausa);
        Assert.Equal(1L, await Escalar(banco, "SELECT count(*) FROM orquestracao.reservas_de_worktree " +
            $"WHERE estado = {(int)EstadoDaReservaDeWorktree.AguardandoDecisao}"));

        await a.ReiniciarProcessadorAsync();
        cotas.Definir(AgentKind.Codex, 20);
        await ReconsultarAsync(a, banco);

        var codex = await a.DriverAsync(c => c.StartsWith("turn:Tarefa do grupo eng para o papel impl-codex"), claude);
        Assert.Same(AgentDriverCapabilities.Codex, codex.Capabilities);
        Assert.Equal((true, worktree), (codex.StartOptions!.EscritaConfinada, codex.StartOptions.WorkingDirectory));
        var prompt = codex.Calls.Single(c => c.StartsWith("turn:"));
        Assert.Contains("\"c.txt\"", prompt);
        Assert.Contains("estava com o papel impl-claude", prompt);
        Assert.Equal("início\n", File.ReadAllText(Path.Combine(worktree, "c.txt")));
        Assert.Equal(branch, RepositorioGitDeTeste.Git(worktree, "rev-parse", "--abbrev-ref", "HEAD"));
        Assert.Contains("troca de implementador impl-claude → impl-codex",
            await a.MensagemAsync(m => m.Contains("troca de implementador")));
        Assert.Equal(1L, await Escalar(banco, "SELECT count(*) FROM orquestracao.reservas_de_worktree " +
            $"WHERE estado = {(int)EstadoDaReservaDeWorktree.Pronta}"));
        Assert.Equal(2L, await Escalar(banco, "SELECT count(*) FROM orquestracao.checkpoints_de_continuidade"));
        Concluir(codex, "Concluído.");
        Assert.True((await a.DriverAsync(c => c.StartsWith("turn:Revisão da rodada 0"), codex)).StartOptions!.LeituraConfinada);
    }

    // Leitura indisponível não é zero nem autorização: sem leitura confiável de ninguém, o roteiro pausa sem processo.
    [PostgreSqlFact]
    public async Task LeituraIndisponivelPausaEmVezDeAutorizarEscrita()
    {
        await using var banco = await FilaAsync();
        var cotas = new CotasFalsas();
        cotas.Falhar(AgentKind.Claude);
        cotas.Falhar(AgentKind.Codex);
        await using var a = await AmbienteComCotasAsync(banco, cotas);
        var codigo = await RoteiroComContinuidadeAsync(a, "impl-claude", "impl-claude,impl-codex");
        var pausa = await a.MensagemAsync(m => m.Contains($"Roteiro {codigo} pausado aguardando cota"));
        Assert.Contains("cota indisponível", pausa);
        Assert.Empty(a.Drivers.Created);
    }

    private static async Task<Ambiente> AmbienteComCotasAsync(Banco banco, CotasFalsas cotas)
    {
        var a = await Ambiente.CriarAsync(banco, confinamento: SandboxDeSoTests.ClaudeAutorizado,
            configurar: s => s.Replace(ServiceDescriptor.Singleton<IUsageQuotaReader>(cotas)));
        a.Monitoramento = _ => TimeSpan.FromMilliseconds(100);
        await a.IniciarAsync();
        return a;
    }

    // Grupo com dois implementadores (Claude e Codex) e um revisor Codex somente leitura, ativado, e o pedido.
    private static async Task<string> RoteiroComContinuidadeAsync(Ambiente a, string implementador, string ordem)
    {
        Assert.Contains("criado (v1)", await a.Send(CriarClaudeDev, 1));
        Assert.Contains("criado (v1)", await a.Send(CriarDev, 2));
        Assert.Contains("criado (v1)", await a.Send(CriarRev, 3));
        var criado = await a.Send($"/grupo criar eng roteiro=implementar:{implementador},revisar:rev,corrigir:{implementador}," +
            $"aprovar rodadas=1 repos=@first continuidade={ordem}\nimpl-claude=claude-dev escrita\nimpl-codex=codex-dev escrita\n" +
            "rev=codex-rev: revisa", 4);
        Assert.Contains("Grupo eng criado (v1)", criado);
        Assert.Contains($"Continuidade por cota: {ordem.Replace(",", " → ")}", criado + await a.Send("/grupo ver eng", 5));
        var comando = criado.Split('\n').Single(l => l.StartsWith("Para usá-la", StringComparison.Ordinal));
        Assert.Contains("v1 ativada", await a.Send(comando[comando.IndexOf("/grupo ativar", StringComparison.Ordinal)..], 6));
        return Regex.Match(await a.Send("/grupo eng @first crie o endpoint de saúde", 10), @"E\d+").Value;
    }

    // O tempo da pausa passa: o trabalho em espera fica disponível agora e o processador é acordado.
    private static async Task ReconsultarAsync(Ambiente a, Banco banco)
    {
        await Executar(banco, "UPDATE orquestracao.trabalhos_da_fila SET disponivel_em = now() - interval '1 second' " +
            $"WHERE estado = {(int)EstadoDoTrabalho.Pendente}");
        a.Sinal.Sinalizar();
    }

    // Cotas das CLIs como o leitor da AD-31 as devolveria: sessão (o percentual definido) e semana em 5%. Lidas no relógio dado (o do
    // sistema, se nenhum): com o relógio do ledger adiantado, a leitura não fica velha.
    private sealed class CotasFalsas(TimeProvider? relogio = null) : IUsageQuotaReader
    {
        private readonly ConcurrentDictionary<AgentKind, decimal?> sessoes = new();
        private int leituras;

        public int Leituras => Volatile.Read(ref leituras);

        public void Definir(AgentKind agente, decimal sessao) => sessoes[agente] = sessao;

        public void Falhar(AgentKind agente) => sessoes[agente] = null;

        public Task<UsageReport> ReadAsync(AgentKind agent, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref leituras);
            var sessao = sessoes.GetValueOrDefault(agent, 10m);
            if (sessao is null) throw new UsageQueryException(UsageQueryFailure.Timeout, "A consulta de cota expirou.");
            var agora = (relogio ?? TimeProvider.System).GetUtcNow();
            return Task.FromResult(new UsageReport(agent, agora,
                QuotaMetric.Of(new QuotaWindow(sessao.Value, agora.AddHours(2), TimeSpan.FromHours(5))),
                QuotaMetric.Of(new QuotaWindow(5, agora.AddDays(3), TimeSpan.FromDays(7))), []));
        }
    }
}
