using System.Reflection;
using System.Text.Json;
using Dante.Application.Agentes;
using Dante.Application.Esteira;
using Dante.Application.Execucoes;
using Dante.Application.IntegracaoDeCi;
using Dante.Application.IntegracaoDeCodigo;
using Dante.Domain.Execucoes;
using Dante.Infrastructure.IntegracaoDeCi;
using Dante.Infrastructure.Contextos;
using Dante.Infrastructure.IntegracaoDeCodigo;

namespace Dante.Tests;

// #423 (AD-134): o merge da branch principal na branch da PR é publicado pela mesma atualização da AD-131, só com a prova dos
// eventos da atualização (merge feito pelo D.A.N.T.E. sobre o head publicado, validado e, no conflito, revisado), com os pais
// registrados conferidos na inspeção e o head remoto protegido. Git real (remoto bare local) e GitHub simulado, sem rede.
public sealed class PublicacaoDoMergeDaPrincipalTests : IDisposable
{
    private const string Branch = "dante/codex/e1";
    private const string Canal = AprovacaoDeAcaoDominioTests.Canal;
    private const long Dono = AprovacaoDeAcaoDominioTests.Dono;
    private const string Hash = "1111111111111111111111111111111111111111111111111111111111111111";
    private const string Outro = "2222222222222222222222222222222222222222222222222222222222222222";
    private static readonly RepositorioDeCodigo Repo = MutacoesDeCodigoGitHubTests.Repo;

    private readonly string diretorio = Directory.CreateTempSubdirectory("dante-merge-publicacao-").FullName;
    private readonly GitHubSimulado github = new();
    private readonly AutorizacaoDeMutacao autorizacao = new(Guid.NewGuid(), new string('c', 64));
    private TokensDeInstalacaoDoGitHubApp? tokens;

    public void Dispose()
    {
        foreach (var arquivo in Directory.EnumerateFiles(diretorio, "*", SearchOption.AllDirectories))
            File.SetAttributes(arquivo, FileAttributes.Normal);
        Directory.Delete(diretorio, recursive: true);
    }

    // ---- inspeção e push ----

    [Fact]
    public async Task MergeLimpoAutorizadoPublicaSemForceEOSemAutorizacaoContinuaRecusado()
    {
        var (git, c1) = Publicada();
        var principal = git.Commitar("main", ("README.md", "mudado na principal\n"), (".github/workflows/ci.yml", "on: push\n"));
        var merge = MergeLimpo(git, c1, principal);

        // Sem a prova, o histórico com merge continua recusado, como antes.
        Assert.Contains("o histórico tem merge", (await Publicacao(git).InspecionarAtualizacaoAsync(Repo, Branch, git.Base, c1)).Violacao);
        // O workflow veio da principal como está: não é escrito pelo D.A.N.T.E., e a contenção não o barra.
        var inspecao = await Publicacao(git).InspecionarAtualizacaoAsync(Repo, Branch, git.Base, c1, Merges(git, merge, c1, principal));
        Assert.Null(inspecao.Violacao);
        Assert.Equal((merge, c1, 1, 1), (inspecao.Commit, inspecao.Head, inspecao.Commits, inspecao.Arquivos));

        var desfecho = await Adapter(git).ExecutarAsync(Atualizacao(git, c1, merge, inspecao) with { Merges = Merges(git, merge, c1, principal) });
        Assert.IsType<DesfechoDaMutacaoDeCodigo.Aplicada>(desfecho);
        Assert.Equal(merge, git.ShaRemoto(Branch));
        Assert.Equal($"{c1} {principal}", git.Rodar(git.Checkout, "log", "-1", "--format=%P", merge));
    }

    [Theory]
    [InlineData("outra_principal")]
    [InlineData("outro_primeiro_pai")]
    public async Task MergeComPaisDiferentesDosRegistradosERecusado(string caso)
    {
        var (git, c1) = Publicada();
        var principal = git.Commitar("main", ("README.md", "mudado\n"));
        var merge = MergeLimpo(git, c1, principal);
        var registrados = caso == "outra_principal" ? Merges(git, merge, c1, git.Base) : Merges(git, merge, git.Base, principal);
        var violacao = (await Publicacao(git).InspecionarAtualizacaoAsync(Repo, Branch, git.Base, c1, registrados)).Violacao;
        Assert.Contains("não tem os pais registrados", violacao);
        Assert.Equal(c1, git.ShaRemoto(Branch));
    }

