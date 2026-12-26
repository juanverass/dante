using System.Diagnostics;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Dante.Application.Execucoes;
using Dante.Application.IntegracaoDeCi;
using Dante.Application.IntegracaoDeCodigo;
using Dante.Domain.Execucoes;
using Dante.Infrastructure.Contextos;
using Dante.Infrastructure.IntegracaoDeCi;
using Dante.Infrastructure.IntegracaoDeCodigo;
using Dante.Worker.Coordenacao;

namespace Dante.Tests;

// #350: adapter GitHub de escrita (IMutacoesDeCodigo) e Git fechado da publicação, contra o GitHub simulado com estado e
// um remoto Git local. Sem rede, sem App real, sem token pessoal. Cobre a conferência da autorização antes de qualquer
// rede, a liberação por operação, o token dedicado com permissões exatas e revogado, as rotas fechadas, a releitura
// depois de escrita sem resposta (sem repetição às cegas), 401/403/404/409/422/429/5xx, idempotência pelo estado relido e
// pelo marcador da própria App, divergência de SHA (CAS), contenção de caminhos, concorrência e o push sem credencial no
// argv, sem herança de ambiente e sem a configuração do repositório de trabalho.
public sealed partial class MutacoesDeCodigoGitHubTests : IDisposable
{
    internal static readonly ConexaoDeCodigo Conexao = new("dante", "secret://host/DANTE_GITHUB_APP_DANTE");
    internal static readonly RepositorioDeCodigo Repo = new("@app", "dono/app", GitHubSimulado.IdDoRepositorio, Conexao);
    internal static readonly string Pem = RSA.Create(2048).ExportRSAPrivateKeyPem();
    private const string Politica = "abababababababababababababababababababababababababababababababab";
    private const string Head = "2222222222222222222222222222222222222222";

    private readonly string diretorio = Directory.CreateTempSubdirectory("dante-mutacoes-").FullName;
    private readonly GitHubSimulado github = new();
    private readonly List<TimeSpan> esperas = [];
    private readonly AutorizacaoDeMutacao autorizacao = new(Guid.NewGuid(), new string('c', 64));

    public void Dispose()
    {
        foreach (var arquivo in Directory.EnumerateFiles(diretorio, "*", SearchOption.AllDirectories))
            File.SetAttributes(arquivo, FileAttributes.Normal);
        Directory.Delete(diretorio, recursive: true);
    }

    // ---- autorização antes de qualquer rede ----

    [Fact]
    public async Task SemConferenciaOuComAutorizacaoQueNaoConfereNadaVaiARede()
    {
        Issue(7);
        var semLedger = await Adapter(conferencia: null).ExecutarAsync(Claim());
        Assert.Equal(MotivoDaFalhaDeCodigo.NaoConfigurado, Assert.IsType<DesfechoDaMutacaoDeCodigo.Recusada>(semLedger).Motivo);
        var conferencia = new ConferenciaFalsa("A mutação não corresponde a uma ação aprovada em execução; nada foi escrito.");
        var negada = await Adapter(conferencia).ExecutarAsync(Claim());
        Assert.Equal(MotivoDaFalhaDeCodigo.NaoAutorizado, Assert.IsType<DesfechoDaMutacaoDeCodigo.Recusada>(negada).Motivo);
        Assert.Equal([Claim()], conferencia.Conferidos);
        Assert.Empty(github.Requisicoes);
    }

    [Fact]
    public async Task ConexaoSemAEscritaDaOperacaoOuOutroRepositorioNaoVaiARede()
    {
        Issue(7);
        var soComentario = await Adapter(escrita: new HashSet<OperacaoDeEscritaDeCodigo> { OperacaoDeEscritaDeCodigo.ComentarRevisao }).ExecutarAsync(Claim());
        Assert.Equal(MotivoDaFalhaDeCodigo.NaoConfigurado, Assert.IsType<DesfechoDaMutacaoDeCodigo.Recusada>(soComentario).Motivo);
        var outro = new RepositorioDeCodigo("@outro", "dono/outro", 43, Conexao);
        var foraDaConexao = await Adapter().ExecutarAsync(Claim(outro));
        Assert.Equal(MotivoDaFalhaDeCodigo.NaoAutorizado, Assert.IsType<DesfechoDaMutacaoDeCodigo.Recusada>(foraDaConexao).Motivo);
        Assert.Empty(github.Requisicoes);
    }

    // ---- claim ----

    [Fact]
    public async Task ClaimTrocaOStatusComentaUmaVezComTokenDedicadoERevogado()
    {
        Issue(7);
        var desfecho = await Adapter().ExecutarAsync(Claim());

        Assert.IsType<DesfechoDaMutacaoDeCodigo.Aplicada>(desfecho);
        Assert.Equal(["esteira:autorizada", "status:in-progress"], github.Issues[7].Labels.Order());
        // Acrescenta antes de remover: nunca uma Issue sem status no meio.
        Assert.Equal(
        [
            ("POST", $"{GitHubSimulado.Repo}/issues/7/labels"), ("DELETE", $"{GitHubSimulado.Repo}/issues/7/labels/status%3Aready"),
            ("POST", $"{GitHubSimulado.Repo}/issues/7/comments")
        ], github.Escritas);
        var (corpo, app) = Assert.Single(github.Issues[7].Comentarios);
        Assert.Equal(GitHubSimulado.AppId, app);
        Assert.EndsWith(autorizacao.Marcador, corpo);
        // Token só de issues: write, só deste repositório, emitido para esta mutação e revogado ao fim.
        var emissao = Assert.Single(github.Emissoes);
        Assert.Equal("""{"issues":"write","metadata":"read"}""", emissao["permissions"]!.ToJsonString());
        Assert.Equal("""["app"]""", emissao["repositories"]!.ToJsonString());
        var token = Assert.Single(github.Revogados);
        Assert.All(github.Requisicoes.Where(r => r.Caminho.StartsWith(GitHubSimulado.Repo, StringComparison.Ordinal)),
            r => Assert.Equal($"Bearer {token}", r.Autorizacao));

        // Repetir a mesma aprovação: o estado relido e o comentário da própria App provam o efeito; nada é escrito.
        var repetida = await Adapter().ExecutarAsync(Claim());
        Assert.IsType<DesfechoDaMutacaoDeCodigo.JaAplicada>(repetida);
        Assert.Equal(3, github.Escritas.Count());
        Assert.Equal(2, github.Revogados.Distinct().Count());
    }

    [Fact]
    public async Task ClaimJaEmAndamentoPorOutraViaOuComMarcadorForjadoNaoEAssinado()
    {
        var issue = Issue(7, "status:in-progress");
        Assert.Contains("outra via", Recusa(await Adapter().ExecutarAsync(Claim())));
        // O marcador num comentário de pessoa (não da App) não engana a idempotência.
        issue.Comentarios.Add(("copiado " + autorizacao.Marcador, null));
        Assert.Contains("outra via", Recusa(await Adapter().ExecutarAsync(Claim())));
        Assert.Empty(github.Escritas);
    }

    [Theory]
    [InlineData("status:blocked")]
    [InlineData("status:ready", "status:review")]
    public async Task ClaimComStatusAlteradoNaoEscreve(params string[] status)
    {
        var issue = Issue(7, status);
        Assert.Contains("mudaram", Recusa(await Adapter().ExecutarAsync(Claim())));
        Assert.Empty(github.Escritas);
        _ = issue;
    }

    [Fact]
    public async Task ClaimDeOutraIssueComOMesmoNumeroNaoEscreve()
    {
        Issue(7).Id = 999;
        var recusa = Assert.IsType<DesfechoDaMutacaoDeCodigo.Recusada>(await Adapter().ExecutarAsync(Claim()));
        Assert.Equal(MotivoDaFalhaDeCodigo.Inconsistente, recusa.Motivo);
        Assert.Empty(github.Escritas);
    }

