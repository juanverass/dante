using Dante.Application.Execucoes;
using Dante.Application.IntegracaoDeCi;
using Dante.Domain.Agentes;
using Dante.Domain.Execucoes;
using Dante.Worker.Sessions;
using static Dante.Tests.FilaDuravelPostgreSqlTests;

namespace Dante.Tests;

// #450 (AD-142) de ponta a ponta: a esteira recupera, com limite, o que parou por rodadas esgotadas, fim da sessão ou reinício.
public sealed partial class RoteiroPelaFilaEndToEndTests
{
    private const string MortaNoPrazo = "O processo do Claude encerrou inesperadamente (código 143).";

    // O caso das E8, E10 e E12 do piloto: bloqueada com o build anterior, retomada pelo dono depois da troca.
    [PostgreSqlFact]
    public async Task RodadasEsgotadasGanhamRodadaAdicionalAteAPrEOLimiteVale()
    {
        await using var banco = await FilaAsync();
        await using var e = await EsteiraDeTeste.CriarAsync(banco, rodadas: 1);
        e.Issue(7, "Única");
        var autorizacao = await e.AutorizarAsync();
        var primeiro = await e.EscreverAsync("turn:Tarefa do grupo", "a\n");
        await e.RevisarAsync("requer_correcoes", "falta b");
        await e.EscreverAsync("turn:Rodada de correção 1", "ab\n");
        await e.RevisarAsync("requer_correcoes", "falta c");
        // Sem limite configurado, para como sempre.
        await e.AteAsync(async () => (await e.IssuesAsync(autorizacao)).Single().Estado == EstadoDaIssueDaEsteira.AguardandoPessoa);
        Assert.Contains("Limite de 1 rodada(s)", (await e.IssuesAsync(autorizacao)).Single().Motivo);

        e.Limites = new(RodadasAdicionais: 1);
        var codigo = e.Implementados.First();
        await e.ServicoAsync(s => s.RetomarAsync(DonoDaEsteira, codigo));
        var adicional = await e.EscreverAsync("turn:Rodada de correção 2", "abc\n");
        Assert.Equal(primeiro.StartOptions!.WorkingDirectory, adicional.StartOptions!.WorkingDirectory);
        Assert.Contains("falta c", adicional.Calls.Single(c => c.StartsWith("turn:")));
        // O corretor vê também o que as rodadas anteriores pediram (#471).
        Assert.Contains("\"itens\":[\"falta b\"]", adicional.Calls.Single(c => c.StartsWith("turn:")));
        // A rodada adicional não aprova nada: o revisor pode pedir outra, e o limite já foi usado.
        await e.RevisarAsync("requer_correcoes", "falta d");
        await e.AteAsync(async () => (await e.IssuesAsync(autorizacao)).Single().Estado == EstadoDaIssueDaEsteira.AguardandoPessoa);
        Assert.Empty(e.GitHub.Prs);
        // O motivo conta as rodadas feitas, não o limite do grupo (#487).
        Assert.Contains("Limite de 2 rodada(s)", (await e.IssuesAsync(autorizacao)).Single().Motivo);

        // Outra instância da esteira conta pelo ledger: com limite 2, resta uma.
        e.Limites = new(RodadasAdicionais: 2);
        await e.ReiniciarAsync();
        await e.ServicoAsync(s => s.RetomarAsync(DonoDaEsteira, codigo));
        await e.EscreverAsync("turn:Rodada de correção 3", "abcd\n");
        await e.AteAsync(() => e.Revisando().Length == 1);
        var ultima = e.Revisando().Single().Calls.Single(c => c.StartsWith("turn:"));
        Assert.Contains(Dante.Worker.Execucoes.ExecutorDeRoteirosDaFila.CriterioDaRevisao, ultima);
        Assert.All(new[] { "falta b", "falta c", "falta d" }, item => Assert.Contains($"\"itens\":[\"{item}\"]", ultima));
        await e.RevisarAsync("aprovado", "ok");
        await e.AteAsync(() => e.GitHub.Prs.Count == 1);
        e.Ci.Estado = EstadoDoCheckDeCi.Sucesso;
        await e.AteAsync(async () => (await e.IssuesAsync(autorizacao)).Single().Estado == EstadoDaIssueDaEsteira.Entregue);
        Assert.Equal(2L, await EventosAsync(banco, TipoDeEventoDeOrquestracao.RodadaAdicionalConcedida));
        Assert.Equal(1L, await Escalar(banco, "SELECT count(*) FROM orquestracao.execucoes"));
        Assert.Single(e.GitHub.Issues[7].Comentarios, c => c.ToString().Contains("reivindicada"));
    }