    // Na resolução, o que difere dos dois pais é escrito pelo D.A.N.T.E. e passa pela contenção.
    [Fact]
    public async Task ResolucaoQueTocaWorkflowERecusadaNaInspecao()
    {
        var (git, c1) = Publicada();
        var principal = git.Commitar("main", ("src/a.txt", "da principal\n"));
        var merge = MergeResolvido(git, c1, principal, ("src/a.txt", "resolvido\n"), (".github/workflows/ci.yml", "on: push\n"));
        var violacao = (await Publicacao(git).InspecionarAtualizacaoAsync(Repo, Branch, git.Base, c1, Merges(git, merge, c1, principal)))
            .Violacao;
        Assert.Contains("workflow do GitHub Actions", violacao);
    }

    // A resolução que desfaz o que a principal trouxe também é escrita pelo D.A.N.T.E.: apagar o workflow que a principal
    // acrescentou deixa o caminho igual ao do primeiro pai, mas a PR passaria a apagá-lo. O que veio intacto da principal passa.
    [Fact]
    public async Task ResolucaoQueReverteWorkflowDaPrincipalERecusadaEOIntactoPassa()
    {
        var (git, c1) = Publicada();
        var principal = git.Commitar("main", ("src/a.txt", "da principal\n"), (".github/workflows/ci.yml", "on: push\n"));
        var revertido = MergeResolvido(git, c1, principal, [".github/workflows/ci.yml"], ("src/a.txt", "resolvido\n"));
        Assert.Equal("", git.Rodar(git.Checkout, "diff", "--name-only", c1, revertido, "--", ".github"));
        var violacao = (await Publicacao(git).InspecionarAtualizacaoAsync(Repo, Branch, git.Base, c1, Merges(git, revertido, c1, principal)))
            .Violacao;
        Assert.Contains("workflow do GitHub Actions", violacao);

        var intacto = MergeResolvido(git, c1, principal, ("src/a.txt", "resolvido\n"));
        Assert.Null((await Publicacao(git).InspecionarAtualizacaoAsync(Repo, Branch, git.Base, c1, Merges(git, intacto, c1, principal)))
            .Violacao);
    }

    // O commit publicado precisa ter exatamente a árvore provada (a validada e, no conflito, a revisada).
    [Fact]
    public async Task MergeComOutraArvoreQueAProvadaERecusado()
    {
        var (git, c1) = Publicada();
        var principal = git.Commitar("main", ("README.md", "mudado\n"));
        var merge = MergeLimpo(git, c1, principal);
        var outra = new Dictionary<string, MergeAutorizadoDto> { [merge] = new(c1, principal, ArvoreDe(git, c1)) };
        Assert.Contains("não tem a árvore validada",
            (await Publicacao(git).InspecionarAtualizacaoAsync(Repo, Branch, git.Base, c1, outra)).Violacao);
        Assert.Equal(c1, git.ShaRemoto(Branch));
    }

    // ---- pedido: a prova é dos eventos da atualização ----

    [Fact]
    public async Task MergeLimpoValidadoEhPedidoComOHeadDoLedger()
    {
        var (git, c1) = Publicada();
        var principal = git.Commitar("main", ("README.md", "mudado\n"));
        var merge = MergeLimpo(git, c1, principal);

        // Sem os eventos, ou só com a integração (sem validação aprovada do commit), nada é pedido.
        foreach (var passos in new[]
                 {
                     Array.Empty<PassoRegistradoDaAtualizacao>(),
                     [Integrada(git, c1, principal, merge)],
                     [Integrada(git, c1, principal, merge), Validada(git, c1, principal, Hash, SituacaoDaValidacao.Reprovada, merge)],
                     [Integrada(git, c1, principal, merge), Validada(git, c1, principal, Hash, SituacaoDaValidacao.Aprovada, null)]
                 })
        {
            var recusado = Pedido(git, [Publicacao(c1, git), Abertura(c1)], passos);
            var recusa = await Assert.ThrowsAsync<InvalidOperationException>(() => recusado.SolicitarAsync());
            // O merge sem prova nem chega a ser autorizado na inspeção.
            Assert.Contains("o histórico tem merge", recusa.Message);
            Assert.Null(recusado.Solicitacao);
        }

        var pedido = Pedido(git, [Publicacao(c1, git), Abertura(c1)],
            [Integrada(git, c1, principal, merge), Validada(git, c1, principal, Hash, SituacaoDaValidacao.Aprovada, merge)]);
        var parametros = await pedido.SolicitarAsync();
        Assert.Equal((c1, merge, "1"), (parametros["head"], parametros["commit"], parametros["commits"]));
        Assert.Empty(github.Escritas);
    }

