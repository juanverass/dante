using Dante.Application.Execucoes;
using Dante.Application.IntegracaoDeCi;
using Dante.Domain.Execucoes;
using Dante.Worker.Execucoes;
using static Dante.Tests.FilaDuravelPostgreSqlTests;

namespace Dante.Tests;

// #469 (AD-148) de ponta a ponta: disco cheio e validação que não roda são do host. Nada é reivindicado, julgado nem encerrado por isso,
// e tudo segue sozinho quando o host volta.
public sealed partial class RoteiroPelaFilaEndToEndTests
{
    // O caso das #155, #156, #161, #165 e #171 do piloto, assumidas e encerradas em três minutos.
    [PostgreSqlFact]
    public async Task SemDiscoNadaEhReivindicadoNemFalhaEComDiscoSegueSemComando()
    {
        await using var banco = await FilaAsync();
        await using var e = await EsteiraDeTeste.CriarAsync(banco);
        e.Issue(7, "Única");
        e.Espaco.Cheio = true;
        var autorizacao = await e.AutorizarAsync();
        for (var i = 0; i < 4; i++) await e.VoltaAsync();
        Assert.Contains("Sem espaço em disco", e.Servico.Selecoes.Single().Motivo);
        Assert.Empty(e.GitHub.Escritas);
        Assert.Equal(0L, await Escalar(banco, "SELECT count(*) FROM orquestracao.execucoes"));

        e.Espaco.Cheio = false;
        var claude = await e.EscreverAsync("turn:Tarefa do grupo", "a\n");
        // O disco acaba com a revisão pronta para começar: ela espera, com o motivo à vista, e nenhuma sessão abre.
        await e.RevisarAsync("aprovado", "ok");
        e.Espaco.Cheio = true;
        for (var i = 0; i < 4; i++) await e.VoltaAsync();
        var parada = (await e.IssuesAsync(autorizacao)).Single();
        Assert.Equal(EstadoDaIssueDaEsteira.EmAndamento, parada.Estado);
        Assert.Contains("Sem espaço em disco", parada.Motivo);
        Assert.Empty(e.GitHub.Prs);

        e.Espaco.Cheio = false;
        e.Ci.Estado = EstadoDoCheckDeCi.Sucesso;
        await e.AteAsync(async () => (await e.IssuesAsync(autorizacao)).Single().Estado == EstadoDaIssueDaEsteira.Entregue);
        Assert.Equal(2, e.A.Drivers.Created.Count(d => d.Calls.Any(c => c.StartsWith("turn:"))));
        Assert.True(claude.Disposed);
    }

    [PostgreSqlFact]
    public async Task DiscoCheioNaFilaNaoAbreSessaoNemGastaTentativa()
    {
        await using var banco = await FilaAsync();
        await using var e = await EsteiraDeTeste.CriarAsync(banco);
        e.Issue(7, "Única");
        var autorizacao = await e.AutorizarAsync();
        await e.AteAsync(() => e.Implementando().Length == 1);
        e.Espaco.Cheio = true;
        var claude = e.Implementando().Single();
        File.WriteAllText(Path.Combine(claude.StartOptions!.WorkingDirectory, "a.txt"), "a\n");
        Concluir(claude, "Feito.");
        // O motivo fica gravado desde a devolução. O estado não serve: cada volta adianta a espera, e o trabalho pode ser visto já
        // reivindicado de novo todas as vezes.
        await e.AteAsync(async () => await Escalar(banco, "SELECT count(*) FROM orquestracao.trabalhos_da_fila WHERE " +
            "ultimo_erro LIKE 'Sem espaço%'") == 1);
        for (var i = 0; i < 8; i++) { await e.VoltaAsync(); await Task.Delay(50); }
        Assert.Empty(e.Revisando());
        Assert.Equal(0L, await Escalar(banco, "SELECT count(*) FROM orquestracao.trabalhos_da_fila WHERE tentativas > 1"));
        e.Espaco.Cheio = false;
        await e.RevisarAsync("aprovado", "ok");
        await e.AteAsync(() => e.GitHub.Prs.Count == 1);
        // Aberta a PR, a Issue vai à revisão sem esperar o CI (#497, AD-163) e sem chamar o dono.
        await e.AteAsync(async () => (await e.IssuesAsync(autorizacao)).Single().Estado == EstadoDaIssueDaEsteira.Entregue);
    }