    [PostgreSqlFact]
    public async Task RevisorQueBloqueouOuConteudoAlteradoNaoGanhamRodadaAdicional()
    {
        await using var banco = await FilaAsync();
        await using var e = await EsteiraDeTeste.CriarAsync(banco, rodadas: 1);
        e.Limites = new(RodadasAdicionais: 3);
        e.Issue(7, "Bloqueada pelo revisor");
        var autorizacao = await e.AutorizarAsync();
        await e.EscreverAsync("turn:Tarefa do grupo", "a\n");
        await e.RevisarAsync("bloqueado", "não sei avaliar");
        await e.AteAsync(async () => (await e.IssuesAsync(autorizacao)).Single().Estado == EstadoDaIssueDaEsteira.AguardandoPessoa);
        Assert.Contains("revisor bloqueou", (await e.IssuesAsync(autorizacao)).Single().Motivo);

        e.Issue(8, "Alterada depois da revisão");
        var escrita = await e.EscreverAsync("turn:Tarefa do grupo", "a\n");
        await e.RevisarAsync("requer_correcoes", "falta b");
        await e.EscreverAsync("turn:Rodada de correção 1", "ab\n");
        e.Limites = new();
        await e.RevisarAsync("requer_correcoes", "falta c");
        async Task<IssueDaEsteiraDto> Oito() => (await e.IssuesAsync(autorizacao)).Single(i => i.Issue == 8);
        await e.AteAsync(async () => (await Oito()).Estado == EstadoDaIssueDaEsteira.AguardandoPessoa);
        File.WriteAllText(Path.Combine(escrita.StartOptions!.WorkingDirectory, "a.txt"), "mexido por fora\n");
        e.Limites = new(RodadasAdicionais: 3);
        await e.ServicoAsync(s => s.RetomarAsync(DonoDaEsteira, Path.GetFileName(escrita.StartOptions.WorkingDirectory)));
        await e.AteAsync(async () => (await Oito()).Estado == EstadoDaIssueDaEsteira.AguardandoPessoa);
        Assert.Contains("mudou depois da revisão", (await Oito()).Motivo);
        Assert.Equal(0L, await EventosAsync(banco, TipoDeEventoDeOrquestracao.RodadaAdicionalConcedida));
    }