    [Fact]
    public async Task LabelAplicadaComARespostaPerdidaEConferidaNaReleituraSemRepetir()
    {
        Issue(7);
        github.Falhar("POST", $"{GitHubSimulado.Repo}/issues/7/labels", depoisDeAplicar: true);
        Assert.IsType<DesfechoDaMutacaoDeCodigo.Aplicada>(await Adapter().ExecutarAsync(Claim()));
        Assert.Single(github.Escritas, e => e == ("POST", $"{GitHubSimulado.Repo}/issues/7/labels"));
        Assert.Equal(["esteira:autorizada", "status:in-progress"], github.Issues[7].Labels.Order());
    }

    [Fact]
    public async Task LabelSemRespostaESemEfeitoNaoRemoveOStatusAtual()
    {
        Issue(7);
        github.Falhar("POST", $"{GitHubSimulado.Repo}/issues/7/labels", HttpStatusCode.BadGateway);
        Assert.Contains("não teve efeito", Recusa(await Adapter().ExecutarAsync(Claim())));
        Assert.DoesNotContain(github.Escritas, e => e.Metodo == "DELETE");
        Assert.Equal(["esteira:autorizada", "status:ready"], github.Issues[7].Labels.Order());
    }

    [Fact]
    public async Task ClaimPelaMetadeOuSemReleituraFicaIncertoComOEstadoObservado()
    {
        Issue(7);
        github.Falhar("DELETE", $"{GitHubSimulado.Repo}/issues/7/labels", HttpStatusCode.Forbidden);
        var metade = Assert.IsType<DesfechoDaMutacaoDeCodigo.Incerta>(await Adapter().ExecutarAsync(Claim()));
        Assert.Equal("Labels de status da Issue #7: status:in-progress, status:ready.", metade.EstadoObservado);

        Issue(8);
        github.Falhar("DELETE", $"{GitHubSimulado.Repo}/issues/8/labels", depoisDeAplicar: true);
        github.Falhar("GET", $"{GitHubSimulado.Repo}/issues/8", HttpStatusCode.ServiceUnavailable, vezes: 3, pular: 1);
        var semReleitura = Assert.IsType<DesfechoDaMutacaoDeCodigo.Incerta>(await Adapter().ExecutarAsync(Claim(numero: 8)));
        Assert.Contains("não pôde ser relida", semReleitura.Mensagem);
        // Nada foi repetido às cegas: uma escrita de cada.
        Assert.Single(github.Escritas, e => e == ("DELETE", $"{GitHubSimulado.Repo}/issues/8/labels/status%3Aready"));
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, MotivoDaFalhaDeCodigo.NaoAutorizado)]
    [InlineData(HttpStatusCode.Forbidden, MotivoDaFalhaDeCodigo.SemPermissao)]
    [InlineData(HttpStatusCode.NotFound, MotivoDaFalhaDeCodigo.NaoEncontrado)]
    [InlineData(HttpStatusCode.Conflict, MotivoDaFalhaDeCodigo.Inconsistente)]
    [InlineData(HttpStatusCode.UnprocessableEntity, MotivoDaFalhaDeCodigo.Inconsistente)]
    [InlineData(HttpStatusCode.TooManyRequests, MotivoDaFalhaDeCodigo.LimiteDeTaxa)]
    public async Task EscritaRecusadaPeloGitHubNaoTemEfeitoNemContinua(HttpStatusCode status, MotivoDaFalhaDeCodigo motivo)
    {
        Issue(7);
        github.Falhar("POST", $"{GitHubSimulado.Repo}/issues/7/labels", status);
        var recusa = Assert.IsType<DesfechoDaMutacaoDeCodigo.Recusada>(await Adapter().ExecutarAsync(Claim()));
        Assert.Equal(motivo, recusa.Motivo);
        Assert.Single(github.Escritas);
        Assert.Equal(["esteira:autorizada", "status:ready"], github.Issues[7].Labels.Order());
        Assert.Single(github.Revogados);
    }

    [Theory]
    [InlineData("administration", "write")]
    [InlineData("contents", "write")]
    [InlineData("issues", "admin")]
    public async Task TokenComPermissaoAlemDaPedidaEDescartadoSemEscrever(string permissao, string nivel)
    {
        Issue(7);
        github.PermissoesEmitidas = pedidas =>
        {
            var emitidas = pedidas.DeepClone().AsObject();
            emitidas[permissao] = nivel;
            return emitidas;
        };
        var recusa = Assert.IsType<DesfechoDaMutacaoDeCodigo.Recusada>(await Adapter().ExecutarAsync(Claim()));
        Assert.Equal(MotivoDaFalhaDeCodigo.Inconsistente, recusa.Motivo);
        Assert.Empty(github.Escritas);
    }

    [Fact]
    public async Task TokenDeOutroRepositorioOuSoDeLeituraNaoEscreve()
    {
        Issue(7);
        github.RepositorioEmitido = "dono/outro";
        Assert.Equal(MotivoDaFalhaDeCodigo.Inconsistente,
            Assert.IsType<DesfechoDaMutacaoDeCodigo.Recusada>(await Adapter().ExecutarAsync(Claim())).Motivo);
        Assert.Empty(github.Escritas);

        // Um token que vale menos (só leitura) é aceito como credencial, mas o GitHub não deixa escrever com ele.
        github.RepositorioEmitido = "dono/app";
        github.PermissoesEmitidas = _ => new JsonObject { ["issues"] = "read", ["metadata"] = "read" };
        Assert.Equal(MotivoDaFalhaDeCodigo.SemPermissao,
            Assert.IsType<DesfechoDaMutacaoDeCodigo.Recusada>(await Adapter().ExecutarAsync(Claim())).Motivo);
        Assert.Equal(["esteira:autorizada", "status:ready"], github.Issues[7].Labels.Order());
    }

    [Fact]
    public async Task EscritaNuncaReaproveitaOTokenDeLeitura()
    {
        Issue(7);
        var leitura = Provedor();
        await leitura.ObterRepositorioAsync(Repo);
        await Adapter().ExecutarAsync(Claim());
        Assert.Equal(["""{"contents":"read","issues":"read","metadata":"read","pull_requests":"read"}""",
            """{"issues":"write","metadata":"read"}"""], github.Emissoes.Select(e => e["permissions"]!.ToJsonString()));
        var tokenDeLeitura = github.Requisicoes.First(r => r.Caminho == GitHubSimulado.Repo).Autorizacao;
        Assert.DoesNotContain(github.Requisicoes, r => r.Metodo != "GET" && r.Autorizacao == tokenDeLeitura);
        // O de leitura continua no cache, nunca revogado pela escrita.
        Assert.NotEqual($"Bearer {Assert.Single(github.Revogados)}", tokenDeLeitura);
    }

    [Fact]
    public async Task ObservacaoUsaSoOTokenDeLeitura()
    {
        Issue(7, "status:in-progress");
        var estado = await Adapter().ObservarAsync(Claim());
        Assert.Equal("Issue #7: status status:in-progress; comentário de claim ausente.", estado);
        Assert.Equal("""{"contents":"read","issues":"read","metadata":"read","pull_requests":"read"}""",
            Assert.Single(github.Emissoes)["permissions"]!.ToJsonString());
        Assert.Empty(github.Escritas);
    }

    // ---- pull request ----

    [Fact]
    public async Task PullRequestAbertaUmaVezPelaBranchDeOrigem()
    {
        github.Refs["dante/codex/e1"] = Head;
        var desfecho = Assert.IsType<DesfechoDaMutacaoDeCodigo.Aplicada>(await Adapter().ExecutarAsync(Pr()));
        Assert.Contains("PR #500", desfecho.Detalhe);
        var criacao = JsonNode.Parse(github.Requisicoes.Single(r => r.Metodo == "POST" && r.Caminho.EndsWith("/pulls")).Corpo!)!;
        Assert.Equal(("dante/codex/e1", "main", false), (criacao["head"]!.GetValue<string>(), criacao["base"]!.GetValue<string>(),
            criacao["maintainer_can_modify"]!.GetValue<bool>()));
        Assert.StartsWith("Closes #7", criacao["body"]!.GetValue<string>());
        Assert.EndsWith(autorizacao.Marcador, criacao["body"]!.GetValue<string>());
        Assert.Equal("""{"contents":"read","metadata":"read","pull_requests":"write"}""",
            Assert.Single(github.Emissoes)["permissions"]!.ToJsonString());

        Assert.IsType<DesfechoDaMutacaoDeCodigo.JaAplicada>(await Adapter().ExecutarAsync(Pr()));
        Assert.Single(github.Escritas);
    }

    [Fact]
    public async Task PullRequestComBranchDivergenteOuPrFechadaNaoCria()
    {
        github.Refs["dante/codex/e1"] = "3333333333333333333333333333333333333333";
        Assert.Contains("não está no commit aprovado", Recusa(await Adapter().ExecutarAsync(Pr())));
        github.Refs["dante/codex/e1"] = Head;
        github.Prs.Add(new GitHubSimulado.PrSimulado(40, 400, "dante/codex/e1", Head, "main", "closed"));
        Assert.Contains("Já existe a PR #40", Recusa(await Adapter().ExecutarAsync(Pr())));
        Assert.Empty(github.Escritas);
    }

    [Fact]
    public async Task PullRequestCriadaComARespostaPerdidaEReconhecidaNaReleitura()
    {
        github.Refs["dante/codex/e1"] = Head;
        github.Falhar("POST", $"{GitHubSimulado.Repo}/pulls", depoisDeAplicar: true);
        Assert.IsType<DesfechoDaMutacaoDeCodigo.Aplicada>(await Adapter().ExecutarAsync(Pr()));
        Assert.Single(github.Prs);
        Assert.Single(github.Escritas);

        // Recusada pela validação e ausente na releitura: sem efeito, conferido.
        github.Refs["dante/codex/e2"] = Head;
        github.Falhar("POST", $"{GitHubSimulado.Repo}/pulls", HttpStatusCode.UnprocessableEntity);
        Assert.Contains("não foi criada", Recusa(await Adapter().ExecutarAsync(Pr("dante/codex/e2"))));
    }

    [Fact]
    public async Task PullRequestSemRespostaESemReleituraFicaIncerta()
    {
        github.Refs["dante/codex/e1"] = Head;
        github.Falhar("POST", $"{GitHubSimulado.Repo}/pulls", depoisDeAplicar: true);
        github.Falhar("GET", $"{GitHubSimulado.Repo}/pulls?", HttpStatusCode.InternalServerError, vezes: 3, pular: 1);
        Assert.IsType<DesfechoDaMutacaoDeCodigo.Incerta>(await Adapter().ExecutarAsync(Pr()));
        Assert.Single(github.Escritas);
    }

    // #417 (AD-132): a resposta aceita prova a criação só quando aponta a PR relida (número e ID); sem corpo, vale a autoria da App.
    [Fact]
    public async Task RespostaDaCriacaoSoProvaQuandoApontaAPrRelida()
    {
        github.Refs["dante/codex/e1"] = Head;
        github.AdulterarCriacaoDePr = pr => { pr["id"] = 999999; return pr; };
        var divergente = Assert.IsType<DesfechoDaMutacaoDeCodigo.Incerta>(await Adapter().ExecutarAsync(Pr()));
        Assert.DoesNotContain(ProvaDaAbertura.Criada(500, "dante/codex/e1", "main"), divergente.Mensagem + divergente.EstadoObservado);

        github.Refs["dante/codex/e2"] = Head;
        github.AdulterarCriacaoDePr = _ => null;
        var semCorpo = Assert.IsType<DesfechoDaMutacaoDeCodigo.Aplicada>(await Adapter().ExecutarAsync(Pr("dante/codex/e2")));
        Assert.Equal(ProvaDaAbertura.Criada(501, "dante/codex/e2", "main"), semCorpo.Detalhe);
        Assert.Contains(github.Requisicoes, r => r.Metodo == "GET" && r.Caminho.EndsWith("/issues/501", StringComparison.Ordinal));

        // Sem corpo e a PR não é da App: incerta.
        github.Refs["dante/codex/e3"] = Head;
        github.AdulterarCriacaoDePr = pr =>
        {
            github.Prs[^1] = github.Prs[^1] with { App = null };
            return null;
        };
        Assert.IsType<DesfechoDaMutacaoDeCodigo.Incerta>(await Adapter().ExecutarAsync(Pr("dante/codex/e3")));
    }

    // #416 (AD-131): Aplicada (a prova de que o D.A.N.T.E. criou a PR, com o número dela) só com evidência do provedor: a
    // resposta da criação com o número e o ID da PR relida, ou a PR relida declarada criada por esta App com o marcador desta
    // aprovação. Resposta perdida depois da criação continua Aplicada; uma PR que outra pessoa abriu da mesma branch no
    // intervalo (a criação então falha) não vira abertura do D.A.N.T.E., nem com o marcador copiado no corpo.
    [Fact]
    public async Task SoAPrComOMarcadorDestaAprovacaoProvaACriacao()
    {
        github.Refs["dante/codex/e1"] = Head;
        github.Falhar("POST", $"{GitHubSimulado.Repo}/pulls", depoisDeAplicar: true);
        var criada = Assert.IsType<DesfechoDaMutacaoDeCodigo.Aplicada>(await Adapter().ExecutarAsync(Pr()));
        Assert.Equal(ProvaDaAbertura.Criada(500, "dante/codex/e1", "main"), criada.Detalhe);
        Assert.Contains(autorizacao.Marcador, github.Prs[0].Corpo);
        Assert.Single(github.Escritas);

        github.Refs["dante/codex/e2"] = Head;
        // A conferência antes da criação ainda não vê a PR que uma pessoa acabou de abrir; a criação é recusada pelo GitHub.
        github.AtrasarPrs = 1;
        github.Prs.Add(new GitHubSimulado.PrSimulado(700, 7000, "dante/codex/e2", Head, "main", "open", "Aberta à mão."));
        var escritas = github.Escritas.Count();
        var recusa = Recusa(await Adapter().ExecutarAsync(Pr("dante/codex/e2")));
        Assert.Contains("A PR #700 da branch dante/codex/e2 não foi criada por esta aprovação", recusa);
        Assert.Equal(escritas + 1, github.Escritas.Count());
        Assert.Equal(2, github.Prs.Count);

        // A mesma PR já aberta antes do pedido: "já aplicada", que não é prova de criação.
        var ja = Assert.IsType<DesfechoDaMutacaoDeCodigo.JaAplicada>(await Adapter().ExecutarAsync(Pr("dante/codex/e2")));
        Assert.DoesNotContain("aberta de dante/codex/e2 para", ja.Detalhe);
    }

    // #416 (AD-131): o marcador desta aprovação copiado no corpo de uma PR manual não prova a criação, com a criação
    // recusada pelo GitHub ou sem resposta. Nada além do único POST é escrito.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task MarcadorCopiadoNumaPrDeOutraAutoriaNaoProvaACriacao(bool recusadaPeloGitHub)
    {
        github.Refs["dante/codex/e2"] = Head;
        github.AtrasarPrs = 1;
        github.Prs.Add(new GitHubSimulado.PrSimulado(700, 7000, "dante/codex/e2", Head, "main", "open",
            "Aberta à mão.\n\n" + autorizacao.Marcador));
        if (recusadaPeloGitHub) github.Falhar("POST", $"{GitHubSimulado.Repo}/pulls", HttpStatusCode.UnprocessableEntity);
        else github.Falhar("POST", $"{GitHubSimulado.Repo}/pulls");

        var recusa = Recusa(await Adapter().ExecutarAsync(Pr("dante/codex/e2")));
        Assert.Contains("A PR #700 da branch dante/codex/e2 não foi criada por esta aprovação", recusa);
        Assert.Single(github.Escritas);
        Assert.Single(github.Prs);
    }

    // #416 (AD-131): a PR criada com a resposta perdida aparece na lista, mas a leitura da prova falha. Não há prova de
    // criação nem "nada foi criado": fica incerta, com um único POST.
    [Fact]
    public async Task CriacaoSemRespostaComProvaIlegivelFicaIncerta()
    {
        github.Refs["dante/codex/e1"] = Head;
        github.Falhar("POST", $"{GitHubSimulado.Repo}/pulls", depoisDeAplicar: true);
        github.Falhar("GET", $"{GitHubSimulado.Repo}/issues/500", HttpStatusCode.InternalServerError, vezes: 5);
        var incerta = Assert.IsType<DesfechoDaMutacaoDeCodigo.Incerta>(await Adapter().ExecutarAsync(Pr()));
        Assert.DoesNotContain(ProvaDaAbertura.Criada(500, "dante/codex/e1", "main"), incerta.Mensagem + incerta.EstadoObservado);
        Assert.Single(github.Escritas);
        Assert.Single(github.Prs);
    }

    // #416 (AD-131): uma PR da mesma App sem o marcador desta aprovação (de outra aprovação, ou com o marcador removido do
    // corpo editável) não prova a criação, mas também não prova outra autoria: depois do POST sem resposta, fica incerta,
    // sem prova de criação e sem "nada foi criado", com um único POST.
    [Fact]
    public async Task PrDaMesmaAppSemOMarcadorDestaAprovacaoFicaIncerta()
    {
        github.Refs["dante/codex/e2"] = Head;
        github.AtrasarPrs = 1;
        github.Prs.Add(new GitHubSimulado.PrSimulado(700, 7000, "dante/codex/e2", Head, "main", "open", "Outra aprovação.",
            GitHubSimulado.AppId));
        github.Falhar("POST", $"{GitHubSimulado.Repo}/pulls");
        var incerta = Assert.IsType<DesfechoDaMutacaoDeCodigo.Incerta>(await Adapter().ExecutarAsync(Pr("dante/codex/e2")));
        Assert.DoesNotContain("nada foi criado", incerta.Mensagem + incerta.EstadoObservado);
        Assert.DoesNotContain(ProvaDaAbertura.Criada(700, "dante/codex/e2", "main"), incerta.Mensagem + incerta.EstadoObservado);
        Assert.Single(github.Escritas);
    }

    // #416 (AD-131): POST aplicado sem resposta e a PR relida com a proveniência ausente, inválida ou incompleta. Prova
    // insuficiente não é autoria alheia: fica incerta, sem prova de criação, sem "nada foi criado" e com um único POST,
    // mesmo com o marcador desta aprovação no corpo.
    [Theory]
    [InlineData("ausente")]
    [InlineData("texto")]
    [InlineData("numero")]
    [InlineData("objeto_sem_id")]
    [InlineData("id_texto")]
    [InlineData("id_zero")]
    [InlineData("nulo_sem_autor")]
    [InlineData("nulo_autor_bot")]
    [InlineData("nulo_autor_sem_tipo")]
    public async Task ProvenienciaInsuficienteDepoisDaCriacaoSemRespostaFicaIncerta(string forma)
    {
        github.Refs["dante/codex/e1"] = Head;
        github.Falhar("POST", $"{GitHubSimulado.Repo}/pulls", depoisDeAplicar: true);
        github.AjustarPrComoIssue = issue =>
        {
            switch (forma)
            {
                case "ausente": issue.Remove("performed_via_github_app"); break;
                case "texto": issue["performed_via_github_app"] = "dante"; break;
                case "numero": issue["performed_via_github_app"] = GitHubSimulado.AppId; break;
                case "objeto_sem_id": issue["performed_via_github_app"] = new JsonObject { ["slug"] = "dante" }; break;
                case "id_texto": issue["performed_via_github_app"] = new JsonObject { ["id"] = "1" }; break;
                case "id_zero": issue["performed_via_github_app"] = new JsonObject { ["id"] = 0 }; break;
                case "nulo_sem_autor": issue["performed_via_github_app"] = null; issue.Remove("user"); break;
                case "nulo_autor_bot": issue["performed_via_github_app"] = null; break;
                case "nulo_autor_sem_tipo":
                    issue["performed_via_github_app"] = null;
                    issue["user"] = new JsonObject { ["id"] = 5, ["login"] = "pessoa" };
                    break;
            }
        };
        var incerta = Assert.IsType<DesfechoDaMutacaoDeCodigo.Incerta>(await Adapter().ExecutarAsync(Pr()));
        Assert.DoesNotContain("nada foi criado", incerta.Mensagem + incerta.EstadoObservado);
        Assert.DoesNotContain(ProvaDaAbertura.Criada(500, "dante/codex/e1", "main"), incerta.Mensagem + incerta.EstadoObservado);
        Assert.Contains(autorizacao.Marcador, github.Prs[0].Corpo);
        Assert.Single(github.Escritas);
        Assert.Single(github.Prs);
    }

    // #416 (AD-131): só a prova positiva de outra autoria recusa a criação sem resposta: outra App declarada, ou nenhuma App
    // declarada explicitamente com o autor uma conta de pessoa. Um único POST.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OutraAutoriaProvadaRecusaACriacaoSemResposta(bool outraApp)
    {
        github.Refs["dante/codex/e2"] = Head;
        github.AtrasarPrs = 1;
        github.Prs.Add(new GitHubSimulado.PrSimulado(700, 7000, "dante/codex/e2", Head, "main", "open",
            "Aberta por outro.\n\n" + autorizacao.Marcador, outraApp ? GitHubSimulado.AppId + 1 : null));
        github.Falhar("POST", $"{GitHubSimulado.Repo}/pulls");
        Assert.Contains("A PR #700 da branch dante/codex/e2 não foi criada por esta aprovação",
            Recusa(await Adapter().ExecutarAsync(Pr("dante/codex/e2"))));
        Assert.Single(github.Escritas);
    }

    // #454 (AD-144): criada, mas a lista do GitHub ainda não a mostra. Só a leitura se repete.
    [Fact]
    public async Task PullRequestQueDemoraAAparecerEhRelidaSemCriarOutra()
    {
        github.Refs["dante/codex/e1"] = Head;
        github.AtrasarPrs = 1 + MutacoesDeCodigoGitHub.EsperasDaReleitura.Length;
        Assert.IsType<DesfechoDaMutacaoDeCodigo.Aplicada>(await Adapter().ExecutarAsync(Pr()));
        Assert.Equal(MutacoesDeCodigoGitHub.EsperasDaReleitura, esperas);
        Assert.Single(github.Escritas);

        // Além do limite, fica incerta, sem criar outra.
        github.Refs["dante/codex/e2"] = Head;
        github.AtrasarPrs = 2 + MutacoesDeCodigoGitHub.EsperasDaReleitura.Length;
        Assert.IsType<DesfechoDaMutacaoDeCodigo.Incerta>(await Adapter().ExecutarAsync(Pr("dante/codex/e2")));
        Assert.Equal(2, github.Escritas.Count());
    }

    // ---- comentário de revisão ----

    [Fact]
    public async Task RevisaoPresaAoHeadRevisadoEPublicadaUmaVez()
    {
        github.Prs.Add(new GitHubSimulado.PrSimulado(12, 120, "dante/codex/e1", "3333333333333333333333333333333333333333", "main", "open"));
        Assert.Contains("head da PR mudou", Recusa(await Adapter().ExecutarAsync(Revisao())));
        Assert.Empty(github.Escritas);

        github.Prs[0] = github.Prs[0] with { Head = Head };
        Assert.IsType<DesfechoDaMutacaoDeCodigo.Aplicada>(await Adapter().ExecutarAsync(Revisao()));
        Assert.IsType<DesfechoDaMutacaoDeCodigo.JaAplicada>(await Adapter().ExecutarAsync(Revisao()));
        var (corpo, _) = Assert.Single(github.ComentariosDePr[12]);
        Assert.Equal("Revisão: aprovado com ressalvas.\n\n" + autorizacao.Marcador, corpo);
        Assert.Equal("""{"metadata":"read","pull_requests":"write"}""", github.Emissoes[0]["permissions"]!.ToJsonString());
    }

    [Fact]
    public async Task RevisaoSemRespostaDecideNaReleitura()
    {
        github.Prs.Add(new GitHubSimulado.PrSimulado(12, 120, "dante/codex/e1", Head, "main", "open"));
        github.Falhar("POST", $"{GitHubSimulado.Repo}/issues/12/comments", depoisDeAplicar: true);
        Assert.IsType<DesfechoDaMutacaoDeCodigo.Aplicada>(await Adapter().ExecutarAsync(Revisao()));
        Assert.Single(github.ComentariosDePr[12]);

        github.Prs.Add(new GitHubSimulado.PrSimulado(13, 130, "dante/codex/e2", Head, "main", "open"));
        github.Falhar("POST", $"{GitHubSimulado.Repo}/issues/13/comments", HttpStatusCode.BadGateway);
        Assert.Contains("conferido na releitura", Recusa(await Adapter().ExecutarAsync(Revisao(13, 130))));

        github.Prs.Add(new GitHubSimulado.PrSimulado(14, 140, "dante/codex/e3", Head, "main", "open"));
        github.Falhar("POST", $"{GitHubSimulado.Repo}/issues/14/comments", depoisDeAplicar: true);
        github.Falhar("GET", $"{GitHubSimulado.Repo}/issues/14/comments", HttpStatusCode.ServiceUnavailable, vezes: 3, pular: 1);
        Assert.IsType<DesfechoDaMutacaoDeCodigo.Incerta>(await Adapter().ExecutarAsync(Revisao(14, 140)));
    }

    [Fact]
    public async Task RevisaoEmPrFechadaOuDeOutroIdNaoEscreve()
    {
        github.Prs.Add(new GitHubSimulado.PrSimulado(12, 999, "dante/codex/e1", Head, "main", "open"));
        Assert.Contains("ID", Recusa(await Adapter().ExecutarAsync(Revisao())));
        github.Prs[0] = github.Prs[0] with { Id = 120, Estado = "merged" };
        Assert.Contains("não está aberta", Recusa(await Adapter().ExecutarAsync(Revisao())));
        Assert.Empty(github.Escritas);
    }

    // ---- encaminhamento para revisão (#352) ----

    [Fact]
    public async Task EncaminhamentoReleAPrETrocaOStatusUmaVez()
    {
        var issue = Issue(7, "status:in-progress");
        github.Prs.Add(new GitHubSimulado.PrSimulado(500, 5000, "dante/codex/e1", Head, "main", "open"));

        var desfecho = Assert.IsType<DesfechoDaMutacaoDeCodigo.Aplicada>(await Adapter().ExecutarAsync(Encaminhamento()));
        Assert.Equal("Issue #7: status:in-progress → status:review; comentário publicado.", desfecho.Detalhe);
        Assert.Equal(["esteira:autorizada", "status:review"], issue.Labels.Order());
        Assert.EndsWith(autorizacao.Marcador, Assert.Single(issue.Comentarios).Corpo);
        Assert.Equal("""{"issues":"write","metadata":"read","pull_requests":"read"}""",
            Assert.Single(github.Emissoes)["permissions"]!.ToJsonString());
        Assert.Single(github.Revogados);

        // A mesma aprovação de novo: o comentário da App prova o efeito, nada é escrito.
        Assert.IsType<DesfechoDaMutacaoDeCodigo.JaAplicada>(await Adapter().ExecutarAsync(Encaminhamento()));
        Assert.Equal(3, github.Escritas.Count());
    }

    [Theory]
    [InlineData("id")]
    [InlineData("fechada")]
    [InlineData("head")]
    [InlineData("outra_via")]
    [InlineData("pronta")]
    public async Task EncaminhamentoSemAPrOuOStatusDoPedidoNaoEscreve(string mudanca)
    {
        var status = mudanca switch { "outra_via" => "status:review", "pronta" => "status:ready", _ => "status:in-progress" };
        var issue = Issue(7, status);
        github.Prs.Add(new GitHubSimulado.PrSimulado(500, mudanca == "id" ? 999 : 5000, "dante/codex/e1",
            mudanca == "head" ? "4444444444444444444444444444444444444444" : Head, "main", mudanca == "fechada" ? "closed" : "open"));
        var recusa = Recusa(await Adapter().ExecutarAsync(Encaminhamento()));
        Assert.Contains(mudanca switch
        {
            "id" => "ID", "fechada" => "não está aberta", "head" => "head da PR mudou", "outra_via" => "em revisão por outra via",
            _ => "mudaram"
        }, recusa);
        Assert.Empty(github.Escritas);
        Assert.Equal(["esteira:autorizada", status], issue.Labels.Order());
    }

    // ---- rotas e contratos fechados ----

    [Fact]
    public void EscritaSoPorRotasEComandosFechados()
    {
        Assert.Empty(typeof(RotaDeEscrita).GetConstructors());
        Assert.All(typeof(IMutacoesDeCodigo).GetMethods(), m =>
            Assert.Equal([typeof(ComandoDeMutacaoDeCodigo), typeof(CancellationToken)], m.GetParameters().Select(p => p.ParameterType)));
        // Comando abstrato com construtor fechado: só os sete tipos do conjunto (o encaminhamento para revisão, #352; o disparo do CI, #417;
        // o avanço da branch da PR, #416).
        Assert.All(typeof(ComandoDeMutacaoDeCodigo).GetConstructors(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance),
            _ => Assert.Fail("Construtor público no comando base."));
        Assert.Equal(7, typeof(ComandoDeMutacaoDeCodigo).Assembly.GetTypes().Count(t => t.BaseType == typeof(ComandoDeMutacaoDeCodigo)));
        Assert.Throws<ArgumentException>(() => new ReivindicacaoDeIssue(Repo, autorizacao, 7, 7007, "status:in-progress",
            "status:done", "x", "main", GitHubSimulado.Base, 1, Politica));
        // Cada transição só pela própria ação: o claim não encaminha para revisão, e o encaminhamento não reivindica.
        Assert.Throws<ArgumentException>(() => new ReivindicacaoDeIssue(Repo, autorizacao, 7, 7007, "status:in-progress",
            "status:review", "x", "main", GitHubSimulado.Base, 1, Politica));
        Assert.Throws<ArgumentException>(() => new EncaminhamentoParaRevisao(Repo, autorizacao, 7, 7007, 500, 5000, Head,
            "status:ready", "status:in-progress", "x"));
        // A retomada da PR devolvida pela revisão humana (#240, AD-165) é do claim (review → in-progress), nunca do encaminhamento, e o claim
        // não leva a Issue de volta a ready nem de review a outro status.
        Assert.Equal("status:review", new ReivindicacaoDeIssue(Repo, autorizacao, 7, 7007, "status:review", "status:in-progress", "x", "main",
            GitHubSimulado.Base, 1, Politica).Remover);
        Assert.Throws<ArgumentException>(() => new EncaminhamentoParaRevisao(Repo, autorizacao, 7, 7007, 500, 5000, Head,
            "status:review", "status:in-progress", "x"));
        Assert.Throws<ArgumentException>(() => new ReivindicacaoDeIssue(Repo, autorizacao, 7, 7007, "status:review",
            "status:ready", "x", "main", GitHubSimulado.Base, 1, Politica));
        Assert.Throws<ArgumentException>(() => new EncaminhamentoParaRevisao(Repo, autorizacao, 7, 7007, 500, 5000, Head,
            "status:in-progress", "status:done", "x"));
        Assert.Throws<ArgumentException>(() => new PublicacaoDeBranch(Repo, autorizacao, 7, "main", Head, GitHubSimulado.Base,
            "main", 1, 1));
        Assert.Throws<ArgumentException>(() => new PublicacaoDeBranch(Repo, autorizacao, 7, "feat/x", Head, GitHubSimulado.Base,
            "main", 1, 1));
    }

    [Fact]
    public async Task AgenteNaoChamaMutacaoComoFerramentaDeSessao()
    {
        var gateway = new GatewayDeFerramentas();
        var vazio = JsonSerializer.SerializeToElement(new { });
        foreach (var (servidor, ferramenta) in new[]
                 {
                     ("github", "publicar_branch"), ("github", "reivindicar_issue"), ("github", "encaminhar_para_revisao"),
                     (ServidorMcpDeCoordenacao.Nome, "github.abrir_pull_request")
                 })
            await Assert.ThrowsAsync<ChamadaRecusadaException>(() => gateway.ChamarAsync(
                new ChamadaDeFerramentaDto(new SessaoDaFerramentaDto("S1", servidor, [ferramenta]), ferramenta, vazio, _ => { }),
                _ => Task.FromException<string>(new InvalidOperationException("Não deveria executar."))));
    }

    // ---- publicação (Git real, remoto local) ----

    [Fact]
    public async Task PublicacaoCriaABranchRemotaNoCommitAprovadoSemForce()
    {
        var git = new RepositoriosGit(diretorio);
        var commit = git.Commitar("dante/codex/e1", ("src/a.txt", "a"));
        github.RemotoGit = git.Remoto;
        github.Refs["main"] = git.Base;

        var desfecho = await Adapter(git: git).ExecutarAsync(Push(git, commit));
        Assert.IsType<DesfechoDaMutacaoDeCodigo.Aplicada>(desfecho);
        Assert.Equal(commit, git.ShaRemoto("dante/codex/e1"));
        Assert.Equal("""{"contents":"write","metadata":"read"}""", Assert.Single(github.Emissoes)["permissions"]!.ToJsonString());
        Assert.Single(github.Revogados);
        // O checkout de trabalho não mudou de branch nem ganhou ref remota.
        Assert.Equal("main", git.Rodar(git.Checkout, "symbolic-ref", "--short", "HEAD"));
        Assert.Equal("", git.Rodar(git.Checkout, "for-each-ref", "refs/remotes"));

        Assert.IsType<DesfechoDaMutacaoDeCodigo.JaAplicada>(await Adapter(git: git).ExecutarAsync(Push(git, commit)));
    }

    [Fact]
    public async Task BranchRemotaEmOutroCommitOuBranchLocalQueAndouNaoSaoEnviadas()
    {
        var git = new RepositoriosGit(diretorio);
        var commit = git.Commitar("dante/codex/e1", ("src/a.txt", "a"));
        github.RemotoGit = git.Remoto;
        git.Rodar(git.Remoto, "update-ref", "refs/heads/dante/codex/e1", git.Base);
        Assert.Contains("já existe no GitHub", Recusa(await Adapter(git: git).ExecutarAsync(Push(git, commit))));
        Assert.Equal(git.Base, git.ShaRemoto("dante/codex/e1"));

        var antigo = git.Commitar("dante/codex/e2", ("src/b.txt", "b"));
        git.Commitar("dante/codex/e2", ("src/b.txt", "b2"));
        Assert.Contains("mudou depois da aprovação", Recusa(await Adapter(git: git).ExecutarAsync(Push(git, antigo, "dante/codex/e2"))));
        Assert.Null(git.ShaRemoto("dante/codex/e2"));
    }

    [Theory]
    [InlineData("workflow")]
    [InlineData("action")]
    [InlineData("link")]
    [InlineData("submodulo")]
    [InlineData("gitmodules")]
    [InlineData("revertido")]
    [InlineData("merge")]
    public async Task ContencaoRecusaAntesDeQualquerPush(string caso)
    {
        var git = new RepositoriosGit(diretorio);
        string commit;
        switch (caso)
        {
            case "workflow": commit = git.Commitar("dante/codex/e1", (".github/workflows/ci.yml", "on: push")); break;
            case "action": commit = git.Commitar("dante/codex/e1", (".GitHub/Actions/x/action.yml", "runs: {}")); break;
            case "gitmodules": commit = git.Commitar("dante/codex/e1", (".gitmodules", "[submodule]")); break;
            case "revertido":
                git.Commitar("dante/codex/e1", (".github/workflows/ci.yml", "on: push"));
                git.Rodar(git.Checkout, "checkout", "-q", "dante/codex/e1");
                git.Rodar(git.Checkout, "rm", "-q", ".github/workflows/ci.yml");
                git.Rodar(git.Checkout, "commit", "-q", "-m", "reverte");
                commit = git.Rodar(git.Checkout, "rev-parse", "HEAD");
                git.Rodar(git.Checkout, "checkout", "-q", "main");
                break;
            case "link":
                git.Rodar(git.Checkout, "checkout", "-q", "-b", "dante/codex/e1");
                File.CreateSymbolicLink(Path.Combine(git.Checkout, "fora"), "/etc/passwd");
                git.Rodar(git.Checkout, "add", "fora");
                git.Rodar(git.Checkout, "commit", "-q", "-m", "link");
                commit = git.Rodar(git.Checkout, "rev-parse", "HEAD");
                git.Rodar(git.Checkout, "checkout", "-q", "main");
                break;
            case "submodulo":
                git.Rodar(git.Checkout, "checkout", "-q", "-b", "dante/codex/e1");
                git.Rodar(git.Checkout, "update-index", "--add", "--cacheinfo", $"160000,{git.Base},sub");
                git.Rodar(git.Checkout, "commit", "-q", "-m", "sub");
                commit = git.Rodar(git.Checkout, "rev-parse", "HEAD");
                git.Rodar(git.Checkout, "checkout", "-q", "-f", "main");
                break;
            default:
                git.Commitar("dante/codex/e1", ("src/a.txt", "a"));
                git.Rodar(git.Checkout, "checkout", "-q", "-b", "lado", "main");
                File.WriteAllText(Path.Combine(git.Checkout, "lado.txt"), "l");
                git.Rodar(git.Checkout, "add", "lado.txt");
                git.Rodar(git.Checkout, "commit", "-q", "-m", "lado");
                git.Rodar(git.Checkout, "checkout", "-q", "dante/codex/e1");
                git.Rodar(git.Checkout, "merge", "-q", "--no-edit", "lado");
                commit = git.Rodar(git.Checkout, "rev-parse", "HEAD");
                git.Rodar(git.Checkout, "checkout", "-q", "main");
                break;
        }
        github.RemotoGit = git.Remoto;
        var inspecao = await Publicacao(git).InspecionarAsync(Repo, "dante/codex/e1", git.Base);
        Assert.NotNull(inspecao.Violacao);
        Assert.Contains("Publicação recusada", Recusa(await Adapter(git: git).ExecutarAsync(Push(git, commit, commits: 1, arquivos: 1))));
        Assert.Null(git.ShaRemoto("dante/codex/e1"));
    }

    [Fact]
    public async Task BaseQueNaoEAncestralOuAusenteNaoPublica()
    {
        var git = new RepositoriosGit(diretorio);
        git.Commitar("dante/codex/e1", ("src/a.txt", "a"));
        var outra = git.Commitar("dante/codex/outro", ("src/b.txt", "b"));
        Assert.Equal("a base não é ancestral do commit",
            (await Publicacao(git).InspecionarAsync(Repo, "dante/codex/e1", outra)).Violacao);
        Assert.StartsWith("a base não existe no repositório local",
            (await Publicacao(git).InspecionarAsync(Repo, "dante/codex/e1", new string('9', 40))).Violacao);
        await Assert.ThrowsAsync<InvalidOperationException>(() => Publicacao(git).InspecionarAsync(Repo, "dante/inexistente", git.Base));
    }

    // O caso da E12 do piloto: push aceito e branch "ausente" na leitura seguinte (#454, AD-144).
    [Fact]
    public async Task BranchQueDemoraAAparecerEhRelidaSemOutroPush()
    {
        var git = new RepositoriosGit(diretorio);
        github.RemotoGit = git.Remoto;
        var commit = git.Commitar("dante/codex/e1", ("a.txt", "x\n"));
        var rota = $"{GitHubSimulado.Repo}/git/ref/heads/dante/codex/e1";
        github.Falhar("GET", rota, HttpStatusCode.NotFound, vezes: 2, pular: 1);
        Assert.False(await Adapter(git: git).EfeitoConfirmadoAsync(Push(git, commit)));
        github.Falhar("GET", rota, HttpStatusCode.NotFound, vezes: 1);
        Assert.IsType<DesfechoDaMutacaoDeCodigo.Aplicada>(await Adapter(git: git).ExecutarAsync(Push(git, commit)));
        Assert.Equal(MutacoesDeCodigoGitHub.EsperasDaReleitura[..2], esperas);
        // A conferência usa o token de leitura: só o push teve um de escrita.
        Assert.True(await Adapter(git: git).EfeitoConfirmadoAsync(Push(git, commit)));
        Assert.Single(github.Emissoes, e => e["permissions"]!["contents"]!.GetValue<string>() == "write");
        // Outro commit, o que não se confirma por leitura e a leitura que falha nunca contam como efeito.
        Assert.False(await Adapter(git: git).EfeitoConfirmadoAsync(Push(git, git.Base)));
        Issue(7, "status:in-progress");
        Assert.False(await Adapter(git: git).EfeitoConfirmadoAsync(Claim()));
        github.Falhar("GET", rota, HttpStatusCode.Forbidden);
        Assert.Null(await Adapter(git: git).EfeitoConfirmadoAsync(Push(git, commit)));
    }

    [Fact]
    public async Task ConfiguracaoEHooksDoRepositorioDeTrabalhoNaoAlcancamOPush()
    {
        var git = new RepositoriosGit(diretorio);
        var commit = git.Commitar("dante/codex/e1", ("src/a.txt", "a"));
        github.RemotoGit = git.Remoto;
        // Um agente com escrita no .git do checkout tentaria redirecionar o push e rodar um hook.
        var desvio = Path.Combine(diretorio, "desvio.git");
        git.Rodar(diretorio, "init", "-q", "--bare", desvio);
        var sentinela = Path.Combine(diretorio, "hook-rodou");
        var hooks = Path.Combine(diretorio, "hooks");
        Directory.CreateDirectory(hooks);
        ScriptExecutavelDeTeste.Criar(Path.Combine(hooks, "pre-push"), $"#!/bin/sh\ntouch '{sentinela}'\n");
        git.Rodar(git.Checkout, "config", $"url.file://{desvio}.insteadOf", $"file://{git.Remoto}");
        git.Rodar(git.Checkout, "config", "core.hooksPath", hooks);

        Assert.IsType<DesfechoDaMutacaoDeCodigo.Aplicada>(await Adapter(git: git).ExecutarAsync(Push(git, commit)));
        Assert.Equal(commit, git.ShaRemoto("dante/codex/e1"));
        Assert.Equal("", git.Rodar(desvio, "for-each-ref"));
        Assert.False(File.Exists(sentinela));
    }

    [Fact]
    public async Task DoisPushesConcorrentesDaMesmaBranchSoUmVenceSemForce()
    {
        var git = new RepositoriosGit(diretorio);
        var a = git.Commitar("dante/codex/a", ("src/a.txt", "a"));
        var b = git.Commitar("dante/codex/b", ("src/b.txt", "b"));
        github.RemotoGit = git.Remoto;
        // Duas publicações da mesma branch remota com commits diferentes, depois das conferências: a corrida é no push.
        var publicacao = Publicacao(git);
        var resultados = await Task.WhenAll(
            Task.Run(() => publicacao.EmpurrarAsync(Repo, "dante/codex/e1", a, "ghs_tokenQualquer0001", default)),
            Task.Run(() => publicacao.EmpurrarAsync(Repo, "dante/codex/e1", b, "ghs_tokenQualquer0001", default)));
        Assert.Equal(1, resultados.Count(r => r.Situacao == SituacaoDoPush.Enviado));
        Assert.Equal(1, resultados.Count(r => r.Situacao == SituacaoDoPush.Rejeitado));
        var vencedor = git.ShaRemoto("dante/codex/e1");
        var perdedor = vencedor == a ? b : a;
        Assert.Contains(vencedor, new[] { a, b });
        // O adapter de quem perdeu vê a branch em outro commit e não envia nada.
        git.Rodar(git.Checkout, "branch", "-f", "dante/codex/e1", perdedor);
        Assert.Contains("já existe no GitHub", Recusa(await Adapter(git: git).ExecutarAsync(Push(git, perdedor))));
        Assert.Equal(vencedor, git.ShaRemoto("dante/codex/e1"));
    }

    [Fact]
    public void PushSemTokenNoArgvESemAmbienteHerdado()
    {
        var git = new RepositoriosGit(diretorio);
        var token = "ghs_tokenSecretoDeEscrita0123456789";
        var inicio = Publicacao(git).PreparoDoPush("/tmp/area/repo.git", Repo, "dante/codex/e1", git.Base, token);
        Assert.DoesNotContain(inicio.ArgumentList, a => a.Contains(token, StringComparison.Ordinal) || a.Contains("x-access-token"));
        Assert.DoesNotContain("--force", inicio.ArgumentList);
        Assert.Contains($"{git.Base}:refs/heads/dante/codex/e1", inicio.ArgumentList);
        Assert.Equal(["GIT_CONFIG_COUNT", "GIT_CONFIG_GLOBAL", "GIT_CONFIG_KEY_0", "GIT_CONFIG_NOSYSTEM", "GIT_CONFIG_VALUE_0",
            "GIT_DIR", "GIT_NO_LAZY_FETCH", "GIT_TERMINAL_PROMPT", "HOME", "LC_ALL", "PATH"],
            inicio.Environment.Keys.Where(k => k is not ("SSL_CERT_FILE" or "SSL_CERT_DIR")).Order(StringComparer.Ordinal));
        Assert.Equal("http.https://github.com/.extraheader", inicio.Environment["GIT_CONFIG_KEY_0"]);
        Assert.Equal("AUTHORIZATION: basic " + Convert.ToBase64String(Encoding.ASCII.GetBytes("x-access-token:" + token)),
            inicio.Environment["GIT_CONFIG_VALUE_0"]);
        Assert.Equal(1, inicio.Environment.Values.Count(v => v?.Contains(Convert.ToBase64String(Encoding.ASCII.GetBytes("x-access-token:" + token))) == true));
    }

    [Theory]
    [InlineData("push", "--porcelain", "--no-verify", "url", "+1111111111111111111111111111111111111111:refs/heads/dante/x")]
    [InlineData("push", "--porcelain", "--no-verify", "--force", "url", "1111111111111111111111111111111111111111:refs/heads/dante/x")]
    [InlineData("push", "--porcelain", "--no-verify", "url", "1111111111111111111111111111111111111111:refs/heads/main")]
    [InlineData("push", "--porcelain", "--no-verify", "url", ":refs/heads/dante/x")]
    [InlineData("push", "--mirror", "url")]
    [InlineData("-c", "core.sshCommand=ssh", "push", "--porcelain", "--no-verify", "url", "1111111111111111111111111111111111111111:refs/heads/dante/x")]
    [InlineData("-c", "protocol.ssh.allow=always", "cat-file", "-t", "1111111111111111111111111111111111111111")]
    [InlineData("fetch", "url")]
    [InlineData("config", "user.name", "x")]
    public void ConjuntoFechadoRecusaForcaDelecaoOutraBranchEOutroComando(params string[] argumentos) =>
        Assert.False(PublicacaoDeBranchesGit.Permitido(argumentos));

    [Theory]
    [InlineData("a/.git/config", "100644", "caminho fora da contenção a/.git/config")]
    [InlineData(".GIT/x", "100644", "caminho fora da contenção .GIT/x")]
    [InlineData("src/x", "160000", "submódulo em src/x")]
    [InlineData("src/x", "120000", "link simbólico em src/x")]
    [InlineData(".github/workflows/a.yml", "100644", "workflow do GitHub Actions em .github/workflows/a.yml")]
    [InlineData("src/ok.cs", "100644", null)]
    [InlineData(".github/CODEOWNERS", "100644", null)]
    public void ContencaoDeCaminhos(string caminho, string modo, string? esperado) =>
        Assert.Equal(esperado, PublicacaoDeBranchesGit.Contencao(new PublicacaoDeBranchesGit.EntradaDoDiff("000000", modo, caminho)));

    // ---- apoio ----

    private static string Recusa(DesfechoDaMutacaoDeCodigo desfecho) =>
        Assert.IsType<DesfechoDaMutacaoDeCodigo.Recusada>(desfecho).Mensagem;

    private GitHubSimulado.IssueSimulada Issue(int numero, params string[] status)
    {
        var issue = new GitHubSimulado.IssueSimulada(numero);
        if (status.Length > 0)
        {
            issue.Labels.Remove("status:ready");
            issue.Labels.AddRange(status);
        }
        github.Issues[numero] = issue;
        return issue;
    }

    private ReivindicacaoDeIssue Claim(RepositorioDeCodigo? repositorio = null, int numero = 7) =>
        new(repositorio ?? Repo, autorizacao, numero, numero * 1001L, "status:ready", "status:in-progress",
            "Issue reivindicada pelo D.A.N.T.E. para a execução E1.", "main", GitHubSimulado.Base, 1, Politica);

    private AberturaDePullRequest Pr(string branch = "dante/codex/e1") =>
        new(Repo, autorizacao, 7, 7007, branch, Head, "main", "Tarefa 7", "Closes #7\n\nPR do D.A.N.T.E.");

    private EncaminhamentoParaRevisao Encaminhamento() => new(Repo, autorizacao, 7, 7007, 500, 5000, Head,
        "status:in-progress", "status:review", "Issue encaminhada para revisão.");

    private ComentarioDeRevisao Revisao(int numero = 12, long id = 120) =>
        new(Repo, autorizacao, numero, id, Head, "Revisão: aprovado com ressalvas.");

    private PublicacaoDeBranch Push(RepositoriosGit git, string commit, string branch = "dante/codex/e1", int commits = 1,
        int arquivos = 1) => new(Repo, autorizacao, 7, branch, commit, git.Base, "main", commits, arquivos);

    private ConexoesDeCodigoAutorizadas Conexoes(IReadOnlySet<OperacaoDeEscritaDeCodigo>? escrita = null) =>
        new([new ConexaoDeAppDoGitHub(Conexao, GitHubSimulado.AppId, 22, new HashSet<string> { "@app" },
                escrita ?? Enum.GetValues<OperacaoDeEscritaDeCodigo>().ToHashSet())],
            nome => nome == "DANTE_GITHUB_APP_DANTE" ? Pem : null);

    private RepositoryRegistry Cadastro(string? checkout = null)
    {
        var catalogo = Path.Combine(diretorio, $"repositories-{Guid.NewGuid():N}.json");
        File.WriteAllText(catalogo, JsonSerializer.Serialize(new object[]
        {
            new { Alias = "@app", Path = checkout ?? Path.Combine(diretorio, "repos", "app"), GitHub = "dono/app" },
            new { Alias = "@outro", Path = Path.Combine(diretorio, "repos", "outro"), GitHub = "dono/outro" }
        }));
        return new RepositoryRegistry(catalogo);
    }

    private PublicacaoDeBranchesGit Publicacao(RepositoriosGit git) =>
        new(Cadastro(git.Checkout), new TransporteDaPublicacao("file", _ => "file://" + git.Remoto));

    private ClienteDaApiDoGitHub Api() => new(new HttpClient(github), PoliticaDeConsultaDeCi.Padrao, TimeProvider.System,
        (_, _) => Task.CompletedTask, () => 0.5);

    private ProvedorDeCodigoGitHub Provedor() => new(Conexoes(), Cadastro(), Api(),
        tokensCompartilhados ??= new TokensDeInstalacaoDoGitHubApp(new HttpClient(github), TimeProvider.System),
        PoliticaDeLeituraDeCodigo.Padrao, TimeProvider.System);

    private TokensDeInstalacaoDoGitHubApp? tokensCompartilhados;

    private MutacoesDeCodigoGitHub Adapter(IConferenciaDeMutacaoAutorizada? conferencia = null, bool semConferencia = false,
        IReadOnlySet<OperacaoDeEscritaDeCodigo>? escrita = null, RepositoriosGit? git = null) =>
        new(Conexoes(escrita), Cadastro(git?.Checkout), Api(), new HttpClient(github),
            tokensCompartilhados ??= new TokensDeInstalacaoDoGitHubApp(new HttpClient(github), TimeProvider.System),
            git is null ? new PublicacaoDeBranchesGit(Cadastro()) : Publicacao(git),
            semConferencia ? null : conferencia ?? new ConferenciaFalsa(null), esperar: (espera, _) =>
            {
                esperas.Add(espera);
                return Task.CompletedTask;
            }, disparos: disparosDoHost);

    private MutacoesDeCodigoGitHub Adapter(IConferenciaDeMutacaoAutorizada? conferencia) =>
        conferencia is null ? Adapter(semConferencia: true) : Adapter(conferencia, false);

    internal sealed class ConferenciaFalsa(string? motivo) : IConferenciaDeMutacaoAutorizada
    {
        public List<ComandoDeMutacaoDeCodigo> Conferidos { get; } = [];

        public Task<string?> ConferirAsync(ComandoDeMutacaoDeCodigo comando, CancellationToken cancellationToken = default)
        {
            lock (Conferidos) Conferidos.Add(comando);
            return Task.FromResult(motivo);
        }
    }
}