    // O Git não cria a worktree porque o disco acabou depois da conferência: a reserva fica, e a tentativa seguinte termina a criação.
    [PostgreSqlFact]
    public async Task CriacaoDaWorktreeInterrompidaPeloDiscoTerminaDepois()
    {
        await using var banco = await FilaAsync();
        await using var e = await EsteiraDeTeste.CriarAsync(banco);
        e.Issue(7, "Única");
        var autorizacao = await e.AutorizarAsync();
        // Um arquivo no lugar do diretório do projeto faz a criação falhar; a medida do disco diz a causa.
        Directory.CreateDirectory(e.A.RaizDasWorktrees);
        var lugar = Path.Combine(e.A.RaizDasWorktrees, "first");
        await File.WriteAllTextAsync(lugar, "");
        e.Espaco.EncheNaCriacao = true;
        await e.AteAsync(async () => await Escalar(banco, "SELECT count(*) FROM orquestracao.reservas_de_worktree WHERE " +
            $"estado = {(int)EstadoDaReservaDeWorktree.Reservada}") == 1 && e.Espaco.Cheio);
        for (var i = 0; i < 3; i++) { await e.VoltaAsync(); await Task.Delay(50); }
        Assert.Equal(EstadoDaIssueDaEsteira.EmAndamento, (await e.IssuesAsync(autorizacao)).Single().Estado);

        e.Espaco.EncheNaCriacao = false;
        File.Delete(lugar);
        e.Espaco.Cheio = false;
        await e.EscreverAsync("turn:Tarefa do grupo", "a\n");
        await e.RevisarAsync("aprovado", "ok");
        await e.AteAsync(() => e.GitHub.Prs.Count == 1);
        Assert.Equal(1L, await Escalar(banco, "SELECT count(*) FROM orquestracao.reservas_de_worktree"));
    }

    // Encaminhar a Issue é o que solta a worktree: com o disco cheio, esse passo não pode esperar por disco.
    [PostgreSqlFact]
    public async Task ComDiscoCheioAPrAbertaSegueATeLiberarAWorktree()
    {
        await using var banco = await FilaAsync();
        await using var e = await EsteiraDeTeste.CriarAsync(banco);
        e.Issue(7, "Única");
        var autorizacao = await e.AutorizarAsync();
        var claude = await e.EscreverAsync("turn:Tarefa do grupo", "a\n");
        // O disco acaba no instante em que a PR é criada, antes do encaminhamento: encaminhar, entregar e liberar a worktree seguem sem
        // disco e sem o CI, que nunca começa.
        e.GitHub.AoCriarPr = _ => e.Espaco.Cheio = true;
        await e.RevisarAsync("aprovado", "ok");
        await e.AteAsync(async () => (await e.IssuesAsync(autorizacao)).Single().Estado == EstadoDaIssueDaEsteira.Entregue);
        Assert.True(e.Espaco.Cheio);
        Assert.Single(e.GitHub.Prs);
        Assert.Equal(["status:review"], e.GitHub.Issues[7].Labels.Where(l => l.StartsWith("status:", StringComparison.Ordinal)));
        await e.AteAsync(() => !Directory.Exists(claude.StartOptions!.WorkingDirectory));
        Assert.True(e.Espaco.Cheio);
    }

    // O caso da E35: o revisor foi chamado seis vezes sem ninguém saber se o código compilava.
    [PostgreSqlFact]
    public async Task RevisorSoEhChamadoDepoisQueAValidacaoRoda()
    {
        await using var banco = await FilaAsync();
        await using var e = await EsteiraDeTeste.CriarAsync(banco);
        e.Issue(7, "Única");
        e.Validacao.Situacao = SituacaoDaValidacao.Indisponivel;
        var autorizacao = await e.AutorizarAsync();
        await e.EscreverAsync("turn:Tarefa do grupo", "a\n");
        await e.AteAsync(async () => (await e.IssuesAsync(autorizacao)).Single().Motivo?.Contains(ExecutorDeRoteirosDaFila.EsperandoValidacao) == true);
        Assert.Empty(e.Revisando());
        // A espera cresce pelo ledger: voltas seguidas não repetem a validação.
        var chamadas = e.Validacao.Chamadas;
        for (var i = 0; i < 5; i++) { await e.VoltaAsync(); await Task.Delay(50); }
        Assert.Equal(chamadas, e.Validacao.Chamadas);

        e.Validacao.Situacao = SituacaoDaValidacao.Aprovada;
        e.Ledger.Fixar(DateTimeOffset.UtcNow);
        await Executar(banco, $"UPDATE orquestracao.eventos SET ocorrido_em = ocorrido_em - interval '2 hours' WHERE tipo = {(int)TipoDeEventoDeOrquestracao.ArtefatoValidado}");
        e.Ledger.Soltar();
        await e.AteAsync(() => e.Revisando().Length == 1);
        Assert.Contains("ambiente isolado: aprovado", e.Revisando().Single().Calls.Single(c => c.StartsWith("turn:")));
        await e.RevisarAsync("aprovado", "ok");
        await e.AteAsync(() => e.GitHub.Prs.Count == 1);
    }