    // O caso das E9 e E14: o sandbox encerra a sessão no prazo, com trabalho na worktree.
    [PostgreSqlFact]
    public async Task SessaoEncerradaNoPrazoContinuaNaMesmaWorktreeAteOLimite()
    {
        await using var banco = await FilaAsync();
        await using var e = await EsteiraDeTeste.CriarAsync(banco);
        e.Limites = new(RetomadasDeEscrita: 1);
        e.Issue(7, "Longa");
        var autorizacao = await e.AutorizarAsync();
        await e.AteAsync(() => e.Implementando().Length == 1);
        var primeira = e.Implementando().Single();
        var pasta = primeira.StartOptions!.WorkingDirectory;
        File.WriteAllText(Path.Combine(pasta, "parcial.txt"), "metade\n");
        primeira.Crash(new AgentProtocolException(MortaNoPrazo));

        // Uma leitura só: a primeira sai da lista a qualquer momento.
        await e.AteAsync(() => e.Implementando() is [var outra] && outra != primeira);
        var segunda = e.Implementando().Single();
        Assert.Equal(pasta, segunda.StartOptions!.WorkingDirectory);
        Assert.Contains("Retomada: a sessão anterior", segunda.Calls.Single(c => c.StartsWith("turn:")));
        Assert.DoesNotContain("Retomada: a sessão anterior", primeira.Calls.Single(c => c.StartsWith("turn:")));
        Assert.Equal("metade\n", File.ReadAllText(Path.Combine(pasta, "parcial.txt")));
        File.WriteAllText(Path.Combine(pasta, "resto.txt"), "metade\n");
        Concluir(segunda, "Feito.");
        await e.RevisarAsync("aprovado", "ok");
        await e.AteAsync(() => e.GitHub.Prs.Count == 1);
        // Lido do commit publicado: entregue sem esperar o CI (#497, AD-163), a worktree pode já ter sido limpa.
        var publicado = e.GitHub.Prs.Single().Head;
        Assert.Equal("parcial.txt\nresto.txt",
            RepositorioGitDeTeste.Git(e.GitHub.RemotoGit!, "diff", "--name-only", publicado + "~1", publicado));
        await e.AteAsync(async () => (await e.IssuesAsync(autorizacao)).Single().Estado == EstadoDaIssueDaEsteira.Entregue);
        Assert.Single(e.GitHub.Issues[7].Comentarios, c => c.ToString().Contains("reivindicada"));

        // Na próxima, a segunda morte passa do limite: falha definitiva, com a worktree preservada.
        e.Issue(8, "Nunca termina");
        for (var i = 0; i < 2; i++)
        {
            await e.AteAsync(() => e.Implementando().Length == 1);
            var viva = e.Implementando().Single();
            pasta = viva.StartOptions!.WorkingDirectory;
            File.WriteAllText(Path.Combine(pasta, "parcial.txt"), $"{i}\n");
            viva.Crash(new AgentProtocolException(MortaNoPrazo));
            await e.AteAsync(() => viva.Disposed);
        }
        await e.AteAsync(async () => (await e.IssuesAsync(autorizacao)).Single(i => i.Issue == 8).Estado == EstadoDaIssueDaEsteira.Encerrada);
        Assert.Equal("1\n", File.ReadAllText(Path.Combine(pasta, "parcial.txt")));
        Assert.Equal(2L, await EventosAsync(banco, TipoDeEventoDeOrquestracao.EscritaRetomada));
    }

