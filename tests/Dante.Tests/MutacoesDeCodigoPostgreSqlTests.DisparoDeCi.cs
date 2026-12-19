using System.Net;
using Dante.Application.Execucoes;
using Dante.Application.IntegracaoDeCodigo;
using Dante.Domain.Execucoes;
using static Dante.Tests.FilaDuravelPostgreSqlTests;

namespace Dante.Tests;

// #417 (AD-132): o disparo do CI manual pelo gateway. Só na PR que o D.A.N.T.E. abriu nesta execução, no head que ele publicou, uma
// vez por commit, e só onde o host o declara.
public sealed partial class MutacoesDeCodigoPostgreSqlTests
{
    private const string RamoDoCi = "dante/codex/e1";

    // A Issue em andamento e a branch com um commit local, ainda não publicada.
    private RepositoriosGit IssueEmAndamentoComBranch(out string commit)
    {
        var git = new RepositoriosGit(diretorio);
        commit = git.Commitar(RamoDoCi, ("src/a.txt", "a"));
        github.RemotoGit = git.Remoto;
        github.Refs["main"] = git.Base;
        github.Issues[7] = new GitHubSimulado.IssueSimulada(7);
        github.Issues[7].Labels.Remove("status:ready");
        github.Issues[7].Labels.Add("status:in-progress");
        return git;
    }

    private static async Task AprovarEExecutar(IServiceProvider provider, AprovacaoDeAcaoDto pedido)
    {
        await Aprovar(provider, pedido);
        Assert.Equal(ResultadoDaExecucaoDeAcao.Executada,
            (await Mutacoes(provider, m => m.ExecutarAprovadaAsync(DonoDaRaiz, pedido.Id)))!.Resultado);
    }

    private static async Task PublicarAsync(IServiceProvider provider, Execucao raiz) =>
        await AprovarEExecutar(provider, (await Mutacoes(provider, m => m.SolicitarPublicacaoAsync(DonoDaRaiz, raiz.Id, "@app", 7, RamoDoCi))).Aprovacao);

    private static async Task AbrirAsync(IServiceProvider provider, Execucao raiz) =>
        await AprovarEExecutar(provider, (await Mutacoes(provider, m => m.SolicitarPullRequestAsync(DonoDaRaiz, raiz.Id, "@app", 7, RamoDoCi, null))).Aprovacao);

    // A branch publicada e a PR aberta, as duas pelo gateway nesta execução.
    private async Task<(Execucao Raiz, GitHubSimulado.PrSimulado Pr)> PrDoDanteAsync(IServiceProvider provider)
    {
        var raiz = (await CriarAsync(provider, "raiz:" + Guid.NewGuid())).Execucao;
        await PublicarAsync(provider, raiz);
        await AbrirAsync(provider, raiz);
        return (raiz, Assert.Single(github.Prs));
    }