    [Fact]
    public async Task MergeResolvidoSoComRevisaoEValidacaoDoMesmoHash()
    {
        var (git, c1) = Publicada();
        var principal = git.Commitar("main", ("src/a.txt", "da principal\n"));
        var merge = MergeResolvido(git, c1, principal, ("src/a.txt", "resolvido\n"));
        var arvore = new string('7', 40);
        var gravada = ArvoreDe(git, merge);
        var outraArvore = new string('8', 40);
        PassoRegistradoDaAtualizacao[] Ciclo(string revisado, bool aprovada, string validado, string? arvoreRevisada = null,
            string? arvoreValidada = null) =>
        [
            new(FaseDaAtualizacao.EmConflito, 500) { Head = c1, Principal = principal, Arvore = arvore, Conflitos = ["src/a.txt"] },
            Do(FaseDaAtualizacao.RodadaIniciada, c1, principal),
            Validada(git, c1, principal, validado, SituacaoDaValidacao.Aprovada, null, arvoreValidada ?? gravada),
            Do(FaseDaAtualizacao.Revisada, c1, principal) with { Hash = revisado, Arvore = arvoreRevisada ?? gravada, Aprovada = aprovada },
            Do(FaseDaAtualizacao.Concluida, c1, principal) with { Commit = merge, Hash = Hash, Arvore = gravada }
        ];

        // Hash divergente, revisão recusada, validação de outro hash; e o mesmo hash com outra árvore revisada ou validada (o bit
        // executável de um arquivo novo não muda o hash canônico, mas muda a árvore).
        foreach (var passos in new[]
                 {
                     Ciclo(Outro, true, Hash), Ciclo(Hash, false, Hash), Ciclo(Hash, true, Outro),
                     Ciclo(Hash, true, Hash, arvoreRevisada: outraArvore), Ciclo(Hash, true, Hash, arvoreValidada: outraArvore)
                 })
        {
            var recusado = Pedido(git, [Publicacao(c1, git), Abertura(c1)], passos);
            Assert.Contains("o histórico tem merge",
                (await Assert.ThrowsAsync<InvalidOperationException>(() => recusado.SolicitarAsync())).Message);
        }
        var parametros = await Pedido(git, [Publicacao(c1, git), Abertura(c1)], Ciclo(Hash, true, Hash)).SolicitarAsync();
        Assert.Equal((c1, merge), (parametros["head"], parametros["commit"]));
    }

    // Outra PR já levou a mesma alteração à principal: o merge não deixa diferença na PR. A inspeção recusa antes do pedido (o
    // comando exige ao menos um arquivo), e nada é pedido nem publicado.
    [Fact]
    public async Task PrSemDiferencaDepoisDoMergeNaoEhPedidaNemPublicada()
    {
        var (git, c1) = Publicada();
        var principal = git.Commitar("main", ("src/a.txt", "a\n"));
        var merge = MergeLimpo(git, c1, principal);
        Assert.Equal(git.Rodar(git.Checkout, "rev-parse", $"{principal}^{{tree}}"), git.Rodar(git.Checkout, "rev-parse", $"{merge}^{{tree}}"));

        var inspecao = await Publicacao(git).InspecionarAtualizacaoAsync(Repo, Branch, git.Base, c1, Merges(git, merge, c1, principal));
        Assert.Contains("não tem mais diferença", inspecao.Violacao);
        var pedido = Pedido(git, [Publicacao(c1, git), Abertura(c1)],
            [Integrada(git, c1, principal, merge), Validada(git, c1, principal, Hash, SituacaoDaValidacao.Aprovada, merge)]);
        var recusa = await Assert.ThrowsAsync<InvalidOperationException>(() => pedido.SolicitarAsync());
        Assert.Contains("não tem mais diferença", recusa.Message);
        Assert.Null(pedido.Solicitacao);
        Assert.Equal(c1, git.ShaRemoto(Branch));
        Assert.Empty(github.Escritas);
    }