    // #494 (AD-158), o caso das E56 e E62 do piloto: a escrita falha com o limite de 5 horas do Claude, com trabalho na worktree. A
    // esteira retoma a escrita na mesma worktree, mas a sessão só abre quando a conta volta: até lá, o trabalho espera na fila com a
    // cota e o reset lidos no motivo, antes e depois do reinício. O limite de retomadas vale como para o fim de sessão.
    [PostgreSqlFact]
    public async Task LimiteDeCincoHorasRetomaAEscritaDepoisDoResetAteOLimite()
    {
        await using var banco = await FilaAsync();
        await using var e = await EsteiraDeTeste.CriarAsync(banco);
        e.Limites = new(RetomadasDeEscrita: 1);
        e.Issue(7, "Interrompida pela cota");
        var autorizacao = await e.AutorizarAsync();
        await e.AteAsync(() => e.Implementando().Length == 1);
        var primeira = e.Implementando().Single();
        var pasta = primeira.StartOptions!.WorkingDirectory;
        File.WriteAllText(Path.Combine(pasta, "parcial.txt"), "metade\n");
        e.Cotas.Definir(AgentKind.Claude, 100);
        primeira.Emit(new TurnCompletedEvent(AgentTurnOutcome.Failed, LimiteDeCincoHoras));

        // Retomada concedida, mas nenhuma sessão nova com a conta saturada: o motivo da espera diz a cota e o reset lido.
        await e.AteAsync(async () => await EventosAsync(banco, TipoDeEventoDeOrquestracao.EscritaRetomada) == 1);
        await e.AteAsync(async () => await MotivoDaEsperaAsync(banco) is { } motivo && motivo.Contains("reset em"));
        var espera = await MotivoDaEsperaAsync(banco);
        Assert.Contains("a conta Claude atingiu o limite do provider: cota 100% em sessão (limiar 95%), reset em ", espera);
        for (var i = 0; i < 3; i++) await e.VoltaAsync();
        Assert.Single(e.A.Drivers.Created, d => d.Calls.Any(c => c.StartsWith("turn:Tarefa do grupo")));

        // Reinício do Worker (troca de build) com a cota ainda saturada: a admissão por cota segue segurando o passo.
        e.A.Contas = new ControleDeContas(new Dictionary<AgentKind, OpcoesDaConta>
        {
            [AgentKind.Claude] = new(2), [AgentKind.Codex] = new(1)
        }, e.Cotas);
        await e.A.ReiniciarProcessadorAsync();
        await e.AteAsync(async () => await MotivoDaEsperaAsync(banco) is { } motivo && motivo.StartsWith("conta Claude: 100% em sessão"));
        Assert.Single(e.A.Drivers.Created, d => d.Calls.Any(c => c.StartsWith("turn:Tarefa do grupo")));

        // Depois do reset, a escrita continua na mesma worktree, com o trabalho parcial.
        e.Cotas.Definir(AgentKind.Claude, 10);
        await e.AteAsync(() => e.Implementando() is [var outra] && outra != primeira);
        var segunda = e.Implementando().Single();
        Assert.Equal(pasta, segunda.StartOptions!.WorkingDirectory);
        Assert.Contains("Retomada: a sessão anterior", segunda.Calls.Single(c => c.StartsWith("turn:")));
        Assert.Equal("metade\n", File.ReadAllText(Path.Combine(pasta, "parcial.txt")));

        // Outro limite passa do limite de retomadas: falha definitiva, com a worktree preservada.
        File.WriteAllText(Path.Combine(pasta, "parcial.txt"), "mais\n");
        segunda.Emit(new TurnCompletedEvent(AgentTurnOutcome.Failed, LimiteDeCincoHoras));
        await e.AteAsync(async () => (await e.IssuesAsync(autorizacao)).Single().Estado == EstadoDaIssueDaEsteira.Encerrada);
        Assert.Equal(1L, await EventosAsync(banco, TipoDeEventoDeOrquestracao.EscritaRetomada));
        Assert.Equal("mais\n", File.ReadAllText(Path.Combine(pasta, "parcial.txt")));
    }

    [PostgreSqlFact]
    public async Task FalhaDoTrabalhoOuSemAutorizacaoEmVigorNaoEhRetomada()
    {
        await using var banco = await FilaAsync();
        await using var e = await EsteiraDeTeste.CriarAsync(banco);
        e.Limites = new(5, 5);
        e.Issue(7, "Falha comum");
        var autorizacao = await e.AutorizarAsync();
        await e.AteAsync(() => e.Implementando().Length == 1);
        var viva = e.Implementando().Single();
        File.WriteAllText(Path.Combine(viva.StartOptions!.WorkingDirectory, "a.txt"), "x\n");
        viva.Emit(new TurnCompletedEvent(AgentTurnOutcome.Failed, "erro que ninguém conhece"));
        await e.AteAsync(async () => (await e.IssuesAsync(autorizacao)).Single().Estado == EstadoDaIssueDaEsteira.Encerrada);

        e.Issue(8, "Pausada");
        await e.AteAsync(() => e.Implementando().Length == 1);
        viva = e.Implementando().Single();
        File.WriteAllText(Path.Combine(viva.StartOptions!.WorkingDirectory, "a.txt"), "x\n");
        await e.AutorizacoesAsync(s => s.RevogarAsync(DonoDaEsteira, autorizacao, null));
        viva.Crash(new AgentProtocolException(MortaNoPrazo));
        await e.AteAsync(() => viva.Disposed);
        await e.AteAsync(async () => (await e.IssuesAsync(autorizacao)).Single(i => i.Issue == 8).Estado != EstadoDaIssueDaEsteira.EmAndamento);
        for (var i = 0; i < 3; i++) await e.VoltaAsync();
        Assert.Empty(e.Implementando());
        Assert.Equal(0L, await EventosAsync(banco, TipoDeEventoDeOrquestracao.EscritaRetomada));
    }

