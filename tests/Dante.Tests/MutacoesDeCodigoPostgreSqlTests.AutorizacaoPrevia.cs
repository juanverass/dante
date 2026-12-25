using Dante.Application.Execucoes;
using Dante.Application.IntegracaoDeCodigo;
using Dante.Domain.Execucoes;
using Dante.Infrastructure.Contextos;
using Dante.Infrastructure.IntegracaoDeCodigo;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using static Dante.Tests.AprovacaoDeAcaoDominioTests;
using static Dante.Tests.FilaDuravelPostgreSqlTests;

namespace Dante.Tests;

// #369 (AD-97): a autorização prévia no gateway da AD-72, contra PostgreSQL real, GitHub simulado e Git real. Ela só responde
// pelo dono dentro do que ele confirmou; pedido, hash, conferência dos fatos e execução única continuam iguais.
public sealed partial class MutacoesDeCodigoPostgreSqlTests
{
    [PostgreSqlFact]
    public async Task AutorizacaoPreviaAprovaSoOQueCobreEOGatewayExecutaUmaVez()
    {
        github.Issues[7] = new GitHubSimulado.IssueSimulada(7);
        await using var banco = await FilaAsync();
        await using var provider = Provider(banco);
        var autorizacao = await AutorizarAsync(provider, acoes: [CatalogoDeAcoes.ReivindicarIssue.Nome]);
        var raiz = await AssumirAsync(provider, autorizacao, 7);

        var claim = (await Mutacoes(provider, m => m.SolicitarReivindicacaoAsync(DonoDaRaiz, raiz.Id, "@app", 7))).Aprovacao;
        var decisao = await PorAutorizacaoAsync(provider, claim.Id);
        Assert.Equal((DesfechoDaDecisaoDeAcao.Aprovada, autorizacao), (decisao.Desfecho, decisao.Aprovacao!.IdAutorizacaoPrevia));
        Assert.Equal(DesfechoDaDecisaoDeAcao.JaDecidida, (await PorAutorizacaoAsync(provider, claim.Id)).Desfecho);
        Assert.Equal(ResultadoDaExecucaoDeAcao.Executada,
            (await Mutacoes(provider, m => m.ExecutarAprovadaAsync(DonoDaRaiz, claim.Id)))!.Resultado);
        Assert.Equal(ResultadoDaExecucaoDeAcao.NaoAutorizada,
            (await Mutacoes(provider, m => m.ExecutarAprovadaAsync(DonoDaRaiz, claim.Id)))!.Resultado);

        // PR não foi concedida: o pedido continua pendente, e o dono ainda pode decidir pelo hash.
        github.Refs["dante/codex/e1"] = Head;
        var pr = (await Mutacoes(provider, m => m.SolicitarPullRequestAsync(DonoDaRaiz, raiz.Id, "@app", 7, "dante/codex/e1", null))).Aprovacao;
        await Assert.ThrowsAsync<InvalidOperationException>(() => PorAutorizacaoAsync(provider, pr.Id));
        Assert.Empty(github.Prs);
        await Aprovar(provider, pr);
        // Nem por fora da Application: o banco recusa gravar a autorização numa ação que ela não concede.
        var outra = (await CriarAsync(provider, "raiz:" + Guid.NewGuid())).Execucao;
        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await PorAutorizacaoAsync(provider, await PendenteAsync(provider, outra)));
        foreach (var sql in new[]
                 {
                     $"UPDATE orquestracao.aprovacoes_de_acao SET id_autorizacao_previa = '{autorizacao}' WHERE id = '{pr.Id}'",
                     $"UPDATE orquestracao.aprovacoes_de_acao SET estado = 1, canal_do_decisor = canal_do_dono, id_do_decisor = id_do_dono, " +
                     $"decidida_em = criada_em, id_autorizacao_previa = '{autorizacao}' WHERE id_execucao = '{outra.Id}'",
                     "UPDATE orquestracao.autorizacoes_previas SET maximo_de_issues = 50", "DELETE FROM orquestracao.autorizacoes_previas",
                     "UPDATE orquestracao.issues_da_esteira SET issue = 8", "DELETE FROM orquestracao.issues_da_esteira"
                 })
            Assert.Equal(PostgresErrorCodes.RestrictViolation,
                (await Assert.ThrowsAsync<PostgresException>(() => Executar(banco, sql))).SqlState);
    }

    // #423 (AD-134): a releitura atual da autorização vê a revogação gravada por outro escopo, mesmo com a entidade já rastreada
    // pela unidade deste (que continua mostrando o estado lido antes).
    [PostgreSqlFact]
    public async Task LeituraAtualDaAutorizacaoVeARevogacaoApesarDaEntidadeRastreada()
    {
        await using var banco = await FilaAsync();
        await using var provider = Provider(banco);
        var id = await AutorizarAsync(provider, acoes: [CatalogoDeAcoes.AtualizarBranch.Nome]);
        await using var escopo = provider.CreateAsyncScope();
        var repositorio = escopo.ServiceProvider.GetRequiredService<IAutorizacaoPreviaRepository>();
        var rastreada = (await repositorio.ObterPorIdAsync(id))!;
        Assert.Equal(EstadoDaAutorizacaoPrevia.Ativa, rastreada.Estado);

        await MudarAsync(provider, id, a => a.Revogar(Canal, Dono, "o dono revogou", Agora));

        Assert.Equal(EstadoDaAutorizacaoPrevia.Ativa, (await repositorio.ObterPorIdAsync(id))!.Estado);
        var atual = (await repositorio.LerAtualAsync(id))!;
        Assert.NotSame(rastreada, atual);
        Assert.Equal(EstadoDaAutorizacaoPrevia.Revogada, atual.Estado);
        Assert.False(atual.Cobre(CatalogoDeAcoes.AtualizarBranch.Nome, atual.Alias, Agora));
        Assert.Null(await repositorio.LerAtualAsync(Guid.NewGuid()));
    }

    [PostgreSqlTheory]
    [InlineData("pausar")]
    [InlineData("revogar")]
    [InlineData("vencer")]
    public async Task AutorizacaoForaDeVigorNaoExecutaOQueJaAprovou(string como)
    {
        github.Issues[7] = new GitHubSimulado.IssueSimulada(7);
        await using var banco = await FilaAsync();
        await using var provider = Provider(banco);
        var autorizacao = await AutorizarAsync(provider, validade: TimeSpan.FromHours(1));
        var raiz = await AssumirAsync(provider, autorizacao, 7);
        var claim = (await Mutacoes(provider, m => m.SolicitarReivindicacaoAsync(DonoDaRaiz, raiz.Id, "@app", 7))).Aprovacao;
        await PorAutorizacaoAsync(provider, claim.Id);
        if (como == "vencer") ((RelogioManual)provider.GetRequiredService<TimeProvider>()).Avancar(TimeSpan.FromHours(2));
        else await MudarAsync(provider, autorizacao, a =>
        {
            if (como == "pausar") a.Pausar(Canal, Dono, null); else a.Revogar(Canal, Dono, null, Agora);
        });
        Assert.Equal(ResultadoDaExecucaoDeAcao.Revogada,
            (await Mutacoes(provider, m => m.ExecutarAprovadaAsync(DonoDaRaiz, claim.Id)))!.Resultado);
        Assert.Empty(github.Escritas);
    }

    [PostgreSqlFact]
    public async Task LimitesValemNoBancoMesmoComPedidosSimultaneos()
    {
        await using var banco = await FilaAsync();
        await using var provider = Provider(banco);
        var autorizacao = await AutorizarAsync(provider, paralelismo: 2, maximo: 3);
        var tentativas = await Task.WhenAll(Enumerable.Range(1, 6).Select(i => Task.Run(async () =>
        {
            try { await AssumirAsync(provider, autorizacao, i); return true; }
            catch (Exception) { return false; }
        })));
        Assert.Equal(2, tentativas.Count(t => t));
        await Executar(banco, "UPDATE orquestracao.issues_da_esteira SET estado = 1");
        var livres = Enumerable.Range(10, 2).ToArray();
        await AssumirAsync(provider, autorizacao, livres[0]);
        // Terceira Issue: o máximo da autorização acabou, mesmo com vaga de paralelismo.
        await Assert.ThrowsAnyAsync<Exception>(() => AssumirAsync(provider, autorizacao, livres[1]));
        Assert.Equal(3L, await Escalar(banco, "SELECT count(*) FROM orquestracao.issues_da_esteira"));
        // Um projeto tem uma autorização em vigor por vez.
        await Assert.ThrowsAnyAsync<Exception>(() => AutorizarAsync(provider));
    }

    // A main anda entre o claim e a publicação (outra PR foi mesclada): a branch sai da base do claim, não da ponta nova.
    [PostgreSqlFact]
    public async Task PublicacaoUsaABaseDoClaimQuandoAMainAvancou()
    {
        var git = new RepositoriosGit(diretorio);
        github.RemotoGit = git.Remoto;
        github.Refs["main"] = git.Base;
        github.Issues[7] = new GitHubSimulado.IssueSimulada(7);
        await using var banco = await FilaAsync();
        await using var provider = Provider(banco, git);
        var autorizacao = await AutorizarAsync(provider);
        var raiz = await AssumirAsync(provider, autorizacao, 7);
        var claim = (await Mutacoes(provider, m => m.SolicitarReivindicacaoAsync(DonoDaRaiz, raiz.Id, "@app", 7))).Aprovacao;
        await PorAutorizacaoAsync(provider, claim.Id);
        await Mutacoes(provider, m => m.ExecutarAprovadaAsync(DonoDaRaiz, claim.Id));
        git.Commitar("dante/claude/e1", ("src/a.txt", "a"));
        github.Refs["main"] = "5555555555555555555555555555555555555555";

        var pedido = (await Mutacoes(provider, m => m.SolicitarPublicacaoAsync(DonoDaRaiz, raiz.Id, "@app", 7, "dante/claude/e1"))).Aprovacao;
        Assert.Equal(git.Base, Parametro(pedido, "base"));
        await PorAutorizacaoAsync(provider, pedido.Id);
        Assert.Equal(ResultadoDaExecucaoDeAcao.Executada,
            (await Mutacoes(provider, m => m.ExecutarAprovadaAsync(DonoDaRaiz, pedido.Id)))!.Resultado);
    }

    // O commit da base só existe no remoto: chega ao repositório cadastrado sem mudar HEAD, branches, index ou arquivos.
    [Fact]
    public async Task BaseDoClaimEhBuscadaSemTocarNoCheckout()
    {
        var git = new RepositoriosGit(diretorio);
        var clone = Path.Combine(diretorio, "outro");
        git.Rodar(diretorio, "clone", "-q", "-b", "main", git.Remoto, clone);
        File.WriteAllText(Path.Combine(clone, "novo.txt"), "novo\n");
        git.Rodar(clone, "add", "novo.txt");
        git.Rodar(clone, "commit", "-q", "-m", "mesclada depois");
        git.Rodar(clone, "push", "-q", "origin", "HEAD:main");
        var sha = git.Rodar(clone, "rev-parse", "HEAD");
        File.WriteAllText(Path.Combine(git.Checkout, "README.md"), "alteração local preservada\n");
        // Um insteadOf no repositório de trabalho não pode desviar a busca autenticada.
        git.Rodar(git.Checkout, "config", "url.file:///inexistente/.insteadOf", "file://" + diretorio);
        var catalogo = Path.Combine(diretorio, "repositories.json");
        File.WriteAllText(catalogo, System.Text.Json.JsonSerializer.Serialize(new object[]
        {
            new { Alias = "@app", Path = git.Checkout, GitHub = "dono/app" }
        }));
        var publicacao = new PublicacaoDeBranchesGit(new RepositoryRegistry(catalogo),
            new TransporteDaPublicacao("file", _ => "file://" + git.Remoto));
        var antes = (git.Rodar(git.Checkout, "rev-parse", "HEAD"), git.Rodar(git.Checkout, "branch", "--list"),
            git.Rodar(git.Checkout, "status", "--porcelain"));

        Assert.False(await publicacao.TemCommitAsync(MutacoesDeCodigoGitHubTests.Repo, sha, default));
        await publicacao.BuscarBaseAsync(MutacoesDeCodigoGitHubTests.Repo, sha, "token-de-teste", default);
        Assert.True(await publicacao.TemCommitAsync(MutacoesDeCodigoGitHubTests.Repo, sha, default));
        Assert.Equal(antes, (git.Rodar(git.Checkout, "rev-parse", "HEAD"), git.Rodar(git.Checkout, "branch", "--list"),
            git.Rodar(git.Checkout, "status", "--porcelain")));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            publicacao.BuscarBaseAsync(MutacoesDeCodigoGitHubTests.Repo, "main", "token-de-teste", default));
        Assert.False(PublicacaoDeBranchesGit.Permitido(["fetch", "--quiet", "--no-tags", "--no-write-fetch-head",
            "--no-recurse-submodules", "file:///x", $"{sha}:refs/heads/main"]));
    }

    private static async Task<Guid> AutorizarAsync(IServiceProvider provider, IEnumerable<string>? acoes = null, int paralelismo = 2,
        int maximo = 5, TimeSpan? validade = null)
    {
        await using var escopo = provider.CreateAsyncScope();
        var s = escopo.ServiceProvider;
        var nova = AutorizacaoPreviaDominioTests.Nova(canal: Canal, dono: Dono, acoes: acoes, paralelismo: paralelismo,
            maximo: maximo, quando: Agora, validade: validade);
        await s.GetRequiredService<IAutorizacaoPreviaRepository>().AdicionarAsync(nova);
        await s.GetRequiredService<IUnitOfWorkDaOrquestracao>().SalvarAlteracoesAsync();
        nova.Confirmar(Canal, Dono, nova.Hash, Agora);
        await s.GetRequiredService<IUnitOfWorkDaOrquestracao>().SalvarAlteracoesAsync();
        return nova.Id;
    }

    private static async Task MudarAsync(IServiceProvider provider, Guid id, Action<AutorizacaoPrevia> mudanca)
    {
        await using var escopo = provider.CreateAsyncScope();
        mudanca((await escopo.ServiceProvider.GetRequiredService<IAutorizacaoPreviaRepository>().ObterPorIdAsync(id))!);
        await escopo.ServiceProvider.GetRequiredService<IUnitOfWorkDaOrquestracao>().SalvarAlteracoesAsync();
    }

    private static async Task<Execucao> AssumirAsync(IServiceProvider provider, Guid autorizacao, int issue)
    {
        var raiz = (await CriarAsync(provider, "raiz:" + Guid.NewGuid())).Execucao;
        await using var escopo = provider.CreateAsyncScope();
        var s = escopo.ServiceProvider;
        await s.GetRequiredService<IIssueDaEsteiraRepository>().AdicionarAsync(new IssueDaEsteira(
            (await s.GetRequiredService<IAutorizacaoPreviaRepository>().ObterPorIdAsync(autorizacao))!, raiz, issue, Agora));
        await s.GetRequiredService<IUnitOfWorkDaOrquestracao>().SalvarAlteracoesAsync();
        return raiz;
    }

    private async Task<Guid> PendenteAsync(IServiceProvider provider, Execucao raiz)
    {
        github.Issues[8] = new GitHubSimulado.IssueSimulada(8);
        return (await Mutacoes(provider, m => m.SolicitarReivindicacaoAsync(DonoDaRaiz, raiz.Id, "@app", 8))).Aprovacao.Id;
    }

    private static async Task<DecisaoDeAcaoDto> PorAutorizacaoAsync(IServiceProvider provider, Guid id)
    {
        await using var escopo = provider.CreateAsyncScope();
        return await escopo.ServiceProvider.GetRequiredService<IAprovacoesDeAcaoAppService>().AprovarPorAutorizacaoPreviaAsync(id);
    }
}