    // Depois de publicado o merge, uma entrega revisada sobre ele continua o avanço incremental: o merge provado passa pela
    // inspeção pelos mesmos pais.
    [Fact]
    public async Task EntregaSobreOMergePublicadoContinuaAAtualizacaoIncremental()
    {
        var (git, c1) = Publicada();
        var principal = git.Commitar("main", ("README.md", "mudado\n"));
        var merge = MergeLimpo(git, c1, principal);
        git.Rodar(git.Checkout, "push", "-q", git.Remoto, $"{merge}:refs/heads/{Branch}");
        github.Prs[0] = github.Prs[0] with { Head = merge };
        var c3 = git.Commitar(Branch, ("src/c.txt", "c"));
        var passos = new[] { Integrada(git, c1, principal, merge), Validada(git, c1, principal, Hash, SituacaoDaValidacao.Aprovada, merge) };

        var parametros = await Pedido(git, [Publicacao(c1, git), Abertura(c1), Avanco(c1, merge, git), Entrega(merge, c3)], passos)
            .SolicitarAsync();
        Assert.Equal((merge, c3, "1"), (parametros["head"], parametros["commit"], parametros["commits"]));
        // Sem a prova do merge, o histórico publicado com ele não sustenta o avanço seguinte.
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Pedido(git, [Publicacao(c1, git), Abertura(c1), Avanco(c1, merge, git), Entrega(merge, c3)], []).SolicitarAsync());
    }

    // #423 com #240 (AD-134, AD-165): a PR que a primeira vez atualizou por merge volta da revisão humana e é corrigida por outra execução.
    // O merge publicado está provado nos eventos da vez anterior, ligada a esta PR pelo vínculo, e a entrega sobre ele avança a branch.
    // Uma vez de outra PR não prova nada, e um merge ainda não publicado da vez anterior não é o commit que esta execução pode avançar.
    [Fact]
    public async Task CorrecaoDevolvidaAvancaSobreOMergeProvadoNaVezAnterior()
    {
        var (git, c1) = Publicada();
        var principal = git.Commitar("main", ("README.md", "mudado\n"));
        var merge = MergeLimpo(git, c1, principal);
        var passos = new[] { Integrada(git, c1, principal, merge), Validada(git, c1, principal, Hash, SituacaoDaValidacao.Aprovada, merge) };
        var naoPublicado = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Pedido(git, [Publicacao(c1, git), Abertura(c1)], passos, daVezAnterior: 2).SolicitarAsync());
        Assert.Contains("não é a entrega do artefato revisado", naoPublicado.Message);

        git.Rodar(git.Checkout, "push", "-q", git.Remoto, $"{merge}:refs/heads/{Branch}");
        github.Prs[0] = github.Prs[0] with { Head = merge };
        var c3 = git.Commitar(Branch, ("src/c.txt", "c"));
        Func<Execucao, AprovacaoDeAcao>[] ledger = [Publicacao(c1, git), Abertura(c1), Avanco(c1, merge, git), Entrega(merge, c3)];
        var parametros = await Pedido(git, ledger, passos, daVezAnterior: 3).SolicitarAsync();
        Assert.Equal((merge, c3, "1"), (parametros["head"], parametros["commit"], parametros["commits"]));

        await Assert.ThrowsAsync<InvalidOperationException>(() => Pedido(git, ledger, [], daVezAnterior: 3).SolicitarAsync());
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Pedido(git, ledger, passos, daVezAnterior: 3, mesmaPr: false).SolicitarAsync());
    }

    // Uma pessoa avança a branch da PR depois do merge gravado: nada é pedido; e, com o pedido já aprovado, a remontagem cancela
    // sem push, com o aviso ao dono.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PessoaQueAvancaABranchRecusaOMergeSemPush(bool depoisDaAprovacao)
    {
        var (git, c1) = Publicada();
        var principal = git.Commitar("main", ("README.md", "mudado\n"));
        var merge = MergeLimpo(git, c1, principal);
        var passos = new[] { Integrada(git, c1, principal, merge), Validada(git, c1, principal, Hash, SituacaoDaValidacao.Aprovada, merge) };
        var pedido = Pedido(git, [Publicacao(c1, git), Abertura(c1)], passos);
        AprovacaoDeAcao? aprovacao = null;
        if (depoisDaAprovacao)
        {
            await pedido.SolicitarAsync();
            aprovacao = pedido.Aprovar();
        }
        var daPessoa = git.Commitar("pessoa", ("src/pessoa.txt", "p"));
        git.Rodar(git.Checkout, "push", "-q", git.Remoto, $"{daPessoa}:refs/heads/{Branch}", "--force");
        github.Prs[0] = github.Prs[0] with { Head = daPessoa };

        if (!depoisDaAprovacao)
        {
            var recusa = await Assert.ThrowsAsync<RemontagemRecusadaComAvisoException>(() => pedido.SolicitarAsync());
            Assert.Contains("não publicou", recusa.Message);
        }
        else
        {
            var resultado = await pedido.ExecutarAprovadaAsync(aprovacao!.Id);
            Assert.Equal(ResultadoDaExecucaoDeAcao.Revogada, resultado!.Resultado);
            Assert.Contains("a correção fica com o dono", aprovacao.Motivo);
            Assert.Equal(0, pedido.ChamadasAoAdapter);
        }
        Assert.Equal(daPessoa, git.ShaRemoto(Branch));
    }

    // ---- apoio: Git ----

    private (RepositoriosGit Git, string C1) Publicada()
    {
        var git = new RepositoriosGit(diretorio);
        var c1 = git.Commitar(Branch, ("src/a.txt", "a\n"));
        git.Rodar(git.Checkout, "push", "-q", git.Remoto, $"{c1}:refs/heads/{Branch}");
        github.RemotoGit = git.Remoto;
        github.Prs.Add(new GitHubSimulado.PrSimulado(500, 5000, Branch, c1, "main", "open"));
        var issue = new GitHubSimulado.IssueSimulada(7);
        issue.Labels.Remove("status:ready");
        issue.Labels.Add("status:review");
        github.Issues[7] = issue;
        return (git, c1);
    }

    // O merge sem conflito, como a integração o grava: a árvore do merge-tree, o head e a principal como pais.
    private static string MergeLimpo(RepositoriosGit git, string head, string principal)
    {
        var arvore = git.Rodar(git.Checkout, "merge-tree", "--write-tree", head, principal).Split('\n')[0];
        return Gravar(git, arvore, head, principal);
    }

    // O merge com a resolução dada: a árvore do head com os arquivos da principal e os resolvidos por cima.
    private static string MergeResolvido(RepositoriosGit git, string head, string principal, params (string, string)[] resolvidos) =>
        MergeResolvido(git, head, principal, [], resolvidos);

    // Removidos: caminhos que a resolução apaga.
    private static string MergeResolvido(RepositoriosGit git, string head, string principal, string[] removidos,
        params (string, string)[] resolvidos)
    {
        git.Rodar(git.Checkout, "checkout", "-q", "-B", "resolucao", head);
        git.Rodar(git.Checkout, "checkout", "-q", principal, "--", ".");
        foreach (var removido in removidos) File.Delete(Path.Combine(git.Checkout, removido));
        foreach (var (caminho, conteudo) in resolvidos)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(git.Checkout, caminho))!);
            File.WriteAllText(Path.Combine(git.Checkout, caminho), conteudo);
        }
        git.Rodar(git.Checkout, "add", "-A");
        git.Rodar(git.Checkout, "commit", "-q", "-m", "resolucao");
        var arvore = git.Rodar(git.Checkout, "rev-parse", "HEAD^{tree}");
        git.Rodar(git.Checkout, "checkout", "-q", "main");
        return Gravar(git, arvore, head, principal);
    }

    private static string Gravar(RepositoriosGit git, string arvore, string head, string principal)
    {
        var merge = git.Rodar(git.Checkout, "commit-tree", arvore, "-p", head, "-p", principal, "-m", "merge da principal");
        git.Rodar(git.Checkout, "branch", "-f", Branch, merge);
        return merge;
    }

    private static Dictionary<string, MergeAutorizadoDto> Merges(RepositoriosGit git, string merge, string primeiro, string principal) =>
        new() { [merge] = new MergeAutorizadoDto(primeiro, principal, ArvoreDe(git, merge)) };

    private static string ArvoreDe(RepositoriosGit git, string commit) => git.Rodar(git.Checkout, "rev-parse", $"{commit}^{{tree}}");

    private AtualizacaoDeBranch Atualizacao(RepositoriosGit git, string head, string commit, InspecaoDeAtualizacaoDto inspecao) =>
        new(Repo, autorizacao, 7, 500, 5000, Branch, head, commit, git.Base, "main", inspecao.Commits, inspecao.Arquivos);

    private RepositoryRegistry Cadastro(string checkout)
    {
        var catalogo = Path.Combine(diretorio, $"repositories-{Guid.NewGuid():N}.json");
        File.WriteAllText(catalogo, JsonSerializer.Serialize(new object[] { new { Alias = "@app", Path = checkout, GitHub = "dono/app" } }));
        return new RepositoryRegistry(catalogo);
    }

    private ConexoesDeCodigoAutorizadas Conexoes() =>
        new([new ConexaoDeAppDoGitHub(MutacoesDeCodigoGitHubTests.Conexao, GitHubSimulado.AppId, 22, new HashSet<string> { "@app" },
                Enum.GetValues<OperacaoDeEscritaDeCodigo>().ToHashSet())],
            nome => nome == "DANTE_GITHUB_APP_DANTE" ? MutacoesDeCodigoGitHubTests.Pem : null);

    private PublicacaoDeBranchesGit Publicacao(RepositoriosGit git) =>
        new(Cadastro(git.Checkout), new TransporteDaPublicacao("file", _ => "file://" + git.Remoto));

    private ClienteDaApiDoGitHub Api() => new(new HttpClient(github), PoliticaDeConsultaDeCi.Padrao, TimeProvider.System,
        (_, _) => Task.CompletedTask, () => 0.5);

    private TokensDeInstalacaoDoGitHubApp Tokens() => tokens ??= new TokensDeInstalacaoDoGitHubApp(new HttpClient(github), TimeProvider.System);

    private MutacoesDeCodigoGitHub Adapter(RepositoriosGit git) =>
        new(Conexoes(), Cadastro(git.Checkout), Api(), new HttpClient(github), Tokens(), Publicacao(git),
            new MutacoesDeCodigoGitHubTests.ConferenciaFalsa(null), esperar: (_, _) => Task.CompletedTask);

    // ---- apoio: eventos e ledger ----

    private static PassoRegistradoDaAtualizacao Do(FaseDaAtualizacao fase, string head, string principal) =>
        new(fase, 500) { Head = head, Principal = principal };

    private static PassoRegistradoDaAtualizacao Integrada(RepositoriosGit git, string head, string principal, string merge) =>
        Do(FaseDaAtualizacao.Integrada, head, principal) with { Commit = merge, Arvore = ArvoreDe(git, merge) };

    // A validação de um commit gravado leva a árvore dele; a de uma resolução (sem commit), a árvore dada.
    private static PassoRegistradoDaAtualizacao Validada(RepositoriosGit git, string head, string principal, string hash,
        SituacaoDaValidacao situacao, string? commit, string? arvore = null) => Do(FaseDaAtualizacao.Validada, head, principal) with
    {
        Hash = hash, Situacao = situacao, Commit = commit, Arvore = commit is null ? arvore : ArvoreDe(git, commit)
    };

    private static Func<Execucao, AprovacaoDeAcao> Publicacao(string commit, RepositoriosGit git) => e => Executada(e,
        CatalogoDeAcoes.PublicarBranch, new()
        {
            ["arquivos"] = "1", ["base"] = git.Base, ["base_branch"] = "main", ["branch"] = Branch, ["commit"] = commit,
            ["commits"] = "1", ["issue"] = "7", ["repositorio_id"] = "42"
        });

    private static Func<Execucao, AprovacaoDeAcao> Abertura(string commit) => e => Executada(e,
        CatalogoDeAcoes.AbrirPullRequest, new()
        {
            ["base_branch"] = "main", ["branch"] = Branch, ["commit"] = commit, ["corpo"] = "Closes #7", ["issue"] = "7",
            ["issue_id"] = "7007", ["repositorio_id"] = "42", ["titulo"] = "Tarefa 7"
        }, ProvaDaAbertura.Criada(500, Branch, "main"));

    private static Func<Execucao, AprovacaoDeAcao> Entrega(string baseDoCommit, string commit) => e => Executada(e,
        CatalogoDeAcoes.EntregarArtefatoDoRoteiro, new()
        {
            ["artefato"] = new string('a', 64), ["autor_email"] = "dante@example.com", ["autor_nome"] = "Dante Bot",
            ["base"] = baseDoCommit, ["branch"] = Branch, ["mensagem"] = "Artefato revisado"
        }, $"Commit {commit} na branch {Branch} sobre {baseDoCommit[..12]}, sem push.");

    private static Func<Execucao, AprovacaoDeAcao> Avanco(string head, string commit, RepositoriosGit git) => e => Executada(e,
        CatalogoDeAcoes.AtualizarBranch, new()
        {
            ["arquivos"] = "1", ["base"] = git.Base, ["base_branch"] = "main", ["branch"] = Branch, ["commit"] = commit,
            ["commits"] = "1", ["head"] = head, ["issue"] = "7", ["pull_request"] = "500", ["pull_request_id"] = "5000",
            ["repositorio_id"] = "42"
        });

    private static AprovacaoDeAcao Executada(Execucao execucao, DefinicaoDeAcao acao, Dictionary<string, string> parametros,
        string resultado = "ok")
    {
        var agora = DateTimeOffset.UtcNow;
        var capacidades = acao == CatalogoDeAcoes.EntregarArtefatoDoRoteiro
            ? EntregaDoArtefatoAppService.Capacidades
            : MutacoesDeCodigoAppService.Capacidades(acao);
        var payload = PayloadDaAcao.Montar(acao, execucao.Id, null, "@app", capacidades, SolicitanteDaAcao.Dono(Canal, Dono),
            JsonSerializer.Serialize(parametros));
        var aprovacao = AprovacaoDeAcao.Solicitar(payload, execucao, execucao, null, agora);
        aprovacao.Aprovar(Canal, Dono, aprovacao.Hash, agora);
        aprovacao.IniciarExecucao(payload, agora);
        aprovacao.Concluir(resultado, agora);
        return aprovacao;
    }

    private PedidoDoMerge Pedido(RepositoriosGit git, IReadOnlyList<Func<Execucao, AprovacaoDeAcao>> ledger,
        IReadOnlyList<PassoRegistradoDaAtualizacao> passos, int daVezAnterior = 0, bool mesmaPr = true)
    {
        var execucao = new Execucao(1, TipoDeExecucao.Avulsa, Canal, Dono, "{}", null, DateTimeOffset.UtcNow);
        // Com vez anterior (#240, AD-165): esta execução corrige a PR que a anterior abriu, e os passos da atualização são da anterior.
        var anterior = new Execucao(2, TipoDeExecucao.Avulsa, Canal, Dono, "{}", null, DateTimeOffset.UtcNow);
        var aprovacoes = ledger.Select((f, i) => f(i < daVezAnterior ? anterior : execucao)).ToList();
        var dona = daVezAnterior > 0 ? anterior : execucao;
        var registrados = passos.Select(p => RegistroDaAtualizacaoDaPr.Evento(dona, p, DateTimeOffset.UtcNow)).ToArray();
        IIssueDaEsteiraRepository? vinculos = null;
        if (daVezAnterior > 0)
        {
            var agora = DateTimeOffset.UtcNow;
            var autorizacao = AutorizacaoPreviaDominioTests.Nova(canal: Canal, dono: Dono, quando: agora.AddMinutes(-10));
            autorizacao.Confirmar(Canal, Dono, autorizacao.Hash, agora.AddMinutes(-9));
            IssueDaEsteira Vez(Execucao e, DateTimeOffset quando, int pr)
            {
                var vez = new IssueDaEsteira(autorizacao, e, 7, quando);
                vez.RegistrarPullRequest(pr, quando);
                return vez;
            }
            var vezes = new[] { Vez(anterior, agora.AddMinutes(-5), mesmaPr ? 500 : 501), Vez(execucao, agora, 500) };
            vinculos = Falso<IIssueDaEsteiraRepository>.Criar((m, argumentos) => m.Name switch
            {
                nameof(IIssueDaEsteiraRepository.ObterDaExecucaoAsync) =>
                    Task.FromResult(vezes.SingleOrDefault(v => v.IdExecucao == (Guid)argumentos[0]!)),
                nameof(IIssueDaEsteiraRepository.ListarDoProjetoAsync) => Task.FromResult<IReadOnlyList<IssueDaEsteira>>(vezes),
                _ => throw new NotSupportedException(m.Name)
            }).Servico;
        }
        var pedido = new PedidoDoMerge(execucao, aprovacoes);
        Func<MethodInfo, object?[], object?> naoUsado = (m, _) => throw new NotSupportedException(m.Name);
        var execucoes = Falso<IExecucaoRepository>.Criar((m, _) => m.Name == nameof(IExecucaoRepository.ObterPorIdAsync)
            ? Task.FromResult<Execucao?>(execucao) : throw new NotSupportedException(m.Name));
        var ledgerFalso = Falso<IAprovacaoDeAcaoRepository>.Criar((m, argumentos) => m.Name switch
        {
            nameof(IAprovacaoDeAcaoRepository.ListarDaExecucaoAsync) => 
                Task.FromResult<IReadOnlyList<AprovacaoDeAcao>>(aprovacoes.Where(a => a.IdExecucao == (Guid)argumentos[0]!).ToArray()),
            nameof(IAprovacaoDeAcaoRepository.ObterPorIdAsync) =>
                Task.FromResult(aprovacoes.FirstOrDefault(a => a.Id == (Guid)argumentos[0]!)),
            _ => throw new NotSupportedException(m.Name)
        });
        var eventos = Falso<IEventoDeOrquestracaoRepository>.Criar((m, argumentos) =>
            m.Name == nameof(IEventoDeOrquestracaoRepository.ListarDaExecucaoAsync)
                ? Task.FromResult<IReadOnlyList<EventoDeOrquestracao>>(registrados.Where(r => r.IdExecucao == (Guid)argumentos[0]!).ToArray()) : throw new NotSupportedException(m.Name));
        var unidade = Falso<IUnitOfWorkDaOrquestracao>.Criar((m, _) => m.Name == nameof(IUnitOfWorkDaOrquestracao.SalvarAlteracoesAsync)
            ? Task.CompletedTask : throw new NotSupportedException(m.Name));
        var real = new AprovacoesDeAcaoAppService(ledgerFalso.Servico, execucoes.Servico, Falso<IEtapaDaExecucaoRepository>.Criar(naoUsado).Servico,
            Falso<IVersaoDoAgenteRepository>.Criar(naoUsado).Servico, Falso<IAgenteRepository>.Criar(naoUsado).Servico, unidade.Servico,
            Falso<IAutorizacaoPreviaRepository>.Criar(naoUsado).Servico, Falso<IIssueDaEsteiraRepository>.Criar(naoUsado).Servico,
            Falso<IEventoDeOrquestracaoRepository>.Criar(naoUsado).Servico);
        var gateway = Falso<IAprovacoesDeAcaoAppService>.Criar((m, argumentos) =>
        {
            switch (m.Name)
            {
                case nameof(IAprovacoesDeAcaoAppService.SolicitarAsync):
                    pedido.Solicitacao = (SolicitacaoDeAcaoDto)argumentos[0]!;
                    return Task.FromResult<PedidoDeAcaoDto>(null!);
                case nameof(IAprovacoesDeAcaoAppService.ExecutarAsync):
                    return real.ExecutarAsync((Guid)argumentos[0]!, (ExecucaoDaAcaoProtegida)argumentos[1]!, (CancellationToken)argumentos[2]!);
                default:
                    throw new NotSupportedException(m.Name);
            }
        });
        var repositorios = Falso<IRepositoriosDeCodigo>.Criar((m, _) => m.Name == nameof(IRepositoriosDeCodigo.Resolver)
            ? new RepositorioDeCodigo("@app", "dono/app", null, MutacoesDeCodigoGitHubTests.Conexao) : throw new NotSupportedException(m.Name));
        var provedor = new ProvedorDeCodigoGitHub(Conexoes(), Cadastro(git.Checkout), Api(), Tokens(), PoliticaDeLeituraDeCodigo.Padrao,
            TimeProvider.System);
        var adapter = Falso<IMutacoesDeCodigo>.Criar((m, _) =>
        {
            pedido.ChamadasAoAdapter++;
            throw new NotSupportedException(m.Name);
        });
        pedido.Servico = new MutacoesDeCodigoAppService(execucoes.Servico, ledgerFalso.Servico, gateway.Servico,
            Falso<ISelecaoDeCandidatasAppService>.Criar(naoUsado).Servico, repositorios.Servico, provedor, Publicacao(git),
            adapter.Servico, null, vinculos, null, eventos.Servico);
        return pedido;
    }

    private sealed class PedidoDoMerge(Execucao execucao, List<AprovacaoDeAcao> ledger)
    {
        public MutacoesDeCodigoAppService Servico { get; set; } = null!;
        public SolicitacaoDeAcaoDto? Solicitacao { get; set; }
        public int ChamadasAoAdapter { get; set; }

        public async Task<IReadOnlyDictionary<string, string>> SolicitarAsync()
        {
            await Servico.SolicitarAtualizacaoAsync(new ProprietarioDaExecucao(Canal, Dono), execucao.Id, "@app", 7, 500, Branch);
            return JsonSerializer.Deserialize<Dictionary<string, string>>(Solicitacao!.ParametrosJson)!;
        }

        public AprovacaoDeAcao Aprovar()
        {
            var agora = DateTimeOffset.UtcNow;
            var payload = PayloadDaAcao.Montar(CatalogoDeAcoes.AtualizarBranch, execucao.Id, null, "@app", Solicitacao!.Capacidades,
                SolicitanteDaAcao.Dono(Canal, Dono), Solicitacao.ParametrosJson);
            var aprovacao = AprovacaoDeAcao.Solicitar(payload, execucao, execucao, null, agora);
            aprovacao.Aprovar(Canal, Dono, aprovacao.Hash, agora);
            ledger.Add(aprovacao);
            return aprovacao;
        }

        public Task<ExecucaoDeAcaoDto?> ExecutarAprovadaAsync(Guid id) =>
            Servico.ExecutarAprovadaAsync(new ProprietarioDaExecucao(Canal, Dono), id);
    }
}