    private static async Task<string> DisparoRecusadoAsync(IServiceProvider provider, Execucao raiz, int pr) =>
        (await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Mutacoes(provider, m => m.SolicitarDisparoDeCiAsync(DonoDaRaiz, raiz.Id, "@app", pr)))).Message;

    [PostgreSqlFact]
    public async Task DisparoDoCiSoNaPrDoDanteNoHeadPublicadoEUmaVezPorCommit()
    {
        var git = IssueEmAndamentoComBranch(out var head);
        await using var banco = await FilaAsync();
        await using var provider = Provider(banco, git);

        // Uma PR que o D.A.N.T.E. não abriu nesta execução (de terceiros, ou de outra via) não tem CI disparado.
        var alheia = (await CriarAsync(provider, "raiz:" + Guid.NewGuid())).Execucao;
        github.Prs.Add(new GitHubSimulado.PrSimulado(40, 400, RamoDoCi, head, "main", "open"));
        Assert.Contains("não está no head que o D.A.N.T.E. publicou", await DisparoRecusadoAsync(provider, alheia, 40));
        github.Prs.Clear();

        var (raiz, pr) = await PrDoDanteAsync(provider);
        var pedido = (await Mutacoes(provider, m => m.SolicitarDisparoDeCiAsync(DonoDaRaiz, raiz.Id, "@app", pr.Numero))).Aprovacao;
        Assert.Equal((CatalogoDeAcoes.DispararCi.Nome, EstadoDaAprovacaoDeAcao.Pendente), (pedido.Acao, pedido.Estado));
        Assert.Equal((head, RamoDoCi, "dante-ci.yml"), (Parametro(pedido, "head"), Parametro(pedido, "branch"), Parametro(pedido, "workflow")));
        // Pedir não dispara, e um segundo pedido no mesmo head é recusado.
        Assert.Empty(github.ExecucoesDeWorkflow);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Mutacoes(provider, m => m.SolicitarDisparoDeCiAsync(DonoDaRaiz, raiz.Id, "@app", pr.Numero)));

        await Aprovar(provider, pedido);
        var executada = (await Mutacoes(provider, m => m.ExecutarAprovadaAsync(DonoDaRaiz, pedido.Id)))!;
        Assert.Equal(ResultadoDaExecucaoDeAcao.Executada, executada.Resultado);
        var execucao = Assert.Single(github.ExecucoesDeWorkflow);
        Assert.Equal((head, RamoDoCi), (execucao.Head, execucao.Branch));

        // Cumprido, outro disparo no mesmo commit não é pedido nem executado.
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Mutacoes(provider, m => m.SolicitarDisparoDeCiAsync(DonoDaRaiz, raiz.Id, "@app", pr.Numero)));
        Assert.Equal(ResultadoDaExecucaoDeAcao.NaoAutorizada,
            (await Mutacoes(provider, m => m.ExecutarAprovadaAsync(DonoDaRaiz, pedido.Id)))!.Resultado);
        Assert.Single(github.ExecucoesDeWorkflow);
    }

    [PostgreSqlFact]
    public async Task HeadAlteradoEntreOPedidoEODisparoCancelaSemDisparar()
    {
        var git = IssueEmAndamentoComBranch(out _);
        await using var banco = await FilaAsync();
        await using var provider = Provider(banco, git);
        var (raiz, pr) = await PrDoDanteAsync(provider);
        var pedido = (await Mutacoes(provider, m => m.SolicitarDisparoDeCiAsync(DonoDaRaiz, raiz.Id, "@app", pr.Numero))).Aprovacao;
        await Aprovar(provider, pedido);

        var outro = git.Commitar(RamoDoCi, ("src/b.txt", "b"));
        git.Rodar(git.Checkout, "push", "-q", git.Remoto, $"{RamoDoCi}:refs/heads/{RamoDoCi}");
        github.Prs[0] = pr with { Head = outro };
        var execucao = (await Mutacoes(provider, m => m.ExecutarAprovadaAsync(DonoDaRaiz, pedido.Id)))!;
        Assert.Contains(execucao.Resultado, new[] { ResultadoDaExecucaoDeAcao.PayloadAlterado, ResultadoDaExecucaoDeAcao.Revogada });
        Assert.Equal(EstadoDaAprovacaoDeAcao.Cancelada, execucao.Aprovacao!.Estado);
        Assert.Empty(github.ExecucoesDeWorkflow);
        Assert.DoesNotContain(github.Escritas, e => e.Caminho.Contains("/actions/", StringComparison.Ordinal));
    }

    [PostgreSqlFact]
    public async Task SemDeclaracaoDoHostODisparoNaoExiste()
    {
        var git = IssueEmAndamentoComBranch(out _);
        await using var banco = await FilaAsync();
        await using var provider = Provider(banco, git, disparoDeclarado: false);
        var (raiz, pr) = await PrDoDanteAsync(provider);
        Assert.Contains("não declara disparo de CI", (await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Mutacoes(provider, m => m.SolicitarDisparoDeCiAsync(DonoDaRaiz, raiz.Id, "@app", pr.Numero)))).Message);
        Assert.Empty(github.ExecucoesDeWorkflow);
    }

    [PostgreSqlFact]
    public async Task SemPublicacaoCumpridaPelaExecucaoNoHeadNaoHaDisparo()
    {
        var git = IssueEmAndamentoComBranch(out var publicado);
        await using var banco = await FilaAsync();
        await using var provider = Provider(banco, git);

        // A branch remota existe, mas não foi publicada pelo gateway: a abertura passa, o disparo não.
        var semPublicacao = (await CriarAsync(provider, "raiz:" + Guid.NewGuid())).Execucao;
        git.Rodar(git.Checkout, "push", "-q", git.Remoto, $"{RamoDoCi}:refs/heads/{RamoDoCi}");
        await AbrirAsync(provider, semPublicacao);
        var pr = Assert.Single(github.Prs);
        Assert.Contains("não está no head que o D.A.N.T.E. publicou", await DisparoRecusadoAsync(provider, semPublicacao, pr.Numero));

        // Publicada no commit A, a branch anda para B entre a publicação e a abertura: a abertura grava B, a publicação A.
        github.Prs.Clear();
        git.Rodar(git.Checkout, "push", "-q", "-d", git.Remoto, RamoDoCi);
        var divergente = (await CriarAsync(provider, "raiz:" + Guid.NewGuid())).Execucao;
        await PublicarAsync(provider, divergente);
        Assert.Equal(publicado, git.ShaRemoto(RamoDoCi));
        var outro = git.Commitar(RamoDoCi, ("src/b.txt", "b"));
        git.Rodar(git.Checkout, "push", "-q", git.Remoto, $"{RamoDoCi}:refs/heads/{RamoDoCi}");
        await AbrirAsync(provider, divergente);
        pr = Assert.Single(github.Prs);
        Assert.Equal(outro, pr.Head);
        Assert.Contains("não está no head que o D.A.N.T.E. publicou", await DisparoRecusadoAsync(provider, divergente, pr.Numero));
        Assert.Empty(github.ExecucoesDeWorkflow);
        Assert.DoesNotContain(github.Escritas, e => e.Caminho.Contains("/actions/", StringComparison.Ordinal));
    }

    [PostgreSqlFact]
    public async Task SemAutoriaComprovadaDaPrNaoHaDisparo()
    {
        var git = IssueEmAndamentoComBranch(out var head);
        await using var banco = await FilaAsync();
        await using var provider = Provider(banco, git);

        // A PR já existia (de outra via) da branch publicada: a abertura a reconhece ("Já aplicada"), mas isso não prova autoria.
        var raiz = (await CriarAsync(provider, "raiz:" + Guid.NewGuid())).Execucao;
        await PublicarAsync(provider, raiz);
        github.Prs.Add(new GitHubSimulado.PrSimulado(40, 400, RamoDoCi, head, "main", "open", "Closes #7"));
        await AbrirAsync(provider, raiz);
        Assert.Contains("autoria não comprovada", await DisparoRecusadoAsync(provider, raiz, 40));

        // A PR que o D.A.N.T.E. criou, e outra da mesma branch e do mesmo SHA para outra base: só a criada tem o disparo.
        github.Prs.Clear();
        var (dono, criada) = await PrDoDanteAsync(provider);
        github.Prs.Add(new GitHubSimulado.PrSimulado(41, 410, RamoDoCi, head, "outra", "open"));
        Assert.Contains("autoria não comprovada", await DisparoRecusadoAsync(provider, dono, 41));
        Assert.Equal(CatalogoDeAcoes.DispararCi.Nome,
            (await Mutacoes(provider, m => m.SolicitarDisparoDeCiAsync(DonoDaRaiz, dono.Id, "@app", criada.Numero))).Aprovacao.Acao);
        Assert.Empty(github.ExecucoesDeWorkflow);
        Assert.DoesNotContain(github.Escritas, e => e.Caminho.Contains("/actions/", StringComparison.Ordinal));
    }

    private static string Ledger(Execucao raiz, DefinicaoDeAcao acao) =>
        $"WHERE id_execucao = '{raiz.Id}' AND acao = '{acao.Nome}'";

    // O registro terminal é imutável pelo banco: o estado que um ledger antigo (ou outra via de execução) já deixou gravado só é
    // reproduzido com os gatilhos suspensos no mesmo comando (uma transação implícita), religados antes do fim dele.
    private static Task ReescreverLedgerAsync(Banco banco, Execucao raiz, DefinicaoDeAcao acao, string atribuicoes) =>
        Executar(banco, "ALTER TABLE orquestracao.aprovacoes_de_acao DISABLE TRIGGER USER; " +
                        $"UPDATE orquestracao.aprovacoes_de_acao SET {atribuicoes} {Ledger(raiz, acao)}; " +
                        "ALTER TABLE orquestracao.aprovacoes_de_acao ENABLE TRIGGER USER");

    [PostgreSqlFact]
    public async Task ResultadoDeAberturaAnteriorAAd132NaoProvaAutoria()
    {
        // A abertura gravava "PR #n aberta de … para …, sem merge." sem conferir o marcador, até quando outra via criou a PR. Esse
        // registro sozinho não libera o disparo, embora a esteira ainda leia o número da PR nele.
        var git = IssueEmAndamentoComBranch(out _);
        await using var banco = await FilaAsync();
        await using var provider = Provider(banco, git);
        var (raiz, pr) = await PrDoDanteAsync(provider);
        var legado = $"PR #{pr.Numero} aberta de {RamoDoCi} para main, sem merge.";
        Assert.NotEqual(legado, AberturaDePullRequest.ResultadoDaCriacao(pr.Numero, RamoDoCi, "main"));
        Assert.StartsWith($"PR #{pr.Numero} ", AberturaDePullRequest.ResultadoDaCriacao(pr.Numero, RamoDoCi, "main"));
        await ReescreverLedgerAsync(banco, raiz, CatalogoDeAcoes.AbrirPullRequest, $"resultado = '{legado}'");
        Assert.Contains("autoria não comprovada", await DisparoRecusadoAsync(provider, raiz, pr.Numero));
        Assert.Empty(github.ExecucoesDeWorkflow);
        Assert.DoesNotContain(github.Escritas, e => e.Caminho.Contains("/actions/", StringComparison.Ordinal));
    }

    [PostgreSqlFact]
    public async Task ResultadoLegadoNoPedidoJaAprovadoCancelaSemDisparar()
    {
        // O pedido feito com a prova de criação, e o registro trocado pelo legado antes da execução: a remontagem recusa.
        var git = IssueEmAndamentoComBranch(out _);
        await using var banco = await FilaAsync();
        await using var provider = Provider(banco, git);
        var (raiz, pr) = await PrDoDanteAsync(provider);
        var pedido = (await Mutacoes(provider, m => m.SolicitarDisparoDeCiAsync(DonoDaRaiz, raiz.Id, "@app", pr.Numero))).Aprovacao;
        await Aprovar(provider, pedido);
        await ReescreverLedgerAsync(banco, raiz, CatalogoDeAcoes.AbrirPullRequest,
            $"resultado = 'PR #{pr.Numero} aberta de {RamoDoCi} para main, sem merge.'");
        Assert.NotEqual(ResultadoDaExecucaoDeAcao.Executada,
            (await Mutacoes(provider, m => m.ExecutarAprovadaAsync(DonoDaRaiz, pedido.Id)))!.Resultado);
        Assert.Empty(github.ExecucoesDeWorkflow);
        Assert.DoesNotContain(github.Escritas, e => e.Caminho.Contains("/actions/", StringComparison.Ordinal));
    }

    public static TheoryData<string> RespostasDaCriacaoComMarcadorCopiado() => new() { "recusada", "perdida" };

    // O marcador desta aprovação copiado para a PR que outra via criou entre a conferência e a escrita. Com a criação recusada pelo
    // GitHub, a abertura falha; com a resposta perdida e a PR fora da App, fica Incerta. Nos dois casos, nada prova autoria e o CI não sai.
    [PostgreSqlTheory]
    [MemberData(nameof(RespostasDaCriacaoComMarcadorCopiado))]
    public async Task MarcadorCopiadoNaPrDeOutraViaNaoLiberaODisparo(string resposta)
    {
        var git = IssueEmAndamentoComBranch(out var head);
        await using var banco = await FilaAsync();
        await using var provider = Provider(banco, git);
        var raiz = (await CriarAsync(provider, "raiz:" + Guid.NewGuid())).Execucao;
        await PublicarAsync(provider, raiz);
        github.AoPedirPr = pedido =>
        {
            github.AoPedirPr = null;
            github.Prs.Add(new GitHubSimulado.PrSimulado(40, 400, RamoDoCi, head, "main", "open", pedido["body"]!.GetValue<string>()));
        };
        if (resposta == "perdida") github.Falhar("POST", $"{GitHubSimulado.Repo}/pulls", HttpStatusCode.BadGateway);

        var abertura = (await Mutacoes(provider, m => m.SolicitarPullRequestAsync(DonoDaRaiz, raiz.Id, "@app", 7, RamoDoCi, null))).Aprovacao;
        await Aprovar(provider, abertura);
        Assert.Equal(resposta == "perdida" ? ResultadoDaExecucaoDeAcao.Incerta : ResultadoDaExecucaoDeAcao.Falhou,
            (await Mutacoes(provider, m => m.ExecutarAprovadaAsync(DonoDaRaiz, abertura.Id)))!.Resultado);
        Assert.Contains("<!-- dante:acao:", Assert.Single(github.Prs).Corpo);

        Assert.Contains("autoria não comprovada", await DisparoRecusadoAsync(provider, raiz, 40));
        Assert.Empty(github.ExecucoesDeWorkflow);
        Assert.DoesNotContain(github.Escritas, e => e.Caminho.Contains("/actions/", StringComparison.Ordinal));
    }

    public static TheoryData<string> EfeitosDaPublicacaoIncerta() => new() { "comprovado", "negativo", "inconclusivo" };

    // A publicação ficou Incerta: só o efeito comprovado agora no provedor (a branch remota no commit aprovado) a cumpre. O efeito
    // negativo (a branch remota em outro commit, com a PR ainda mostrando o publicado) e a leitura que falha recusam, no pedido e na
    // remontagem do pedido já aprovado, sem disparar.
    [PostgreSqlTheory]
    [MemberData(nameof(EfeitosDaPublicacaoIncerta))]
    public async Task PublicacaoIncertaSoCumpreComOEfeitoComprovado(string efeito)
    {
        var git = IssueEmAndamentoComBranch(out var head);
        await using var banco = await FilaAsync();
        await using var provider = Provider(banco, git);
        var (raiz, pr) = await PrDoDanteAsync(provider);
        Assert.Equal(head, pr.Head);
        async Task PublicacaoIncertaAsync()
        {
            await ReescreverLedgerAsync(banco, raiz, CatalogoDeAcoes.PublicarBranch, $"estado = {(int)EstadoDaAprovacaoDeAcao.Incerto}");
            switch (efeito)
            {
                case "negativo":
                    git.Commitar(RamoDoCi, ("src/b.txt", "b"));
                    git.Rodar(git.Checkout, "push", "-q", git.Remoto, $"{RamoDoCi}:refs/heads/{RamoDoCi}");
                    Assert.NotEqual(head, git.ShaRemoto(RamoDoCi));
                    Assert.Equal(head, github.Prs[0].Head);
                    break;
                case "inconclusivo":
                    // Só a ref da branch publicada fica ilegível: a do repositório (branch padrão) e a PR continuam
                    // legíveis, e a recusa vem da prova do efeito, não de outra leitura.
                    github.Falhar("GET", RefDaBranchPublicada, HttpStatusCode.InternalServerError, vezes: 1000);
                    break;
            }
        }

        if (efeito == "comprovado")
        {
            // O pedido sai e executa no head publicado.
            await PublicacaoIncertaAsync();
            var pedido = (await Mutacoes(provider, m => m.SolicitarDisparoDeCiAsync(DonoDaRaiz, raiz.Id, "@app", pr.Numero))).Aprovacao;
            await AprovarEExecutar(provider, pedido);
            Assert.Equal(head, Assert.Single(github.ExecucoesDeWorkflow).Head);
            return;
        }

        // O pedido aprovado enquanto a publicação era Executada não executa depois que ela fica Incerta sem prova do efeito, e um
        // pedido novo é recusado.
        var aprovado = (await Mutacoes(provider, m => m.SolicitarDisparoDeCiAsync(DonoDaRaiz, raiz.Id, "@app", pr.Numero))).Aprovacao;
        await Aprovar(provider, aprovado);
        await PublicacaoIncertaAsync();
        Assert.NotEqual(ResultadoDaExecucaoDeAcao.Executada,
            (await Mutacoes(provider, m => m.ExecutarAprovadaAsync(DonoDaRaiz, aprovado.Id)))!.Resultado);
        Assert.Contains("não está no head que o D.A.N.T.E. publicou", await DisparoRecusadoAsync(provider, raiz, pr.Numero));
        Assert.Empty(github.ExecucoesDeWorkflow);
        Assert.DoesNotContain(github.Escritas, e => e.Caminho.Contains("/actions/", StringComparison.Ordinal));
        if (efeito == "inconclusivo")
            Assert.Contains(github.Requisicoes, r => r.Metodo == "GET" && r.Caminho.StartsWith(RefDaBranchPublicada, StringComparison.Ordinal));
    }

    private const string RefDaBranchPublicada = $"{GitHubSimulado.Repo}/git/ref/heads/{RamoDoCi}";
}
