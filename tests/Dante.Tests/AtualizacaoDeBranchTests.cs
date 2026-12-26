using System.Reflection;
using System.Text.Json;
using Dante.Application.Agentes;
using Dante.Application.Execucoes;
using Dante.Application.IntegracaoDeCi;
using Dante.Application.IntegracaoDeCodigo;
using Dante.Domain.Execucoes;
using Dante.Infrastructure.Contextos;
using Dante.Infrastructure.IntegracaoDeCi;
using Dante.Infrastructure.IntegracaoDeCodigo;

namespace Dante.Tests;

// #416 (AD-131): a esteira avança a branch dante/… de uma PR que ela mesma abriu, só em avanço direto a partir do head
// esperado e sem --force. Contra o GitHub simulado com estado e Git real (remoto bare local), sem rede: head diferente do
// esperado não publica, histórico divergente ou reescrito é recusado, resposta perdida depois do push termina pelo estado
// relido sem segundo push, e o pedido prende o head ao que o próprio D.A.N.T.E. publicou (ledger), não ao que o GitHub mostra.
public sealed class AtualizacaoDeBranchTests : IDisposable
{
    private const string Branch = "dante/codex/e1";
    private const string Canal = AprovacaoDeAcaoDominioTests.Canal;
    private const long Dono = AprovacaoDeAcaoDominioTests.Dono;
    private static readonly RepositorioDeCodigo Repo = MutacoesDeCodigoGitHubTests.Repo;

    private readonly string diretorio = Directory.CreateTempSubdirectory("dante-atualizacao-").FullName;
    private readonly GitHubSimulado github = new();
    private readonly AutorizacaoDeMutacao autorizacao = new(Guid.NewGuid(), new string('c', 64));
    private readonly List<TimeSpan> esperas = [];
    private TokensDeInstalacaoDoGitHubApp? tokens;

    public void Dispose()
    {
        foreach (var arquivo in Directory.EnumerateFiles(diretorio, "*", SearchOption.AllDirectories))
            File.SetAttributes(arquivo, FileAttributes.Normal);
        Directory.Delete(diretorio, recursive: true);
    }

    // ---- adapter: avanço direto ----

    [Fact]
    public async Task AvancaABranchDaPrDoHeadEsperadoComTokenMinimoEUmaVez()
    {
        var (git, c1) = Publicada();
        var c2 = git.Commitar(Branch, ("src/b.txt", "b"));

        var desfecho = Assert.IsType<DesfechoDaMutacaoDeCodigo.Aplicada>(await Adapter(git).ExecutarAsync(Atualizacao(git, c1, c2)));
        Assert.Contains("sem --force", desfecho.Detalhe);
        Assert.Equal(c2, git.ShaRemoto(Branch));
        // contents: write para o push; a PR só é relida.
        Assert.Equal("""{"contents":"write","metadata":"read","pull_requests":"read"}""",
            Assert.Single(github.Emissoes)["permissions"]!.ToJsonString());
        Assert.Single(github.Revogados);
        Assert.Empty(github.Escritas);
        // O checkout de trabalho não mudou de branch nem ganhou ref remota.
        Assert.Equal("main", git.Rodar(git.Checkout, "symbolic-ref", "--short", "HEAD"));
        Assert.Equal("", git.Rodar(git.Checkout, "for-each-ref", "refs/remotes"));

        // A mesma aprovação de novo: a branch relida já está no commit aprovado; nada é enviado.
        Assert.IsType<DesfechoDaMutacaoDeCodigo.JaAplicada>(await Adapter(git).ExecutarAsync(Atualizacao(git, c1, c2)));
        Assert.True(await Adapter(git).EfeitoConfirmadoAsync(Atualizacao(git, c1, c2)));
        Assert.Contains($"Branch remota {Branch}: {c2}", await Adapter(git).ObservarAsync(Atualizacao(git, c1, c2)));
    }

    [Fact]
    public async Task VariosCommitsNovosSobreOAnteriorSaoUmAvanco()
    {
        var (git, c1) = Publicada();
        git.Commitar(Branch, ("src/b.txt", "b"));
        var c3 = git.Commitar(Branch, ("src/c.txt", "c"));
        var inspecao = await Publicacao(git).InspecionarAtualizacaoAsync(Repo, Branch, git.Base, c1);
        Assert.Equal((c3, c1, 2, 3, (string?)null), (inspecao.Commit, inspecao.Head, inspecao.Commits, inspecao.Arquivos, inspecao.Violacao));
        Assert.IsType<DesfechoDaMutacaoDeCodigo.Aplicada>(await Adapter(git).ExecutarAsync(Atualizacao(git, c1, c3, commits: 2, arquivos: 3)));
        Assert.Equal(c3, git.ShaRemoto(Branch));
    }

    [Fact]
    public async Task HeadDiferenteDoEsperadoNaoPublica()
    {
        var (git, c1) = Publicada();
        var c2 = git.Commitar(Branch, ("src/b.txt", "b"));
        // Uma pessoa empurrou um commit na PR depois do pedido.
        var outro = git.Commitar("pessoa", ("src/pessoa.txt", "p"));
        git.Rodar(git.Checkout, "push", "-q", git.Remoto, $"{outro}:refs/heads/{Branch}", "--force");
        var recusa = Recusa(await Adapter(git).ExecutarAsync(Atualizacao(git, c1, c2)));
        Assert.Contains("não publicou", recusa);
        Assert.Contains("fica com o dono", recusa);
        Assert.Equal(outro, git.ShaRemoto(Branch));

        // A branch remota no head esperado, mas a PR mostra outro head: também não publica.
        git.Rodar(git.Checkout, "push", "-q", git.Remoto, $"{c1}:refs/heads/{Branch}", "--force");
        github.Prs[0] = github.Prs[0] with { Head = outro };
        Assert.Contains("não publicou", Recusa(await Adapter(git).ExecutarAsync(Atualizacao(git, c1, c2))));
        Assert.Equal(c1, git.ShaRemoto(Branch));
    }

    [Theory]
    [InlineData("fechada")]
    [InlineData("id")]
    [InlineData("outra_branch")]
    [InlineData("branch_removida")]
    public async Task PrQueNaoEhMaisADoPedidoNaoPublica(string mudanca)
    {
        var (git, c1) = Publicada();
        var c2 = git.Commitar(Branch, ("src/b.txt", "b"));
        switch (mudanca)
        {
            case "fechada": github.Prs[0] = github.Prs[0] with { Estado = "closed" }; break;
            case "id": github.Prs[0] = github.Prs[0] with { Id = 999 }; break;
            case "outra_branch": github.Prs[0] = github.Prs[0] with { Branch = "dante/codex/outra" }; break;
            default: git.Rodar(git.Remoto, "update-ref", "-d", $"refs/heads/{Branch}"); break;
        }
        var recusa = Recusa(await Adapter(git).ExecutarAsync(Atualizacao(git, c1, c2)));
        Assert.Contains(mudanca switch
        {
            "fechada" => "não está aberta", "id" => "ID", "outra_branch" => "não é mais da branch", _ => "não existe mais"
        }, recusa);
        Assert.NotEqual(c2, git.ShaRemoto(Branch));
    }

    [Theory]
    [InlineData("reescrito")]
    [InlineData("divergente")]
    [InlineData("sem_commit_novo")]
    [InlineData("contencao")]
    public async Task HistoricoReescritoOuDivergenteERecusadoAntesDoPush(string caso)
    {
        var (git, c1) = Publicada();
        string commit;
        switch (caso)
        {
            case "reescrito":
                // O mesmo conteúdo, com o commit publicado reescrito (amend): não descende do head da PR.
                git.Rodar(git.Checkout, "checkout", "-q", Branch);
                git.Rodar(git.Checkout, "commit", "-q", "--amend", "-m", "reescrito");
                commit = git.Rodar(git.Checkout, "rev-parse", "HEAD");
                git.Rodar(git.Checkout, "checkout", "-q", "main");
                break;
            case "divergente":
                git.Rodar(git.Checkout, "branch", "-f", Branch, "main");
                commit = git.Commitar(Branch, ("src/x.txt", "x"));
                break;
            case "sem_commit_novo":
                commit = c1;
                break;
            default:
                commit = git.Commitar(Branch, (".github/workflows/ci.yml", "on: push"));
                break;
        }
        var inspecao = await Publicacao(git).InspecionarAtualizacaoAsync(Repo, Branch, git.Base, c1);
        Assert.Contains(caso switch
        {
            "reescrito" or "divergente" => "histórico reescrito ou divergente",
            "sem_commit_novo" => "não tem commits além do head",
            _ => "workflow do GitHub Actions"
        }, inspecao.Violacao);
        if (commit != c1)
            Assert.Contains("Avanço recusado", Recusa(await Adapter(git).ExecutarAsync(Atualizacao(git, c1, commit))));
        Assert.Equal(c1, git.ShaRemoto(Branch));
    }