// Checkout de trabalho com um commit base na main e um remoto bare local com a main publicada (o "GitHub" do push).
internal sealed class RepositoriosGit
{
    public RepositoriosGit(string diretorio)
    {
        Checkout = Path.Combine(diretorio, "repos", "app");
        Remoto = Path.Combine(diretorio, "remoto.git");
        Directory.CreateDirectory(Checkout);
        Rodar(Checkout, "init", "-q", "-b", "main");
        File.WriteAllText(Path.Combine(Checkout, "README.md"), "base\n");
        Rodar(Checkout, "add", "README.md");
        Rodar(Checkout, "commit", "-q", "-m", "base");
        Base = Rodar(Checkout, "rev-parse", "HEAD");
        Rodar(diretorio, "init", "-q", "--bare", Remoto);
        Rodar(Checkout, "push", "-q", Remoto, "main:refs/heads/main");
    }

    public string Checkout { get; }
    public string Remoto { get; }
    public string Base { get; }

    // Um commit novo na branch (criada a partir da main se não existir), sem mudar o checkout de trabalho de branch.
    public string Commitar(string branch, params (string Caminho, string Conteudo)[] arquivos)
    {
        var existe = Rodar(Checkout, "branch", "--list", branch) != "";
        Rodar(Checkout, "checkout", "-q", existe ? branch : "-b", existe ? "--" : branch);
        foreach (var (caminho, conteudo) in arquivos)
        {
            var completo = Path.Combine(Checkout, caminho);
            Directory.CreateDirectory(Path.GetDirectoryName(completo)!);
            File.WriteAllText(completo, conteudo);
            Rodar(Checkout, "add", "--", caminho);
        }
        Rodar(Checkout, "commit", "-q", "-m", $"commit em {branch}");
        var sha = Rodar(Checkout, "rev-parse", "HEAD");
        Rodar(Checkout, "checkout", "-q", "main");
        return sha;
    }