    // O caso das E33, E36, E37 e E38: aprovadas pelo revisor sob o build anterior e paradas à espera de uma pessoa.
    [PostgreSqlTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ResultadoRevisadoSemValidacaoEhValidadoDeNovoESoOMesmoConteudoSegue(bool alterado)
    {
        await using var banco = await FilaAsync();
        await using var e = await EsteiraDeTeste.CriarAsync(banco);
        e.Issue(7, "Única");
        var autorizacao = await e.AutorizarAsync();
        var claude = await e.EscreverAsync("turn:Tarefa do grupo", "a\n");
        await e.AteAsync(() => e.Revisando().Length == 1);
        await e.AutorizacoesAsync(s => s.PausarAsync(DonoDaEsteira, autorizacao, null));
        await e.RevisarAsync("aprovado", "ok");
        await e.AteAsync(async () => await Escalar(banco, "SELECT count(*) FROM orquestracao.pedidos_de_aprovacao WHERE estado = 0") == 1);
        await Executar(banco, "ALTER TABLE orquestracao.eventos DISABLE TRIGGER USER; UPDATE orquestracao.eventos SET " +
            "dados = jsonb_set(dados, '{situacao}', '\"Indisponivel\"'), ocorrido_em = ocorrido_em - interval '2 hours' " +
            $"WHERE tipo = {(int)TipoDeEventoDeOrquestracao.ArtefatoValidado}; ALTER TABLE orquestracao.eventos ENABLE TRIGGER USER");
        if (alterado) File.WriteAllText(Path.Combine(claude.StartOptions!.WorkingDirectory, "a.txt"), "outro\n");
        var antes = e.Validacao.Chamadas;
        await e.AutorizacoesAsync(s => s.RetomarAsync(DonoDaEsteira, autorizacao));
        if (alterado)
        {
            await e.AteAsync(async () => (await e.IssuesAsync(autorizacao)).Single().Estado == EstadoDaIssueDaEsteira.AguardandoPessoa);
            Assert.Contains("mudou depois da revisão", (await e.IssuesAsync(autorizacao)).Single().Motivo);
            Assert.Equal(antes, e.Validacao.Chamadas);
            Assert.Empty(e.GitHub.Prs);
            return;
        }
        await e.AteAsync(() => e.GitHub.Prs.Count == 1);
        Assert.Equal(antes + 1, e.Validacao.Chamadas);
        Assert.Single(e.A.Drivers.Created, d => d.Calls.Any(c => c.StartsWith("turn:Revisão")));
    }

    // 28 worktrees do piloto ficaram no disco depois da entrega. A branch fica; a que tem algo fora do commit também fica.
    [PostgreSqlTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WorktreeEntregueSaiDoDiscoEABranchFica(bool suja)
    {
        await using var banco = await FilaAsync();
        await using var e = await EsteiraDeTeste.CriarAsync(banco);
        e.Issue(7, "Única");
        var autorizacao = await e.AutorizarAsync();
        var claude = await e.EscreverAsync("turn:Tarefa do grupo", "a\n");
        var pasta = claude.StartOptions!.WorkingDirectory;
        var branch = RepositorioGitDeTeste.Git(pasta, "symbolic-ref", "--short", "HEAD");
        e.SegurarEncaminhamento(7);
        await e.RevisarAsync("aprovado", "ok");
        Assert.True(Directory.Exists(pasta));
        await e.AteAsync(() => e.GitHub.Prs.Count == 1);
        // Com a Issue ainda não entregue (parada antes do encaminhamento), a worktree fica.
        await e.AteAsync(async () => (await e.IssuesAsync(autorizacao)).Single().Estado == EstadoDaIssueDaEsteira.AguardandoPessoa);
        for (var i = 0; i < 2; i++) await e.VoltaAsync();
        Assert.True(Directory.Exists(pasta));
        if (suja) File.WriteAllText(Path.Combine(pasta, "depois.txt"), "fora do commit\n");
        e.LiberarEncaminhamento(7);
        var codigo = (await e.IssuesAsync(autorizacao)).Single().Execucao!;
        await e.ServicoAsync(s => s.RetomarAsync(DonoDaEsteira, codigo));
        await e.AteAsync(async () => (await e.IssuesAsync(autorizacao)).Single().Estado == EstadoDaIssueDaEsteira.Entregue);
        for (var i = 0; i < 3; i++) await e.VoltaAsync();

        Assert.Equal(suja, Directory.Exists(pasta));
        Assert.Equal(suja ? 0L : 1L, await Escalar(banco, $"SELECT count(*) FROM orquestracao.reservas_de_worktree WHERE estado = {(int)EstadoDaReservaDeWorktree.Removida}"));
        // O commit publicado continua alcançável no repositório.
        Assert.Equal(e.GitHub.Prs.Single().Head, RepositorioGitDeTeste.Git(e.A.Primeiro, "rev-parse", "refs/heads/" + branch));
    }
}