    [Fact]
    public async Task HeadAusenteOuForaDaBaseEhRecusado()
    {
        var (git, c1) = Publicada();
        git.Commitar(Branch, ("src/b.txt", "b"));
        Assert.Equal("o head da PR não existe no repositório local",
            (await Publicacao(git).InspecionarAtualizacaoAsync(Repo, Branch, git.Base, new string('9', 40))).Violacao);
        Assert.Equal("o head da PR não descende da base publicada",
            (await Publicacao(git).InspecionarAtualizacaoAsync(Repo, Branch, c1, git.Base)).Violacao);
    }

    [Fact]
    public async Task SemForceOGitRecusaOAvancoQueNaoEDireto()
    {
        var (git, c1) = Publicada();
        var divergente = git.Commitar("lado", ("src/lado.txt", "l"));
        var resultado = await Publicacao(git).EmpurrarAsync(Repo, Branch, divergente, "ghs_tokenQualquer0001", default);
        Assert.Equal(SituacaoDoPush.Rejeitado, resultado.Situacao);
        Assert.Equal(c1, git.ShaRemoto(Branch));
    }

    [Fact]
    public async Task RespostaPerdidaDepoisDoPushTerminaPeloEstadoRelidoSemSegundoPush()
    {
        var (git, c1) = Publicada();
        var c2 = git.Commitar(Branch, ("src/b.txt", "b"));
        var registro = Path.Combine(diretorio, "pushes.log");
        var adapter = Adapter(git, GitQuePerdeAResposta(registro, aplicar: true));

        Assert.IsType<DesfechoDaMutacaoDeCodigo.Aplicada>(await adapter.ExecutarAsync(Atualizacao(git, c1, c2)));
        Assert.Equal(c2, git.ShaRemoto(Branch));
        Assert.Single(File.ReadAllLines(registro));
        // A mesma aprovação de novo não chega a outro push.
        Assert.IsType<DesfechoDaMutacaoDeCodigo.JaAplicada>(await adapter.ExecutarAsync(Atualizacao(git, c1, c2)));
        Assert.Single(File.ReadAllLines(registro));
    }

    // O head antigo depois de todas as releituras não prova que o push não aconteceu: Incerta, nunca Recusada.
    [Fact]
    public async Task RespostaPerdidaComHeadAntigoOuSemReleituraFicaIncerta()
    {
        var (git, c1) = Publicada();
        var c2 = git.Commitar(Branch, ("src/b.txt", "b"));
        var registro = Path.Combine(diretorio, "pushes.log");
        var semEfeitoVisivel = Assert.IsType<DesfechoDaMutacaoDeCodigo.Incerta>(await Adapter(git, GitQuePerdeAResposta(registro, aplicar: false))
            .ExecutarAsync(Atualizacao(git, c1, c2)));
        Assert.Contains(c1, semEfeitoVisivel.EstadoObservado);
        Assert.Equal(c1, git.ShaRemoto(Branch));
        Assert.Equal(MutacoesDeCodigoGitHub.EsperasDaReleitura, esperas);
        Assert.Single(File.ReadAllLines(registro));

        // A releitura também falha: Incerta, com o push uma vez só.
        github.Falhar("GET", $"{GitHubSimulado.Repo}/git/ref/heads/{Branch}", System.Net.HttpStatusCode.ServiceUnavailable, vezes: 3, pular: 1);
        var incerta = Assert.IsType<DesfechoDaMutacaoDeCodigo.Incerta>(await Adapter(git, GitQuePerdeAResposta(registro, aplicar: true))
            .ExecutarAsync(Atualizacao(git, c1, c2)));
        Assert.Contains("não pôde ser relida", incerta.Mensagem);
        Assert.Equal(2, File.ReadAllLines(registro).Length);
    }

    // O push sem resposta foi aplicado, e o GitHub só mostra o commit depois de todas as releituras: Incerta, e a conferência
    // por leitura confirma quando ele aparece, sem outro push.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CommitQueSoApareceDepoisDasReleiturasEhConfirmadoPorLeituraSemSegundoPush(bool semConfirmacaoDoRemoto)
    {
        var (git, c1) = Publicada();
        var c2 = git.Commitar(Branch, ("src/b.txt", "b"));
        var registro = Path.Combine(diretorio, "pushes.log");
        // A leitura antes do push, todas as de depois dele e a primeira conferência.
        github.RefsDefasadas[Branch] = (c1, 3 + MutacoesDeCodigoGitHub.EsperasDaReleitura.Length);
        var adapter = Adapter(git, semConfirmacaoDoRemoto ? GitQuePerdeAConfirmacaoDoRemoto(registro) : GitQuePerdeAResposta(registro, aplicar: true));

        Assert.IsType<DesfechoDaMutacaoDeCodigo.Incerta>(await adapter.ExecutarAsync(Atualizacao(git, c1, c2)));
        Assert.Equal(MutacoesDeCodigoGitHub.EsperasDaReleitura, esperas);
        Assert.False(await adapter.EfeitoConfirmadoAsync(Atualizacao(git, c1, c2)));
        Assert.True(await adapter.EfeitoConfirmadoAsync(Atualizacao(git, c1, c2)));
        Assert.Single(File.ReadAllLines(registro));
        Assert.Equal(c2, git.ShaRemoto(Branch));
    }

    // Contraprova: com a rejeição confirmada pelo remoto, o head antigo é a prova de que nada mudou.
    [Fact]
    public async Task RejeicaoConfirmadaComHeadAntigoEhRecusada()
    {
        var (git, c1) = Publicada();
        var c2 = git.Commitar(Branch, ("src/b.txt", "b"));
        ScriptExecutavelDeTeste.Criar(Path.Combine(git.Remoto, "hooks", "pre-receive"), "#!/bin/sh\nexit 1\n");
        Assert.Contains("não teve efeito", Recusa(await Adapter(git).ExecutarAsync(Atualizacao(git, c1, c2))));
        Assert.Equal(c1, git.ShaRemoto(Branch));
        Assert.Empty(esperas);
    }

    // A resposta do push se perde e o GitHub ainda mostra o head antigo nas primeiras releituras: espera (limitada) e termina
    // pelo SHA aprovado, com um único push.
    [Fact]
    public async Task RespostaPerdidaComHeadAntigoNaReleituraTerminaNoCommitAprovadoSemSegundoPush()
    {
        var (git, c1) = Publicada();
        var c2 = git.Commitar(Branch, ("src/b.txt", "b"));
        var registro = Path.Combine(diretorio, "pushes.log");
        // A leitura antes do push e as duas primeiras depois dele mostram c1; a terceira, o estado real.
        github.RefsDefasadas[Branch] = (c1, 3);

        var aplicada = Assert.IsType<DesfechoDaMutacaoDeCodigo.Aplicada>(await Adapter(git, GitQuePerdeAResposta(registro, aplicar: true))
            .ExecutarAsync(Atualizacao(git, c1, c2)));
        Assert.Contains($"para {c2[..12]}", aplicada.Detalhe);
        Assert.Equal(MutacoesDeCodigoGitHub.EsperasDaReleitura[..2], esperas);
        Assert.Single(File.ReadAllLines(registro));
        Assert.Equal(c2, git.ShaRemoto(Branch));
    }