    public string? ShaRemoto(string branch)
    {
        var inicio = Inicio(Remoto, "rev-parse", "--verify", "--quiet", $"refs/heads/{branch}");
        using var processo = Process.Start(inicio)!;
        var saida = processo.StandardOutput.ReadToEnd().Trim();
        processo.WaitForExit();
        return processo.ExitCode == 0 ? saida : null;
    }

    public string Rodar(string cwd, params string[] argumentos)
    {
        using var processo = Process.Start(Inicio(cwd, argumentos))!;
        var saida = processo.StandardOutput.ReadToEnd();
        var erro = processo.StandardError.ReadToEnd();
        processo.WaitForExit();
        Assert.True(processo.ExitCode == 0, $"git {string.Join(' ', argumentos)}: {erro}");
        return saida.Trim();
    }

    private static ProcessStartInfo Inicio(string cwd, params string[] argumentos)
    {
        var inicio = new ProcessStartInfo("git") { WorkingDirectory = cwd, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var argumento in argumentos) inicio.ArgumentList.Add(argumento);
        foreach (var chave in inicio.Environment.Keys.Where(k => k.StartsWith("GIT_", StringComparison.Ordinal)).ToArray())
            inicio.Environment.Remove(chave);
        inicio.Environment["GIT_AUTHOR_NAME"] = inicio.Environment["GIT_COMMITTER_NAME"] = "Teste";
        inicio.Environment["GIT_AUTHOR_EMAIL"] = inicio.Environment["GIT_COMMITTER_EMAIL"] = "teste@example.com";
        inicio.Environment["GIT_CONFIG_GLOBAL"] = "/dev/null";
        inicio.Environment["GIT_CONFIG_NOSYSTEM"] = "1";
        return inicio;
    }
}