    // Reinício do Worker durante a escrita: a etapa fica Interrompida, e a esteira a continua sem confirmação.
    [PostgreSqlFact]
    public async Task EscritaInterrompidaPeloReinicioContinuaSemRepetirOClaim()
    {
        await using var banco = await FilaAsync();
        await using var e = await EsteiraDeTeste.CriarAsync(banco);
        e.Limites = new(RetomadasDeEscrita: 1);
        e.Issue(7, "Única");
        var autorizacao = await e.AutorizarAsync();
        await e.AteAsync(() => e.Implementando().Length == 1);
        var primeira = e.Implementando().Single();
        var pasta = primeira.StartOptions!.WorkingDirectory;
        File.WriteAllText(Path.Combine(pasta, "parcial.txt"), "metade\n");
        await e.A.ReiniciarProcessadorAsync();
        await e.ReiniciarAsync();

        await e.AteAsync(() => e.Implementando().Any(d => d != primeira));
        var segunda = e.Implementando().Single(d => d != primeira);
        Assert.Equal(pasta, segunda.StartOptions!.WorkingDirectory);
        Assert.Contains("Retomada: a sessão anterior", segunda.Calls.Single(c => c.StartsWith("turn:")));
        Concluir(segunda, "Feito.");
        await e.RevisarAsync("aprovado", "ok");
        await e.AteAsync(() => e.GitHub.Prs.Count == 1);
        Assert.Single(e.GitHub.Issues[7].Comentarios, c => c.ToString().Contains("reivindicada"));
        Assert.Equal(1L, await Escalar(banco, "SELECT count(*) FROM orquestracao.execucoes"));
        // A mesma execução segue até a revisão, sem esperar o CI (#497, AD-163).
        await e.AteAsync(async () => (await e.IssuesAsync(autorizacao)).Single().Estado == EstadoDaIssueDaEsteira.Entregue);
        Assert.Equal(1L, await Escalar(banco, "SELECT count(*) FROM orquestracao.execucoes"));
    }

    private const string LimiteDeCincoHoras = "You've hit your 5-hour limit · resets 2:30am (America/Sao_Paulo)";

    // O motivo gravado no trabalho que espera na fila: é o que a esteira mostra.
    private static async Task<string?> MotivoDaEsperaAsync(Banco banco)
    {
        await using var conexao = new Npgsql.NpgsqlConnection(banco.ConnectionString);
        await conexao.OpenAsync();
        await using var comando = new Npgsql.NpgsqlCommand(
            // Também reivindicado: a volta do teste adianta o trabalho, que passa boa parte do tempo sendo reivindicado e devolvido; o
            // motivo da última devolução continua na linha.
            $"SELECT ultimo_erro FROM orquestracao.trabalhos_da_fila WHERE estado IN ({(int)EstadoDoTrabalho.Pendente}, {(int)EstadoDoTrabalho.Reivindicado}) " +
            "ORDER BY criado_em DESC LIMIT 1", conexao);
        return await comando.ExecuteScalarAsync() as string;
    }

    private static Task<long> EventosAsync(Banco banco, TipoDeEventoDeOrquestracao tipo) =>
        Escalar(banco, $"SELECT count(*) FROM orquestracao.eventos WHERE tipo = {(int)tipo}");
}