    // O push é aplicado, mas o Git perde a confirmação do remoto: sai com código não zero e marca a ref com '!' e
    // "[remote failure]". Isso não é recusa: a releitura espera (o GitHub ainda mostra o head antigo) e termina no SHA
    // aprovado, com um único push.
    [Fact]
    public async Task FalhaSemConfirmacaoDoRemotoComHeadAntigoNaReleituraTerminaAplicadaSemSegundoPush()
    {
        var (git, c1) = Publicada();
        var c2 = git.Commitar(Branch, ("src/b.txt", "b"));
        var registro = Path.Combine(diretorio, "pushes.log");
        github.RefsDefasadas[Branch] = (c1, 3);

        var aplicada = Assert.IsType<DesfechoDaMutacaoDeCodigo.Aplicada>(
            await Adapter(git, GitQuePerdeAConfirmacaoDoRemoto(registro)).ExecutarAsync(Atualizacao(git, c1, c2)));
        Assert.Contains($"para {c2[..12]}", aplicada.Detalhe);
        Assert.Equal(MutacoesDeCodigoGitHub.EsperasDaReleitura[..2], esperas);
        Assert.Single(File.ReadAllLines(registro));
        Assert.Equal(c2, git.ShaRemoto(Branch));
    }

    // A mesma saída do push direto: o '!' sem recusa confirmada é Inconclusivo, não Rejeitado.
    [Fact]
    public async Task PushSemConfirmacaoDoRemotoEhInconclusivo()
    {
        var (git, c1) = Publicada();
        var c2 = git.Commitar(Branch, ("src/b.txt", "b"));
        var resultado = await Publicacao(git, GitQuePerdeAConfirmacaoDoRemoto(Path.Combine(diretorio, "pushes.log")))
            .EmpurrarAsync(Repo, Branch, c2, "ghs_tokenQualquer0001", default, esperado: c1);
        Assert.Equal(SituacaoDoPush.Inconclusivo, resultado.Situacao);
        Assert.Equal(c2, git.ShaRemoto(Branch));
    }

    // Só a recusa confirmada ("[rejected]" do cliente ou "[remote rejected]" do remoto) é Rejeitado; qualquer outro '!' ou
    // resumo desconhecido fica Inconclusivo, para a releitura decidir.
    [Theory]
    [InlineData("[rejected] (non-fast-forward)", true)]
    [InlineData("[rejected] (fetch first)", true)]
    [InlineData("[rejected] (stale info)", true)]
    [InlineData("[rejected] (atomic push failed)", true)]
    [InlineData("[remote rejected] (pre-receive hook declined)", true)]
    [InlineData("[remote rejected]", true)]
    [InlineData("[remote failure] (remote failed to report status)", false)]
    [InlineData("[remote failure]", false)]
    [InlineData("[no match]", false)]
    [InlineData("[algo novo] (motivo)", false)]
    [InlineData("", false)]
    public void SoARecusaConfirmadaEhRejeitada(string resumo, bool rejeitado)
    {
        var linha = $"!\t{new string('a', 40)}:refs/heads/{Branch}\t{resumo}";
        Assert.Equal(rejeitado ? SituacaoDoPush.Rejeitado : SituacaoDoPush.Inconclusivo,
            PublicacaoDeBranchesGit.Classificar(linha, 1, "erro").Situacao);
        Assert.Equal(SituacaoDoPush.Inconclusivo, PublicacaoDeBranchesGit.Classificar($"!\t{new string('a', 40)}:refs/heads/{Branch}", 1, "erro").Situacao);
        Assert.Equal(SituacaoDoPush.Inconclusivo, PublicacaoDeBranchesGit.Classificar(null, 128, "erro").Situacao);
        // '*' e '=' só valem com saída zero.
        Assert.Equal(SituacaoDoPush.Inconclusivo, PublicacaoDeBranchesGit.Classificar($"*\ta:refs/heads/{Branch}\t[new branch]", 1, "").Situacao);
        Assert.Equal(SituacaoDoPush.Enviado, PublicacaoDeBranchesGit.Classificar($" \ta:refs/heads/{Branch}\tx..y", 0, "").Situacao);
    }

    // Entre a releitura do adapter e o push, alguém remove a branch ou a recua a um ancestral do head esperado (só com força).
    // O head esperado vai no push: o remoto não recria nem avança a branch, e nada é aplicado.
    [Theory]
    [InlineData("removida")]
    [InlineData("recuada")]
    [InlineData("movida")]
    public async Task MudancaDaBranchEntreAReleituraEOPushNaoEhAplicada(string mudanca)
    {
        var (git, c1) = Publicada();
        var c2 = git.Commitar(Branch, ("src/b.txt", "b"));
        var outro = git.Commitar("pessoa", ("src/pessoa.txt", "p"));
        git.Rodar(git.Checkout, "push", "-q", git.Remoto, $"{outro}:refs/heads/pessoa");
        var registro = Path.Combine(diretorio, "pushes.log");
        var antes = mudanca switch
        {
            "removida" => $"git --git-dir '{git.Remoto}' update-ref -d refs/heads/{Branch}",
            "recuada" => $"git --git-dir '{git.Remoto}' update-ref refs/heads/{Branch} {git.Base}",
            _ => $"git --git-dir '{git.Remoto}' update-ref refs/heads/{Branch} {outro}"
        };
        var desfecho = await Adapter(git, GitQueMudaORemotoAntesDoPush(registro, antes)).ExecutarAsync(Atualizacao(git, c1, c2));

        var recusa = Recusa(desfecho);
        Assert.Contains("não publicou", recusa);
        Assert.Contains("fica com o dono", recusa);
        Assert.Single(File.ReadAllLines(registro));
        Assert.Equal(mudanca switch { "removida" => null, "recuada" => git.Base, _ => outro }, git.ShaRemoto(Branch));
    }

    [Fact]
    public async Task PushDoAvancoExigeOHeadEsperadoNaRefESoAvancaAPartirDele()
    {
        var (git, c1) = Publicada();
        var c2 = git.Commitar(Branch, ("src/b.txt", "b"));
        var publicacao = Publicacao(git);
        // A ref remota recuada para a base: sem o head esperado o push a avançaria; com ele, é rejeitado.
        git.Rodar(git.Remoto, "update-ref", $"refs/heads/{Branch}", git.Base);
        Assert.Equal(SituacaoDoPush.Rejeitado,
            (await publicacao.EmpurrarAsync(Repo, Branch, c2, "ghs_tokenQualquer0001", default, esperado: c1)).Situacao);
        Assert.Equal(git.Base, git.ShaRemoto(Branch));
        // Removida: não é recriada.
        git.Rodar(git.Remoto, "update-ref", "-d", $"refs/heads/{Branch}");
        Assert.Equal(SituacaoDoPush.Rejeitado,
            (await publicacao.EmpurrarAsync(Repo, Branch, c2, "ghs_tokenQualquer0001", default, esperado: c1)).Situacao);
        Assert.Null(git.ShaRemoto(Branch));
        // No head esperado: avança.
        git.Rodar(git.Remoto, "update-ref", $"refs/heads/{Branch}", c1);
        Assert.Equal(SituacaoDoPush.Enviado,
            (await publicacao.EmpurrarAsync(Repo, Branch, c2, "ghs_tokenQualquer0001", default, esperado: c1)).Situacao);
        Assert.Equal(c2, git.ShaRemoto(Branch));
        // Um esperado que não é ancestral do commit nem chega ao processo de rede.
        var lado = git.Commitar("lado", ("src/lado.txt", "l"));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            publicacao.EmpurrarAsync(Repo, Branch, lado, "ghs_tokenQualquer0001", default, esperado: c2));
        Assert.Equal(c2, git.ShaRemoto(Branch));

        // O argv: a condição é o valor antigo da mesma ref, sem --force e sem '+'; a branch nova não a leva.
        var avanco = publicacao.PreparoDoPush("/tmp/area/repo.git", Repo, Branch, c2, "ghs_tokenQualquer0001", c1).ArgumentList;
        Assert.Contains($"--force-with-lease=refs/heads/{Branch}:{c1}", avanco);
        Assert.DoesNotContain("--force", avanco);
        Assert.Contains($"{c2}:refs/heads/{Branch}", avanco);
        Assert.True(PublicacaoDeBranchesGit.Permitido(avanco.ToArray()));
        var nova = publicacao.PreparoDoPush("/tmp/area/repo.git", Repo, Branch, c2, "ghs_tokenQualquer0001").ArgumentList;
        Assert.DoesNotContain(nova, a => a.StartsWith("--force", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("--force-with-lease=refs/heads/dante/x:2222222222222222222222222222222222222222", "1111111111111111111111111111111111111111:refs/heads/dante/y")]
    [InlineData("--force-with-lease=refs/heads/dante/x:2222222222222222222222222222222222222222", "+1111111111111111111111111111111111111111:refs/heads/dante/x")]
    [InlineData("--force-with-lease=refs/heads/dante/x", "1111111111111111111111111111111111111111:refs/heads/dante/x")]
    [InlineData("--force-with-lease", "1111111111111111111111111111111111111111:refs/heads/dante/x")]
    [InlineData("--force-with-lease=refs/heads/dante/x:22222222", "1111111111111111111111111111111111111111:refs/heads/dante/x")]
    [InlineData("--force-with-lease=refs/heads/main:2222222222222222222222222222222222222222", "1111111111111111111111111111111111111111:refs/heads/main")]
    [InlineData("--force-with-lease=refs/heads/dante/x:1111111111111111111111111111111111111111", "1111111111111111111111111111111111111111:refs/heads/dante/x")]
    [InlineData("--force", "1111111111111111111111111111111111111111:refs/heads/dante/x")]
    [InlineData("--force-if-includes", "1111111111111111111111111111111111111111:refs/heads/dante/x")]
    public void CondicaoDoAvancoSoComOValorAntigoCompletoDaMesmaRef(string condicao, string refspec)
    {
        Assert.False(PublicacaoDeBranchesGit.Permitido(["push", "--porcelain", "--no-verify", condicao, "url", refspec]));
        Assert.True(PublicacaoDeBranchesGit.Permitido(["push", "--porcelain", "--no-verify",
            "--force-with-lease=refs/heads/dante/x:2222222222222222222222222222222222222222", "url",
            "1111111111111111111111111111111111111111:refs/heads/dante/x"]));
    }

    [Fact]
    public async Task ConexaoSemAOperacaoOuAutorizacaoQueNaoConfereNaoVaiARede()
    {
        var (git, c1) = Publicada();
        var c2 = git.Commitar(Branch, ("src/b.txt", "b"));
        var semOperacao = await Adapter(git, escrita: new HashSet<OperacaoDeEscritaDeCodigo> { OperacaoDeEscritaDeCodigo.PublicarBranch })
            .ExecutarAsync(Atualizacao(git, c1, c2));
        Assert.Equal(MotivoDaFalhaDeCodigo.NaoConfigurado, Assert.IsType<DesfechoDaMutacaoDeCodigo.Recusada>(semOperacao).Motivo);
        var negada = await Adapter(git, conferencia: new MutacoesDeCodigoGitHubTests.ConferenciaFalsa("não confere"))
            .ExecutarAsync(Atualizacao(git, c1, c2));
        Assert.Equal(MotivoDaFalhaDeCodigo.NaoAutorizado, Assert.IsType<DesfechoDaMutacaoDeCodigo.Recusada>(negada).Motivo);
        Assert.Empty(github.Requisicoes);
        Assert.Equal(c1, git.ShaRemoto(Branch));
    }

    [Fact]
    public void ComandoSoAvancaBranchDoDanteParaUmCommitNovo()
    {
        var head = new string('a', 40);
        Assert.Throws<ArgumentException>(() => new AtualizacaoDeBranch(Repo, autorizacao, 7, 500, 5000, Branch, head, head,
            GitHubSimulado.Base, "main", 1, 1));
        Assert.Throws<ArgumentException>(() => new AtualizacaoDeBranch(Repo, autorizacao, 7, 500, 5000, "main", head,
            new string('b', 40), GitHubSimulado.Base, "main", 1, 1));
        // Os parâmetros do comando são exatamente os do contrato da ação (AD-151).
        Assert.Equal(CatalogoDeAcoes.AtualizarBranch.Parametros.Select(p => p.Nome),
            new AtualizacaoDeBranch(Repo, autorizacao, 7, 500, 5000, Branch, head, new string('b', 40), GitHubSimulado.Base,
                "main", 1, 1).Parametros().Keys.Order(StringComparer.Ordinal));
        Assert.Same(CatalogoDeAcoes.AtualizarBranch, ComandosDaAprovacao.Acao(OperacaoDeEscritaDeCodigo.AtualizarBranch));
        Assert.Equal(OperacaoDeEscritaDeCodigo.AtualizarBranch, ConexoesDeCodigoAutorizadas.NomesDasOperacoes["atualizar_branch"]);
    }

    // ---- pedido: o head é o do ledger ----

    [Fact]
    public async Task PedidoPrendeOHeadAoUltimoCommitPublicadoPeloDante()
    {
        var (git, c1) = Publicada();
        var c2 = git.Commitar(Branch, ("src/b.txt", "b"));
        var pedido = Pedido(git, [Publicacao(c1, git), Abertura(c1), Entrega(c1, c2)]);

        var parametros = await pedido.SolicitarAsync();
        Assert.Equal(c1, parametros["head"]);
        Assert.Equal(c2, parametros["commit"]);
        Assert.Equal((git.Base, "1", "2", "500", "5000"),
            (parametros["base"], parametros["commits"], parametros["arquivos"], parametros["pull_request"], parametros["pull_request_id"]));
        var solicitacao = pedido.Solicitacao!;
        Assert.Equal((CatalogoDeAcoes.AtualizarBranch.Nome, "@app"), (solicitacao.Acao, solicitacao.Alvo));
        Assert.Equal(["git.push"], solicitacao.Capacidades);
        // Pedir não escreve.
        Assert.Empty(github.Escritas);
        Assert.Equal(c1, git.ShaRemoto(Branch));

        // Depois de um avanço executado, o próximo parte do commit dele.
        git.Rodar(git.Checkout, "push", "-q", git.Remoto, $"{c2}:refs/heads/{Branch}");
        github.Prs[0] = github.Prs[0] with { Head = c2 };
        var c3 = git.Commitar(Branch, ("src/c.txt", "c"));
        var seguinte = await Pedido(git, [Publicacao(c1, git), Abertura(c1), Entrega(c1, c2), Avanco(c1, c2, git),
            Entrega(c2, c3)]).SolicitarAsync();
        Assert.Equal((c2, c3), (seguinte["head"], seguinte["commit"]));
        // A mesma publicação ou o mesmo avanço executados de novo (JaAplicada) não mudam a cadeia.
        var repetidos = await Pedido(git, [Publicacao(c1, git), Publicacao(c1, git), Abertura(c1), Entrega(c1, c2),
            Avanco(c1, c2, git), Avanco(c1, c2, git), Entrega(c2, c3)]).SolicitarAsync();
        Assert.Equal((c2, c3), (repetidos["head"], repetidos["commit"]));
        // Dois avanços diferentes a partir do mesmo head: o ledger não diz qual é o último, e nada é pedido.
        var bifurcado = Pedido(git, [Publicacao(c1, git), Abertura(c1), Entrega(c1, c2), Avanco(c1, c2, git),
            Avanco(c1, new string('f', 40), git), Entrega(c2, c3)]);
        Assert.Contains("dois avanços", (await Assert.ThrowsAsync<InvalidOperationException>(() => bifurcado.SolicitarAsync())).Message);
        Assert.Null(bifurcado.Solicitacao);
    }

    // O avanço incerto cujo commit aparece no GitHub entra na cadeia: o próximo parte dele, e o commit do próprio D.A.N.T.E. não
    // passa por commit de outra pessoa. O registro continua Incerto.
    [Fact]
    public async Task AvancoIncertoConfirmadoNoGitHubEntraNaCadeia()
    {
        var (git, c1) = Publicada();
        var c2 = git.Commitar(Branch, ("src/b.txt", "b"));
        git.Rodar(git.Checkout, "push", "-q", git.Remoto, $"{c2}:refs/heads/{Branch}");
        github.Prs[0] = github.Prs[0] with { Head = c2 };
        var c3 = git.Commitar(Branch, ("src/c.txt", "c"));
        var seguinte = await Pedido(git, [Publicacao(c1, git), Abertura(c1), Entrega(c1, c2), Incerta(Avanco(c1, c2, git)),
            Entrega(c2, c3)]).SolicitarAsync();
        Assert.Equal((c2, c3), (seguinte["head"], seguinte["commit"]));

        // O avanço executado a partir de c2 prova o incerto, e a PR aberta sobre c1 prova a publicação incerta, sem o GitHub em c1 ou c2.
        git.Rodar(git.Checkout, "push", "-q", git.Remoto, $"{c3}:refs/heads/{Branch}");
        github.Prs[0] = github.Prs[0] with { Head = c3 };
        var c4 = git.Commitar(Branch, ("src/d.txt", "d"));
        var depois = await Pedido(git, [Incerta(Publicacao(c1, git)), Abertura(c1), Entrega(c1, c2), Incerta(Avanco(c1, c2, git)),
            Entrega(c2, c3), Avanco(c2, c3, git), Entrega(c3, c4)]).SolicitarAsync();
        Assert.Equal((c3, c4), (depois["head"], depois["commit"]));
    }

    // #417 (AD-132): depois de um avanço, o head publicado é o dele, e é nele que o CI é disparado. Com o avanço incerto, só se o GitHub
    // mostra a branch no commit; com a PR ainda no commit da abertura, nada.
    [Theory]
    [InlineData("executado", true)]
    [InlineData("incerto_confirmado", true)]
    [InlineData("incerto_sem_efeito", false)]
    [InlineData("incerto_ilegivel", false)]
    [InlineData("pr_atrasada", false)]
    public async Task DisparoDoCiUsaOHeadDoUltimoAvanco(string caso, bool permitido)
    {
        var (git, c1) = Publicada();
        var c2 = git.Commitar(Branch, ("src/b.txt", "b"));
        github.Prs[0] = github.Prs[0] with { Head = caso == "pr_atrasada" ? c1 : c2 };
        var avanco = caso is "executado" or "pr_atrasada" ? Avanco(c1, c2, git) : Incerta(Avanco(c1, c2, git));
        var pedido = Pedido(git, [Publicacao(c1, git), Abertura(c1), Entrega(c1, c2), avanco]);
        pedido.EfeitoNoProvedor = caso switch { "incerto_confirmado" => true, "incerto_sem_efeito" => false, _ => null };

        if (permitido)
        {
            var parametros = await pedido.SolicitarDisparoAsync();
            Assert.Equal((c2, Branch, "dante-ci.yml"), (parametros["head"], parametros["branch"], parametros["workflow"]));
        }
        else
        {
            var recusa = await Assert.ThrowsAsync<InvalidOperationException>(() => pedido.SolicitarDisparoAsync());
            Assert.Contains("não está no head que o D.A.N.T.E. publicou", recusa.Message);
            Assert.Null(pedido.Solicitacao);
        }
        Assert.Empty(github.Escritas);
    }

    // #417 (AD-132): o registro que a abertura gravava antes de exigir a evidência do GitHub não libera escrita na branch.
    [Fact]
    public async Task AberturaDeBuildAnteriorNaoLiberaOAvanco()
    {
        var (git, c1) = Publicada();
        var c2 = git.Commitar(Branch, ("src/b.txt", "b"));
        var pedido = Pedido(git, [Publicacao(c1, git), Abertura(c1, $"PR #500 aberta de {Branch} para main, sem merge."), Entrega(c1, c2)]);
        Assert.Contains("não foi aberta pelo D.A.N.T.E.", (await Assert.ThrowsAsync<InvalidOperationException>(() => pedido.SolicitarAsync())).Message);
        Assert.Null(pedido.Solicitacao);
    }

    // Ainda sem aparecer, o push pode ter acontecido: nada é pedido de novo, nem como commit de outra pessoa.
    [Fact]
    public async Task AvancoIncertoSemEfeitoVisivelNaoEhReenviado()
    {
        var (git, c1) = Publicada();
        var c2 = git.Commitar(Branch, ("src/b.txt", "b"));
        var pedido = Pedido(git, [Publicacao(c1, git), Abertura(c1), Entrega(c1, c2), Incerta(Avanco(c1, c2, git))]);
        var recusa = await Assert.ThrowsAsync<InvalidOperationException>(() => pedido.SolicitarAsync());
        Assert.Contains("ficou incerto e ainda não aparece", recusa.Message);
        Assert.Null(pedido.Solicitacao);
        Assert.Empty(github.Escritas);
    }

    [Theory]
    [InlineData("commit_de_pessoa_na_pr")]
    [InlineData("branch_remota_de_pessoa")]
    [InlineData("pr_de_outra_via")]
    [InlineData("sem_publicacao")]
    [InlineData("issue_pronta")]
    [InlineData("historico_reescrito")]
    public async Task PedidoRecusadoNaoChegaAoGateway(string caso)
    {
        var (git, c1) = Publicada();
        var c2 = git.Commitar(Branch, ("src/b.txt", "b"));
        var outro = new string('e', 40);
        IReadOnlyList<AprovacaoDeAcao> Ledger(Execucao e) => caso switch
        {
            "pr_de_outra_via" => [Publicacao(c1, git)(e), Entrega(c1, c2)(e)],
            "sem_publicacao" => [Abertura(c1)(e), Entrega(c1, c2)(e)],
            _ => [Publicacao(c1, git)(e), Abertura(c1)(e), Entrega(c1, c2)(e)]
        };
        switch (caso)
        {
            case "commit_de_pessoa_na_pr": github.Prs[0] = github.Prs[0] with { Head = outro }; break;
            case "branch_remota_de_pessoa":
                git.Rodar(git.Checkout, "push", "-q", git.Remoto, $"{git.Commitar("pessoa", ("p.txt", "p"))}:refs/heads/{Branch}", "--force");
                break;
            case "issue_pronta":
                github.Issues[7].Labels.Remove("status:in-progress");
                github.Issues[7].Labels.Add("status:ready");
                break;
            case "historico_reescrito": git.Rodar(git.Checkout, "branch", "-f", Branch, "main"); git.Commitar(Branch, ("x.txt", "x")); break;
        }
        var pedido = Pedido(git, Ledger);
        var recusa = await Assert.ThrowsAnyAsync<InvalidOperationException>(() => pedido.SolicitarAsync());
        // Commit de outra pessoa é o aviso ao dono (o mesmo que a remontagem grava); o resto, recusa comum.
        Assert.Equal(caso is "commit_de_pessoa_na_pr" or "branch_remota_de_pessoa"
            ? typeof(RemontagemRecusadaComAvisoException) : typeof(InvalidOperationException), recusa.GetType());
        Assert.Contains(caso switch
        {
            "commit_de_pessoa_na_pr" or "branch_remota_de_pessoa" => "fica com o dono",
            "pr_de_outra_via" => "não foi aberta pelo D.A.N.T.E.",
            "sem_publicacao" => "não foi publicada pelo D.A.N.T.E.",
            "issue_pronta" => "nada foi pedido",
            _ => "histórico reescrito ou divergente"
        }, recusa.Message);
        Assert.Null(pedido.Solicitacao);
    }

    // A correção de uma PR devolvida pela revisão humana (#240, AD-165) é outra execução: a publicação e a abertura estão no ledger da vez
    // anterior, e o vínculo dela, nascido na PR, liga as duas. Sem esse vínculo, ou com outra PR nele, a branch não é desta execução.
    [Fact]
    public async Task ACorrecaoDevolvidaAvancaABranchQueAVezAnteriorPublicou()
    {
        var (git, c1) = Publicada();
        var c2 = git.Commitar(Branch, ("src/b.txt", "b"));
        github.Issues[7].Labels.Remove("status:in-progress");
        github.Issues[7].Labels.Add("status:review");
        Func<Execucao, IReadOnlyList<AprovacaoDeAcao>> anterior = e => [Publicacao(c1, git)(e), Abertura(c1)(e)];

        var correcao = Pedido(git, e => [Entrega(c1, c2)(e)], anterior);
        var parametros = await correcao.SolicitarAsync();
        Assert.Equal((c1, c2, git.Base, "500"), (parametros["head"], parametros["commit"], parametros["base"], parametros["pull_request"]));

        // Sem o vínculo com a PR, só o ledger próprio conta, e ele não publicou a branch.
        var sem = Pedido(git, e => [Entrega(c1, c2)(e)]);
        Assert.Contains("não foi publicada pelo D.A.N.T.E.", (await Assert.ThrowsAsync<InvalidOperationException>(() => sem.SolicitarAsync())).Message);
        // O vínculo é de outra PR: a vez anterior não é herdada.
        var outra = Pedido(git, e => [Entrega(c1, c2)(e)], anterior, prDoVinculo: 501);
        Assert.Contains("não foi publicada pelo D.A.N.T.E.", (await Assert.ThrowsAsync<InvalidOperationException>(() => outra.SolicitarAsync())).Message);
        Assert.Null(outra.Solicitacao);
    }

    [Fact]
    public async Task IssueEmRevisaoAindaAceitaACorrecao()
    {
        var (git, c1) = Publicada();
        var c2 = git.Commitar(Branch, ("src/b.txt", "b"));
        github.Issues[7].Labels.Remove("status:in-progress");
        github.Issues[7].Labels.Add("status:review");
        Assert.Equal(c1, (await Pedido(git, [Publicacao(c1, git), Abertura(c1), Entrega(c1, c2)]).SolicitarAsync())["head"]);
    }

    // A prova de que a PR é a que o D.A.N.T.E. criou: a abertura executada que a criou (Aplicada, com o número dela) sobre
    // um commit da cadeia publicada. PR substituta com o mesmo head, PR que já existia ("já aplicada") ou abertura sobre
    // outro commit não servem.
    [Theory]
    [InlineData("substituta")]
    [InlineData("preexistente")]
    [InlineData("fora_da_cadeia")]
    [InlineData("resultado_generico")]
    public async Task PrQueODanteNaoCriouNaoRecebeAvanco(string caso)
    {
        var (git, c1) = Publicada();
        var c2 = git.Commitar(Branch, ("src/b.txt", "b"));
        var numero = 500;
        Func<Execucao, AprovacaoDeAcao> abertura = Abertura(c1);
        switch (caso)
        {
            case "substituta":
                // A PR original fechada, e outra aberta à mão da mesma branch, no mesmo head.
                github.Prs[0] = github.Prs[0] with { Estado = "closed" };
                github.Prs.Add(new GitHubSimulado.PrSimulado(501, 5010, Branch, c1, "main", "open"));
                numero = 501;
                break;
            case "preexistente":
                abertura = Abertura(c1, resultado: $"Já aplicada: PR #500 já aberta de {Branch}.");
                break;
            case "fora_da_cadeia":
                abertura = Abertura(new string('f', 40));
                break;
            default:
                abertura = Abertura(c1, resultado: "ok");
                break;
        }
        var pedido = Pedido(git, [Publicacao(c1, git), abertura, Entrega(c1, c2)]);
        var recusa = await Assert.ThrowsAsync<InvalidOperationException>(() => pedido.SolicitarAsync(numero));
        Assert.Contains($"A PR #{numero} não foi aberta pelo D.A.N.T.E.", recusa.Message);
        Assert.Null(pedido.Solicitacao);

        // A mesma PR, com a prova da criação dela, recebe o pedido (contraprova).
        if (caso != "substituta")
            Assert.Equal(c2, (await Pedido(git, [Publicacao(c1, git), Abertura(c1), Entrega(c1, c2)]).SolicitarAsync())["commit"]);
    }

    // O commit que avança é o da entrega do artefato revisado, gravada sobre o head publicado. Um commit posto na branch local
    // por outra via, ou uma entrega sobre outro pai, não vira pedido.
    [Theory]
    [InlineData("sem_entrega")]
    [InlineData("entrega_de_outro_commit")]
    [InlineData("entrega_sobre_outro_pai")]
    [InlineData("commit_alheio_sobre_a_entrega")]
    public async Task SoACommitDaEntregaRevisadaSobreOHeadPublicadoEhPedido(string caso)
    {
        var (git, c1) = Publicada();
        var c2 = git.Commitar(Branch, ("src/b.txt", "b"));
        IReadOnlyList<Func<Execucao, AprovacaoDeAcao>> ledger = caso switch
        {
            "sem_entrega" => [Publicacao(c1, git), Abertura(c1)],
            "entrega_de_outro_commit" => [Publicacao(c1, git), Abertura(c1), Entrega(c1, new string('d', 40))],
            "entrega_sobre_outro_pai" => [Publicacao(c1, git), Abertura(c1), Entrega(git.Base, c2)],
            _ => [Publicacao(c1, git), Abertura(c1), Entrega(c1, c2)]
        };
        if (caso == "commit_alheio_sobre_a_entrega") git.Commitar(Branch, ("src/alheio.txt", "x"));
        var pedido = Pedido(git, ledger);
        var recusa = await Assert.ThrowsAsync<InvalidOperationException>(() => pedido.SolicitarAsync());
        Assert.Contains("não é a entrega do artefato revisado", recusa.Message);
        Assert.Null(pedido.Solicitacao);
    }

    // A aprovação já dada, e uma pessoa empurra na PR antes da execução: a remontagem pelo gateway cancela sem push e grava o
    // aviso específico ao dono (o commit dela e que a correção fica com ele), não o motivo genérico.
    [Theory]
    [InlineData("branch_e_pr")]
    [InlineData("so_a_pr")]
    public async Task CommitDePessoaDepoisDaAprovacaoCancelaPeloGatewayComAvisoAoDonoESemPush(string onde)
    {
        var (git, c1) = Publicada();
        var c2 = git.Commitar(Branch, ("src/b.txt", "b"));
        var pedido = Pedido(git, [Publicacao(c1, git), Abertura(c1), Entrega(c1, c2)]);
        await pedido.SolicitarAsync();
        var aprovacao = pedido.Aprovar();

        var outro = git.Commitar("pessoa", ("src/pessoa.txt", "p"));
        if (onde == "branch_e_pr") git.Rodar(git.Checkout, "push", "-q", git.Remoto, $"{outro}:refs/heads/{Branch}", "--force");
        github.Prs[0] = github.Prs[0] with { Head = outro };
        var resultado = await pedido.ExecutarAprovadaAsync(aprovacao.Id);

        Assert.Equal(ResultadoDaExecucaoDeAcao.Revogada, resultado!.Resultado);
        Assert.Equal(EstadoDaAprovacaoDeAcao.Cancelada, aprovacao.Estado);
        Assert.Null(aprovacao.IniciadaEm);
        Assert.Equal($"A PR #500 tem commit que o D.A.N.T.E. não publicou (branch {Branch} em {outro[..12]}, esperado " +
                     $"{c1[..12]}); nada foi pedido nem enviado, e a correção fica com o dono.", aprovacao.Motivo);
        Assert.Equal(aprovacao.Motivo, resultado.Aprovacao!.Motivo);
        Assert.Equal(0, pedido.ChamadasAoAdapter);
        Assert.Equal(onde == "branch_e_pr" ? outro : c1, git.ShaRemoto(Branch));
    }

    // Contraprova: uma remontagem impossível por outro motivo (a branch local reescrita) mantém o motivo genérico.
    [Fact]
    public async Task OutraRemontagemImpossivelMantemOMotivoGenerico()
    {
        var (git, c1) = Publicada();
        var c2 = git.Commitar(Branch, ("src/b.txt", "b"));
        var pedido = Pedido(git, [Publicacao(c1, git), Abertura(c1), Entrega(c1, c2)]);
        await pedido.SolicitarAsync();
        var aprovacao = pedido.Aprovar();
        git.Rodar(git.Checkout, "branch", "-f", Branch, "main");
        git.Commitar(Branch, ("src/x.txt", "x"));

        var resultado = await pedido.ExecutarAprovadaAsync(aprovacao.Id);
        Assert.Equal(ResultadoDaExecucaoDeAcao.Revogada, resultado!.Resultado);
        Assert.Equal((EstadoDaAprovacaoDeAcao.Cancelada, AprovacoesDeAcaoAppService.MotivoDoPayloadIrreproduzivel),
            (aprovacao.Estado, aprovacao.Motivo));
        Assert.Equal(0, pedido.ChamadasAoAdapter);
        Assert.Equal(c1, git.ShaRemoto(Branch));
    }

    // ---- apoio: Git e adapter ----

    // Checkout com a branch publicada no remoto (o commit c1), a PR #500 aberta dela e a Issue #7 em andamento.
    private (RepositoriosGit Git, string C1) Publicada()
    {
        var git = new RepositoriosGit(diretorio);
        var c1 = git.Commitar(Branch, ("src/a.txt", "a"));
        git.Rodar(git.Checkout, "push", "-q", git.Remoto, $"{c1}:refs/heads/{Branch}");
        github.RemotoGit = git.Remoto;
        github.Prs.Add(new GitHubSimulado.PrSimulado(500, 5000, Branch, c1, "main", "open"));
        var issue = new GitHubSimulado.IssueSimulada(7);
        issue.Labels.Remove("status:ready");
        issue.Labels.Add("status:in-progress");
        github.Issues[7] = issue;
        return (git, c1);
    }

    private AtualizacaoDeBranch Atualizacao(RepositoriosGit git, string head, string commit, int commits = 1, int arquivos = 2) =>
        new(Repo, autorizacao, 7, 500, 5000, Branch, head, commit, git.Base, "main", commits, arquivos);

    // Um git que roda o push de verdade (ou não) e perde a resposta: sai com erro e sem a linha do --porcelain.
    private string GitQuePerdeAResposta(string registro, bool aplicar)
    {
        var caminho = Path.Combine(diretorio, $"git-perde-{Guid.NewGuid():N}");
        ScriptExecutavelDeTeste.Criar(caminho, "#!/bin/sh\n" +
            "for a in \"$@\"; do if [ \"$a\" = push ]; then\n" +
            $"  echo push >> '{registro}'\n" +
            (aplicar ? "  git \"$@\" >/dev/null 2>&1\n" : "") +
            "  exit 128\nfi; done\nexec git \"$@\"\n");
        return caminho;
    }

    // Um git que aplica o push de verdade e depois responde como se o remoto não tivesse confirmado: '!' com
    // "[remote failure] (remote failed to report status)" e código não zero.
    private string GitQuePerdeAConfirmacaoDoRemoto(string registro)
    {
        var caminho = Path.Combine(diretorio, $"git-falha-{Guid.NewGuid():N}");
        ScriptExecutavelDeTeste.Criar(caminho, "#!/bin/sh\n" +
            "for a in \"$@\"; do if [ \"$a\" = push ]; then\n" +
            $"  echo push >> '{registro}'\n" +
            "  git \"$@\" >/dev/null 2>&1\n" +
            "  for r; do ultimo=\"$r\"; done\n" +
            "  echo \"To remoto\"\n" +
            "  printf '!\\t%s\\t[remote failure] (remote failed to report status)\\n' \"$ultimo\"\n" +
            "  echo Done\n" +
            "  echo 'error: failed to push some refs' >&2\n" +
            "  exit 1\nfi; done\nexec git \"$@\"\n");
        return caminho;
    }

    // Um git que, ao receber o push, primeiro muda a branch no remoto (o intervalo entre a releitura e o push) e então roda
    // o push de verdade.
    private string GitQueMudaORemotoAntesDoPush(string registro, string antes)
    {
        var caminho = Path.Combine(diretorio, $"git-muda-{Guid.NewGuid():N}");
        ScriptExecutavelDeTeste.Criar(caminho, "#!/bin/sh\n" +
            "for a in \"$@\"; do if [ \"$a\" = push ]; then\n" +
            $"  echo push >> '{registro}'\n" +
            $"  {antes}\n" +
            "  break\nfi; done\nexec git \"$@\"\n");
        return caminho;
    }

    private RepositoryRegistry Cadastro(string checkout)
    {
        var catalogo = Path.Combine(diretorio, $"repositories-{Guid.NewGuid():N}.json");
        File.WriteAllText(catalogo, JsonSerializer.Serialize(new object[] { new { Alias = "@app", Path = checkout, GitHub = "dono/app" } }));
        return new RepositoryRegistry(catalogo);
    }

    private ConexoesDeCodigoAutorizadas Conexoes(IReadOnlySet<OperacaoDeEscritaDeCodigo>? escrita = null) =>
        new([new ConexaoDeAppDoGitHub(MutacoesDeCodigoGitHubTests.Conexao, GitHubSimulado.AppId, 22, new HashSet<string> { "@app" },
                escrita ?? Enum.GetValues<OperacaoDeEscritaDeCodigo>().ToHashSet())],
            nome => nome == "DANTE_GITHUB_APP_DANTE" ? MutacoesDeCodigoGitHubTests.Pem : null);

    private PublicacaoDeBranchesGit Publicacao(RepositoriosGit git, string executavel = "git") =>
        new(Cadastro(git.Checkout), new TransporteDaPublicacao("file", _ => "file://" + git.Remoto), executavel: executavel);

    private ClienteDaApiDoGitHub Api() => new(new HttpClient(github), PoliticaDeConsultaDeCi.Padrao, TimeProvider.System,
        (_, _) => Task.CompletedTask, () => 0.5);

    private TokensDeInstalacaoDoGitHubApp Tokens() => tokens ??= new TokensDeInstalacaoDoGitHubApp(new HttpClient(github), TimeProvider.System);

    private MutacoesDeCodigoGitHub Adapter(RepositoriosGit git, string executavel = "git",
        IReadOnlySet<OperacaoDeEscritaDeCodigo>? escrita = null, IConferenciaDeMutacaoAutorizada? conferencia = null) =>
        new(Conexoes(escrita), Cadastro(git.Checkout), Api(), new HttpClient(github), Tokens(), Publicacao(git, executavel),
            conferencia ?? new MutacoesDeCodigoGitHubTests.ConferenciaFalsa(null), esperar: (espera, _) =>
            {
                esperas.Add(espera);
                return Task.CompletedTask;
            });

    private static string Recusa(DesfechoDaMutacaoDeCodigo desfecho) =>
        Assert.IsType<DesfechoDaMutacaoDeCodigo.Recusada>(desfecho).Mensagem;

    // ---- apoio: pedido pelo AppService, com o ledger em memória ----

    private Func<Execucao, AprovacaoDeAcao> Publicacao(string commit, RepositoriosGit git) => e => Executada(e,
        CatalogoDeAcoes.PublicarBranch, new()
        {
            ["arquivos"] = "1", ["base"] = git.Base, ["base_branch"] = "main", ["branch"] = Branch, ["commit"] = commit,
            ["commits"] = "1", ["issue"] = "7", ["repositorio_id"] = "42"
        });

    // A abertura executada; o resultado padrão é o que o adapter grava quando ele mesmo criou a PR #500.
    private static Func<Execucao, AprovacaoDeAcao> Abertura(string commit, string? resultado = null) => e => Executada(e,
        CatalogoDeAcoes.AbrirPullRequest, new()
        {
            ["base_branch"] = "main", ["branch"] = Branch, ["commit"] = commit, ["corpo"] = "Closes #7", ["issue"] = "7",
            ["issue_id"] = "7007", ["repositorio_id"] = "42", ["titulo"] = "Tarefa 7"
        }, resultado ?? ProvaDaAbertura.Criada(500, Branch, "main"));

    // A entrega executada do artefato: o commit novo sobre a base dada, como a entrega grava no resultado.
    private static Func<Execucao, AprovacaoDeAcao> Entrega(string baseDoCommit, string commit) => e => Executada(e,
        CatalogoDeAcoes.EntregarArtefatoDoRoteiro, new()
        {
            ["artefato"] = new string('a', 64), ["autor_email"] = "dante@example.com", ["autor_nome"] = "Dante Bot",
            ["base"] = baseDoCommit, ["branch"] = Branch, ["mensagem"] = "Artefato revisado"
        }, $"Commit {commit} na branch {Branch} sobre {baseDoCommit[..12]}, sem push.");

    private static Func<Execucao, AprovacaoDeAcao> Avanco(string head, string commit, RepositoriosGit git) => e => Executada(e,
        CatalogoDeAcoes.AtualizarBranch, new()
        {
            ["arquivos"] = "2", ["base"] = git.Base, ["base_branch"] = "main", ["branch"] = Branch, ["commit"] = commit,
            ["commits"] = "1", ["head"] = head, ["issue"] = "7", ["pull_request"] = "500", ["pull_request_id"] = "5000",
            ["repositorio_id"] = "42"
        });

    // A mesma ação, com o efeito desconhecido.
    private static Func<Execucao, AprovacaoDeAcao> Incerta(Func<Execucao, AprovacaoDeAcao> acao) => e =>
    {
        var modelo = acao(e);
        return Encerrada(e, CatalogoDeAcoes.Obter(modelo.Acao)!, JsonSerializer.Deserialize<Dictionary<string, string>>(
            JsonDocument.Parse(modelo.Payload).RootElement.GetProperty("parametros").GetRawText())!, null);
    };

    private static AprovacaoDeAcao Executada(Execucao execucao, DefinicaoDeAcao acao, Dictionary<string, string> parametros,
        string resultado = "ok") => Encerrada(execucao, acao, parametros, resultado);

    private static AprovacaoDeAcao Encerrada(Execucao execucao, DefinicaoDeAcao acao, Dictionary<string, string> parametros,
        string? resultado)
    {
        var agora = DateTimeOffset.UtcNow;
        var capacidades = acao == CatalogoDeAcoes.EntregarArtefatoDoRoteiro
            ? EntregaDoArtefatoAppService.Capacidades
            : MutacoesDeCodigoAppService.Capacidades(acao);
        var payload = PayloadDaAcao.Montar(acao, execucao.Id, null, "@app", capacidades,
            SolicitanteDaAcao.Dono(Canal, Dono), JsonSerializer.Serialize(parametros));
        var aprovacao = AprovacaoDeAcao.Solicitar(payload, execucao, execucao, null, agora);
        aprovacao.Aprovar(Canal, Dono, aprovacao.Hash, agora);
        aprovacao.IniciarExecucao(payload, agora);
        if (resultado is null) aprovacao.MarcarIncerta("Push sem resposta.", null, agora);
        else aprovacao.Concluir(resultado, agora);
        return aprovacao;
    }

    private PedidoDeAtualizacao Pedido(RepositoriosGit git, IReadOnlyList<Func<Execucao, AprovacaoDeAcao>> ledger) =>
        Pedido(git, e => ledger.Select(f => f(e)).ToArray());

    // anterior: a vez da Issue que publicou e abriu a PR, quando esta execução é a correção dela devolvida pela revisão (#240, AD-165).
    // prDoVinculo: a PR com que o vínculo da correção nasceu.
    private PedidoDeAtualizacao Pedido(RepositoriosGit git, Func<Execucao, IReadOnlyList<AprovacaoDeAcao>> ledger,
        Func<Execucao, IReadOnlyList<AprovacaoDeAcao>>? anterior = null, int prDoVinculo = 500)
    {
        var execucao = new Execucao(1, TipoDeExecucao.Avulsa, Canal, Dono, "{}", null, DateTimeOffset.UtcNow);
        var aprovacoes = ledger(execucao).ToList();
        var pedido = new PedidoDeAtualizacao(execucao, aprovacoes);
        var execucoes = Falso<IExecucaoRepository>.Criar((m, _) => m.Name == nameof(IExecucaoRepository.ObterPorIdAsync)
            ? Task.FromResult<Execucao?>(execucao) : throw new NotSupportedException(m.Name));
        var ledgers = new Dictionary<Guid, List<AprovacaoDeAcao>> { [execucao.Id] = aprovacoes };
        IIssueDaEsteiraRepository? vinculos = null;
        if (anterior is not null)
        {
            var agora = DateTimeOffset.UtcNow;
            var operacao = AutorizacaoPrevia.Permanente("@app", Canal, Dono, new string('a', 64), [new GrupoAutorizado("eng", new string('b', 64))],
                AutorizacaoPrevia.AcoesAutorizaveis, 3, 3, agora.AddHours(-2));
            operacao.Confirmar(Canal, Dono, operacao.Hash, agora.AddHours(-2));
            var primeira = new Execucao(2, TipoDeExecucao.Avulsa, Canal, Dono, "{}", null, agora.AddHours(-2));
            ledgers[primeira.Id] = anterior(primeira).ToList();
            var original = new IssueDaEsteira(operacao, primeira, 7, agora.AddHours(-2));
            original.RegistrarPullRequest(500, agora.AddHours(-2));
            var correcao = new IssueDaEsteira(operacao, execucao, 7, agora.AddHours(-1), 2);
            correcao.RegistrarPullRequest(prDoVinculo, agora.AddHours(-1));
            vinculos = Falso<IIssueDaEsteiraRepository>.Criar((m, argumentos) => m.Name switch
            {
                nameof(IIssueDaEsteiraRepository.ObterDaExecucaoAsync) => Task.FromResult<IssueDaEsteira?>(
                    new[] { original, correcao }.SingleOrDefault(i => i.IdExecucao == (Guid)argumentos[0]!)),
                nameof(IIssueDaEsteiraRepository.ListarDoProjetoAsync) => Task.FromResult<IReadOnlyList<IssueDaEsteira>>([original, correcao]),
                _ => throw new NotSupportedException(m.Name)
            }).Servico;
        }
        var ledgerFalso = Falso<IAprovacaoDeAcaoRepository>.Criar((m, argumentos) => m.Name switch
        {
            nameof(IAprovacaoDeAcaoRepository.ListarDaExecucaoAsync) => Task.FromResult<IReadOnlyList<AprovacaoDeAcao>>(
                ledgers.GetValueOrDefault((Guid)argumentos[0]!)?.ToArray() ?? []),
            nameof(IAprovacaoDeAcaoRepository.ObterPorIdAsync) =>
                Task.FromResult(ledgers.Values.SelectMany(l => l).FirstOrDefault(a => a.Id == (Guid)argumentos[0]!)),
            _ => throw new NotSupportedException(m.Name)
        });
        // O gateway de verdade (AD-72) para executar; o pedido só é capturado, como faria o SolicitarAsync dele.
        Func<MethodInfo, object?[], object?> naoUsado = (m, _) => throw new NotSupportedException(m.Name);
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
            if (m.Name == nameof(IMutacoesDeCodigo.EfeitoConfirmadoAsync)) return Task.FromResult(pedido.EfeitoNoProvedor);
            pedido.ChamadasAoAdapter++;
            throw new NotSupportedException(m.Name);
        });
        pedido.Servico = new MutacoesDeCodigoAppService(execucoes.Servico, ledgerFalso.Servico, gateway.Servico,
            Falso<ISelecaoDeCandidatasAppService>.Criar(naoUsado).Servico, repositorios.Servico, provedor, Publicacao(git),
            adapter.Servico, new DisparosDeCiConfigurados([new DisparoDeCi("@app", "dante-ci.yml", "dante/")]), vinculos);
        return pedido;
    }

    private sealed class PedidoDeAtualizacao(Execucao execucao, List<AprovacaoDeAcao> ledger)
    {
        public MutacoesDeCodigoAppService Servico { get; set; } = null!;
        public SolicitacaoDeAcaoDto? Solicitacao { get; set; }
        public int ChamadasAoAdapter { get; set; }
        // O que o provedor responde sobre um push incerto; nulo é ilegível.
        public bool? EfeitoNoProvedor { get; set; }

        public async Task<IReadOnlyDictionary<string, string>> SolicitarDisparoAsync()
        {
            await Servico.SolicitarDisparoDeCiAsync(new ProprietarioDaExecucao(Canal, Dono), execucao.Id, "@app", 500);
            return JsonSerializer.Deserialize<Dictionary<string, string>>(Solicitacao!.ParametrosJson)!;
        }

        public async Task<IReadOnlyDictionary<string, string>> SolicitarAsync(int pullRequest = 500)
        {
            await Servico.SolicitarAtualizacaoAsync(new ProprietarioDaExecucao(Canal, Dono), execucao.Id, "@app", 7, pullRequest, Branch);
            return JsonSerializer.Deserialize<Dictionary<string, string>>(Solicitacao!.ParametrosJson)!;
        }

        // O pedido capturado, gravado e aprovado pelo dono, como o gateway faria.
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
