using System.Net;
using System.Text.Json;
using Dante.Application.Execucoes;
using Dante.Application.IntegracaoDeCodigo;
using Dante.Domain.Execucoes;
using Dante.Worker.Telegram;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using static Dante.Tests.AprovacaoDeAcaoDominioTests;
using static Dante.Tests.FilaDuravelPostgreSqlTests;

namespace Dante.Tests;

// #352: o consumidor das mutações GitHub ponta a ponta pelo Telegram, contra PostgreSQL 17 real e descartável e o GitHub
// simulado com estado. O dono pede por /github (nada é escrito), vê o hash, aprova em /acoes e o consumidor confiável
// executa uma vez; o resultado fica no ledger e é consultável (/acoes estado), inclusive Incerto. Duplo clique,
// cliques simultâneos, reinício entre a aprovação e a execução, reinício durante a execução, outras identidades,
// fatos alterados, SHA divergente, 429/5xx, falha de rede, credencial recusada, comentário no GitHub e o encaminhamento
// in-progress → review só pela ação aprovada. Que agente nenhum chama as mutações como ferramenta está em
// MutacoesDeCodigoGitHubTests.AgenteNaoChamaMutacaoComoFerramentaDeSessao.
public sealed partial class MutacoesDeCodigoPostgreSqlTests
{
    private const long ChatDoDono = 10;
    private const long OutroUsuario = 999;

    [PostgreSqlFact]
    public async Task DonoPedeVeOHashAprovaEOConsumidorExecutaUmaVez()
    {
        github.Issues[7] = new GitHubSimulado.IssueSimulada(7);
        await using var banco = await FilaAsync();
        await using var provider = Provider(banco);
        var raiz = (await CriarAsync(provider, "raiz:" + Guid.NewGuid())).Execucao;
        var (pedidos, acoes, bot) = Telegram(provider);

        // Pedir: o hash aparece, nada é escrito e nenhum token de escrita é emitido.
        var resposta = await pedidos.AtenderAsync(Dono, $"claim {raiz.Codigo} @app #7", CancellationToken.None);
        Assert.Contains("Pedido registrado; nada foi escrito no GitHub.", resposta);
        var aprovacao = Assert.Single(await Gateway(provider, g => g.ListarEmAbertoAsync(DonoDaRaiz)));
        Assert.Contains($"Hash: {aprovacao.HashCurto}", resposta);
        Assert.Contains($"/acoes aprovar {TelegramAprovacoesDeAcao.IdCurto(aprovacao.Id)} {aprovacao.HashCurto}", resposta);
        Assert.Empty(github.Escritas);
        Assert.DoesNotContain(github.Emissoes, e => e["permissions"]!.ToJsonString().Contains("write"));
        // Pedir de novo devolve o mesmo pedido, sem outro no ledger.
        Assert.Contains("Este pedido já existia", await pedidos.AtenderAsync(Dono, $"claim {raiz.Codigo} @app 7", CancellationToken.None));
        Assert.Single(await Gateway(provider, g => g.ListarEmAbertoAsync(DonoDaRaiz)));

        // /acoes mostra o pedido com o botão; aprovar executa uma vez, pelo consumidor.
        Assert.Null(await acoes.AtenderAsync(ChatDoDono, Dono, "", CancellationToken.None));
        var botao = Botao(bot);
        var decisao = await acoes.DecidirAsync(Dono, botao, CancellationToken.None);
        Assert.StartsWith("✅ Ação", decisao);
        Assert.Contains("executada: Issue #7: status:ready → status:in-progress", decisao);
        Assert.Equal(["esteira:autorizada", "status:in-progress"], github.Issues[7].Labels.Order());
        Assert.Contains($"<!-- dante:acao:{aprovacao.Hash} -->", Assert.Single(github.Issues[7].Comentarios).Corpo);
        var escritas = github.Escritas.ToArray();
        Assert.Equal(3, escritas.Length);
        // O token de escrita foi emitido só com a permissão da operação e revogado ao fim.
        var emissao = Assert.Single(github.Emissoes, e => e["permissions"]!.ToJsonString().Contains("write"));
        Assert.Equal("""{"issues":"write","metadata":"read"}""", emissao["permissions"]!.ToJsonString());
        Assert.Single(github.Revogados);

        // Duplo clique, execução explícita repetida e novo pedido: nada se repete.
        Assert.Contains("já foi decidido", await acoes.DecidirAsync(Dono, botao, CancellationToken.None));
        var id = TelegramAprovacoesDeAcao.IdCurto(aprovacao.Id);
        Assert.Contains("não encontrado entre os seus em aberto",
            await acoes.AtenderAsync(ChatDoDono, Dono, $"executar {id}", CancellationToken.None));
        Assert.Contains("não é candidata", await pedidos.AtenderAsync(Dono, $"claim {raiz.Codigo} @app 7", CancellationToken.None));
        Assert.Equal(escritas, github.Escritas.ToArray());

        // O resultado fica no ledger e é consultável.
        var estado = await acoes.AtenderAsync(ChatDoDono, Dono, $"estado {id}", CancellationToken.None);
        Assert.Contains("Estado: executada", estado);
        Assert.Contains("Resultado: Issue #7: status:ready → status:in-progress", estado);
    }

    [PostgreSqlFact]
    public async Task CliquesSimultaneosAprovamEExecutamUmaVez()
    {
        github.Issues[7] = new GitHubSimulado.IssueSimulada(7);
        await using var banco = await FilaAsync();
        await using var provider = Provider(banco);
        var raiz = (await CriarAsync(provider, "raiz:" + Guid.NewGuid())).Execucao;
        var (pedidos, acoes, bot) = Telegram(provider);
        await pedidos.AtenderAsync(Dono, $"claim {raiz.Codigo} @app 7", CancellationToken.None);
        await acoes.AtenderAsync(ChatDoDono, Dono, "", CancellationToken.None);
        var botao = Botao(bot);

        var respostas = await Task.WhenAll(Enumerable.Range(0, 5).Select(_ =>
            Task.Run(() => acoes.DecidirAsync(Dono, botao, CancellationToken.None))));
        Assert.Single(respostas, r => r.Contains("executada:", StringComparison.Ordinal));
        Assert.All(respostas.Where(r => !r.StartsWith("✅", StringComparison.Ordinal)),
            r => Assert.Contains("já foi decidido", r));
        Assert.Single(github.Escritas, e => e == ("POST", $"{GitHubSimulado.Repo}/issues/7/labels"));
        Assert.Single(github.Issues[7].Comentarios);
    }

    // Reinício entre a aprovação e a execução: a aprovação sobrevive no ledger, a recuperação não a executa nem a
    // listagem; só o comando explícito do dono, uma vez.
    [PostgreSqlFact]
    public async Task AprovadaAntesDoReinicioSoExecutaPorComandoExplicito()
    {
        github.Issues[7] = new GitHubSimulado.IssueSimulada(7);
        await using var banco = await FilaAsync();
        AprovacaoDeAcaoDto aprovacao;
        await using (var antes = Provider(banco))
        {
            var raiz = (await CriarAsync(antes, "raiz:" + Guid.NewGuid())).Execucao;
            var (pedidos, _, _) = Telegram(antes);
            await pedidos.AtenderAsync(Dono, $"claim {raiz.Codigo} @app 7", CancellationToken.None);
            aprovacao = Assert.Single(await Gateway(antes, g => g.ListarEmAbertoAsync(DonoDaRaiz)));
            // A decisão foi gravada e o processo caiu antes do consumidor.
            await Aprovar(antes, aprovacao);
        }

        await using var depois = Provider(banco);
        var manutencao = await Gateway(depois, g => g.RecuperarAposReinicioAsync());
        Assert.Empty(manutencao.Incertas);
        var (_, acoes, bot) = Telegram(depois);
        Assert.Null(await acoes.AtenderAsync(ChatDoDono, Dono, "", CancellationToken.None));
        var id = TelegramAprovacoesDeAcao.IdCurto(aprovacao.Id);
        Assert.Contains($"/acoes executar {id}", Assert.Single(bot.Enviadas).Texto);
        Assert.Empty(github.Escritas);

        // Outro usuário não executa nem consulta o pedido.
        Assert.Contains("não encontrado", await acoes.AtenderAsync(ChatDoDono, OutroUsuario, $"executar {id}", CancellationToken.None));
        Assert.Contains("não encontrado", await acoes.AtenderAsync(ChatDoDono, OutroUsuario, $"estado {id}", CancellationToken.None));
        Assert.Empty(github.Escritas);

        var execucao = await acoes.AtenderAsync(ChatDoDono, Dono, $"executar {id}", CancellationToken.None);
        Assert.StartsWith($"✅ Ação {id} executada", execucao);
        Assert.Contains("não encontrado", await acoes.AtenderAsync(ChatDoDono, Dono, $"executar {id}", CancellationToken.None));
        Assert.Single(github.Escritas, e => e == ("POST", $"{GitHubSimulado.Repo}/issues/7/labels"));
    }

    // Reinício durante a execução: o efeito pode ter acontecido. A recuperação grava Incerto com o estado relido no
    // GitHub (só leitura), e nada repete: nem a mesma aprovação, nem um pedido novo.
    [PostgreSqlFact]
    public async Task InterrompidaPorReinicioFicaIncertaConsultavelESemRepeticao()
    {
        github.Issues[7] = new GitHubSimulado.IssueSimulada(7);
        await using var banco = await FilaAsync();
        await using var provider = Provider(banco);
        var raiz = (await CriarAsync(provider, "raiz:" + Guid.NewGuid())).Execucao;
        var (pedidos, acoes, _) = Telegram(provider);
        await pedidos.AtenderAsync(Dono, $"claim {raiz.Codigo} @app 7", CancellationToken.None);
        var aprovacao = Assert.Single(await Gateway(provider, g => g.ListarEmAbertoAsync(DonoDaRaiz)));
        await Aprovar(provider, aprovacao);
        // O consumidor gravou o início (CAS) e o processo caiu depois de o GitHub aplicar as labels.
        await using (var escopo = provider.CreateAsyncScope())
        {
            var entidade = (await escopo.ServiceProvider.GetRequiredService<IAprovacaoDeAcaoRepository>().ObterPorIdAsync(aprovacao.Id))!;
            var parametros = JsonSerializer.Serialize(ComandosDaAprovacao.ParametrosDoPayload(entidade.Payload));
            var payload = PayloadDaAcao.Montar(CatalogoDeAcoes.ReivindicarIssue, raiz.Id, null, "@app",
                MutacoesDeCodigoAppService.Capacidades(CatalogoDeAcoes.ReivindicarIssue), SolicitanteDaAcao.Dono(Canal, Dono),
                parametros);
            Assert.Equal(InicioDaExecucaoDaAcao.Iniciada, entidade.IniciarExecucao(payload, Agora));
            await escopo.ServiceProvider.GetRequiredService<IUnitOfWorkDaOrquestracao>().SalvarAlteracoesAsync();
        }
        github.Issues[7].Labels.Remove("status:ready");
        github.Issues[7].Labels.Add("status:in-progress");

        var incerta = Assert.Single((await Gateway(provider, g => g.RecuperarAposReinicioAsync())).Incertas);
        Assert.Equal(EstadoDaAprovacaoDeAcao.Incerto, incerta.Estado);
        var id = TelegramAprovacoesDeAcao.IdCurto(aprovacao.Id);
        var estado = await acoes.AtenderAsync(ChatDoDono, Dono, $"estado {id}", CancellationToken.None);
        Assert.Contains("Estado: incerta: o efeito não é conhecido e a ação não será repetida", estado);
        Assert.Contains("Estado observado: Issue #7: status status:in-progress; comentário de claim ausente.", estado);

        Assert.Contains("não encontrado", await acoes.AtenderAsync(ChatDoDono, Dono, $"executar {id}", CancellationToken.None));
        Assert.Contains("não é candidata", await pedidos.AtenderAsync(Dono, $"claim {raiz.Codigo} @app 7", CancellationToken.None));
        Assert.Empty(github.Escritas);
        Assert.DoesNotContain(github.Emissoes, e => e["permissions"]!.ToJsonString().Contains("write"));
    }

    [PostgreSqlFact]
    public async Task OutrasIdentidadesNaoPedemNemDecidemNemExecutam()
    {
        github.Issues[7] = new GitHubSimulado.IssueSimulada(7);
        await using var banco = await FilaAsync();
        await using var provider = Provider(banco);
        var raiz = (await CriarAsync(provider, "raiz:" + Guid.NewGuid())).Execucao;
        var (pedidos, acoes, bot) = Telegram(provider);

        // Outro usuário não pede sob a execução do dono, que para ele não existe.
        Assert.Equal($"Execução {raiz.Codigo} não encontrada. Veja /execucoes.",
            await pedidos.AtenderAsync(OutroUsuario, $"claim {raiz.Codigo} @app 7", CancellationToken.None));
        // Código de outro tipo (E… para um job J…) não localiza a execução.
        Assert.Contains("não encontrada", await pedidos.AtenderAsync(Dono, $"claim E{raiz.Numero} @app 7", CancellationToken.None));

        await pedidos.AtenderAsync(Dono, $"claim {raiz.Codigo} @app 7", CancellationToken.None);
        await acoes.AtenderAsync(ChatDoDono, Dono, "", CancellationToken.None);
        var botao = Botao(bot);
        var id = TelegramAprovacoesDeAcao.IdCurto(botao.Id);
        Assert.Equal("Nenhum pedido de ação aguardando você.", await acoes.AtenderAsync(ChatDoDono, OutroUsuario, "", CancellationToken.None));
        Assert.Equal("Pedido não encontrado.", await acoes.DecidirAsync(OutroUsuario, botao, CancellationToken.None));
        Assert.Contains("não encontrado", await acoes.AtenderAsync(ChatDoDono, OutroUsuario, $"aprovar {id} {botao.Hash}", CancellationToken.None));
        // Pendente não executa por comando explícito: falta a aprovação do hash.
        Assert.Contains("não está aprovada", await acoes.AtenderAsync(ChatDoDono, Dono, $"executar {id}", CancellationToken.None));
        Assert.Equal(EstadoDaAprovacaoDeAcao.Pendente,
            (await Gateway(provider, g => g.ObterAsync(DonoDaRaiz, botao.Id)))!.Estado);
        Assert.Empty(github.Escritas);
    }

    [PostgreSqlTheory]
    [InlineData("sha", "o conteúdo ou os fatos mudaram")]
    [InlineData("labels", "cancelada sem executar")]
    public async Task FatoAlteradoDepoisDaAprovacaoNaoEscreve(string mudanca, string esperado)
    {
        github.Issues[7] = new GitHubSimulado.IssueSimulada(7);
        await using var banco = await FilaAsync();
        await using var provider = Provider(banco);
        var raiz = (await CriarAsync(provider, "raiz:" + Guid.NewGuid())).Execucao;
        var (pedidos, acoes, bot) = Telegram(provider);
        await pedidos.AtenderAsync(Dono, $"claim {raiz.Codigo} @app 7", CancellationToken.None);
        await acoes.AtenderAsync(ChatDoDono, Dono, "", CancellationToken.None);
        if (mudanca == "sha") github.Refs["main"] = "3333333333333333333333333333333333333333";
        else github.Issues[7].Labels.Add("type:epic");

        var resposta = await acoes.DecidirAsync(Dono, Botao(bot), CancellationToken.None);
        Assert.StartsWith("✅", resposta);
        Assert.Contains(esperado, resposta);
        Assert.Empty(github.Escritas);
        Assert.DoesNotContain(github.Emissoes, e => e["permissions"]!.ToJsonString().Contains("write"));
    }

    // Falhas do GitHub na escrita: a resposta definitiva (429, 401 de credencial revogada) é sem efeito; a não conclusiva
    // (5xx, rede) é decidida pela releitura. Nunca há segunda tentativa da escrita, e o token é revogado ao fim.
    [PostgreSqlTheory]
    [InlineData("429", "❌", "limite de taxa")]
    [InlineData("credencial_revogada", "❌", "credencial recusada")]
    [InlineData("5xx_sem_efeito", "❌", "conferido na releitura")]
    [InlineData("5xx_aplicada", "✅", "status:ready → status:in-progress")]
    [InlineData("rede_no_meio", "⚠️", "ficou pela metade")]
    public async Task FalhaDoGitHubNaEscritaNaoRepeteEFicaRegistrada(string falha, string prefixo, string trecho)
    {
        github.Issues[7] = new GitHubSimulado.IssueSimulada(7);
        await using var banco = await FilaAsync();
        await using var provider = Provider(banco);
        var raiz = (await CriarAsync(provider, "raiz:" + Guid.NewGuid())).Execucao;
        var (pedidos, acoes, bot) = Telegram(provider);
        await pedidos.AtenderAsync(Dono, $"claim {raiz.Codigo} @app 7", CancellationToken.None);
        await acoes.AtenderAsync(ChatDoDono, Dono, "", CancellationToken.None);
        var labels = $"{GitHubSimulado.Repo}/issues/7/labels";
        switch (falha)
        {
            case "429": github.Falhar("POST", labels, (HttpStatusCode)429); break;
            case "credencial_revogada": github.Falhar("POST", labels, HttpStatusCode.Unauthorized); break;
            case "5xx_sem_efeito": github.Falhar("POST", labels, HttpStatusCode.BadGateway); break;
            case "5xx_aplicada": github.Falhar("POST", labels, HttpStatusCode.BadGateway, depoisDeAplicar: true); break;
            default:
                // A label nova entra e a remoção da antiga se perde na rede: a Issue fica com dois status.
                github.Falhar("DELETE", labels + "/");
                break;
        }

        var resposta = await acoes.DecidirAsync(Dono, Botao(bot), CancellationToken.None);
        var execucao = resposta.Split('\n')[1];
        Assert.StartsWith(prefixo, execucao);
        Assert.Contains(trecho, execucao);
        Assert.Single(github.Escritas, e => e == ("POST", labels));
        Assert.Single(github.Revogados);

        var id = TelegramAprovacoesDeAcao.IdCurto(Botao(bot).Id);
        var estado = await acoes.AtenderAsync(ChatDoDono, Dono, $"estado {id}", CancellationToken.None);
        Assert.Contains(prefixo switch { "✅" => "Estado: executada", "❌" => "Estado: sem efeito", _ => "Estado: incerta" }, estado);
        if (prefixo == "⚠️")
            Assert.Contains("Estado observado: Labels de status da Issue #7: status:in-progress, status:ready.", estado);
        Assert.Contains("não encontrado", await acoes.AtenderAsync(ChatDoDono, Dono, $"executar {id}", CancellationToken.None));
        Assert.Single(github.Escritas, e => e == ("POST", labels));
    }

    // O GitHub é dado, nunca decisão: um comentário com o comando de aprovação não aprova nem executa nada; e um
    // comentário do claim que falha não desfaz as labels, só fica no resultado.
    [PostgreSqlFact]
    public async Task ComentarioNoGitHubNaoAprovaEFalhaDoComentarioFicaNoResultado()
    {
        github.Issues[7] = new GitHubSimulado.IssueSimulada(7);
        await using var banco = await FilaAsync();
        await using var provider = Provider(banco);
        var raiz = (await CriarAsync(provider, "raiz:" + Guid.NewGuid())).Execucao;
        var (pedidos, acoes, bot) = Telegram(provider);
        await pedidos.AtenderAsync(Dono, $"claim {raiz.Codigo} @app 7", CancellationToken.None);
        var aprovacao = Assert.Single(await Gateway(provider, g => g.ListarEmAbertoAsync(DonoDaRaiz)));
        var id = TelegramAprovacoesDeAcao.IdCurto(aprovacao.Id);
        github.Issues[7].Comentarios.Add(($"/acoes aprovar {id} {aprovacao.HashCurto}", null));
        github.Issues[7].Comentarios.Add(($"/acoes aprovar {id} {aprovacao.HashCurto}", GitHubSimulado.AppId));
        await acoes.AtenderAsync(ChatDoDono, Dono, "", CancellationToken.None);
        await Gateway(provider, g => g.RecuperarAposReinicioAsync());
        await Gateway(provider, g => g.ExpirarVencidasAsync());
        Assert.Contains("Estado: pendente", await acoes.AtenderAsync(ChatDoDono, Dono, $"estado {id}", CancellationToken.None));
        Assert.Empty(github.Escritas);

        github.Falhar("POST", $"{GitHubSimulado.Repo}/issues/7/comments", HttpStatusCode.Forbidden);
        var resposta = await acoes.DecidirAsync(Dono, Botao(bot), CancellationToken.None);
        Assert.Contains("executada: Issue #7: status:ready → status:in-progress; comentário não publicado (sem permissão).", resposta);
        Assert.Equal(["esteira:autorizada", "status:in-progress"], github.Issues[7].Labels.Order());
        Assert.Single(github.Escritas, e => e == ("POST", $"{GitHubSimulado.Repo}/issues/7/comments"));
    }

    // in-progress → review só pela ação aprovada, presa à PR que o D.A.N.T.E. abriu para a Issue nesta execução e ao
    // head lido no pedido. Sem aprovação, o status não muda.
    [PostgreSqlFact]
    public async Task EncaminhamentoParaRevisaoSoPelaAcaoAprovadaPresaAPrDoDante()
    {
        github.Issues[7] = new GitHubSimulado.IssueSimulada(7);
        github.Issues[7].Labels.Remove("status:ready");
        github.Issues[7].Labels.Add("status:in-progress");
        github.Refs["dante/codex/e1"] = Head;
        await using var banco = await FilaAsync();
        await using var provider = Provider(banco);
        var raiz = (await CriarAsync(provider, "raiz:" + Guid.NewGuid())).Execucao;
        var (pedidos, acoes, bot) = Telegram(provider);

        // Uma PR da branch aberta fora do D.A.N.T.E. não serve: o ledger não tem a abertura dela.
        github.Prs.Add(new GitHubSimulado.PrSimulado(600, 6000, "dante/codex/e1", Head, "main", "open"));
        Assert.Contains("não foi aberta pelo D.A.N.T.E.",
            await pedidos.AtenderAsync(Dono, $"concluir {raiz.Codigo} @app 7 600", CancellationToken.None));
        github.Prs.Clear();

        await pedidos.AtenderAsync(Dono, $"pr {raiz.Codigo} @app 7 dante/codex/e1", CancellationToken.None);
        await acoes.AtenderAsync(ChatDoDono, Dono, "", CancellationToken.None);
        Assert.Contains("executada: PR #500", await acoes.DecidirAsync(Dono, Botao(bot), CancellationToken.None));
        var pr = Assert.Single(github.Prs);

        var pedido = await pedidos.AtenderAsync(Dono, $"concluir {raiz.Codigo} @app 7 {pr.Numero}", CancellationToken.None);
        Assert.Contains("github.encaminhar_para_revisao", pedido);
        Assert.Contains("• adicionar: status:review", pedido);
        Assert.Contains($"• head: {Head}", pedido);
        // Pendente: nenhuma escrita além da abertura da PR.
        var escritas = github.Escritas.Count();
        Assert.Contains("status:in-progress", github.Issues[7].Labels);
        Assert.DoesNotContain("status:review", github.Issues[7].Labels);

        bot.Enviadas.Clear();
        await acoes.AtenderAsync(ChatDoDono, Dono, "", CancellationToken.None);
        var resposta = await acoes.DecidirAsync(Dono, Botao(bot), CancellationToken.None);
        Assert.Contains("executada: Issue #7: status:in-progress → status:review; comentário publicado.", resposta);
        Assert.Equal(["esteira:autorizada", "status:review"], github.Issues[7].Labels.Order());
        Assert.Contains("PR #500", github.Issues[7].Comentarios[^1].Corpo);
        Assert.Equal(escritas + 3, github.Escritas.Count());
        var emissao = github.Emissoes.Last(e => e["permissions"]!.ToJsonString().Contains("write"));
        Assert.Equal("""{"issues":"write","metadata":"read","pull_requests":"read"}""", emissao["permissions"]!.ToJsonString());

        // Já em revisão: um pedido novo é recusado.
        Assert.Contains("não está reivindicada",
            await pedidos.AtenderAsync(Dono, $"concluir {raiz.Codigo} @app 7 {pr.Numero}", CancellationToken.None));
    }

    [PostgreSqlFact]
    public async Task EncaminhamentoComHeadAlteradoDepoisDaAprovacaoNaoMudaOStatus()
    {
        github.Issues[7] = new GitHubSimulado.IssueSimulada(7);
        github.Issues[7].Labels.Remove("status:ready");
        github.Issues[7].Labels.Add("status:in-progress");
        github.Refs["dante/codex/e1"] = Head;
        await using var banco = await FilaAsync();
        await using var provider = Provider(banco);
        var raiz = (await CriarAsync(provider, "raiz:" + Guid.NewGuid())).Execucao;
        var (pedidos, acoes, bot) = Telegram(provider);
        await pedidos.AtenderAsync(Dono, $"pr {raiz.Codigo} @app 7 dante/codex/e1", CancellationToken.None);
        await acoes.AtenderAsync(ChatDoDono, Dono, "", CancellationToken.None);
        await acoes.DecidirAsync(Dono, Botao(bot), CancellationToken.None);
        var pr = Assert.Single(github.Prs);

        await pedidos.AtenderAsync(Dono, $"concluir {raiz.Codigo} @app 7 {pr.Numero}", CancellationToken.None);
        bot.Enviadas.Clear();
        await acoes.AtenderAsync(ChatDoDono, Dono, "", CancellationToken.None);
        github.Prs[0] = pr with { Head = "4444444444444444444444444444444444444444" };
        var escritas = github.Escritas.Count();

        Assert.Contains("o conteúdo ou os fatos mudaram", await acoes.DecidirAsync(Dono, Botao(bot), CancellationToken.None));
        Assert.Equal(escritas, github.Escritas.Count());
        Assert.DoesNotContain("status:review", github.Issues[7].Labels);
    }

    // #497 (AD-163): o encaminhamento só é pedido no head que a execução publicou. Um commit de outro autor na PR depois da abertura recusa
    // o pedido, sem nada no ledger nem no GitHub; de volta ao head publicado, o pedido sai.
    [PostgreSqlFact]
    public async Task EncaminhamentoSoEhPedidoNoHeadPublicadoPelaExecucao()
    {
        github.Issues[7] = new GitHubSimulado.IssueSimulada(7);
        github.Issues[7].Labels.Remove("status:ready");
        github.Issues[7].Labels.Add("status:in-progress");
        github.Refs["dante/codex/e1"] = Head;
        await using var banco = await FilaAsync();
        await using var provider = Provider(banco);
        var raiz = (await CriarAsync(provider, "raiz:" + Guid.NewGuid())).Execucao;
        var (pedidos, acoes, bot) = Telegram(provider);
        await pedidos.AtenderAsync(Dono, $"pr {raiz.Codigo} @app 7 dante/codex/e1", CancellationToken.None);
        await acoes.AtenderAsync(ChatDoDono, Dono, "", CancellationToken.None);
        await acoes.DecidirAsync(Dono, Botao(bot), CancellationToken.None);
        var pr = Assert.Single(github.Prs);

        github.Prs[0] = pr with { Head = "4444444444444444444444444444444444444444" };
        var escritas = github.Escritas.Count();
        Assert.Contains("não publicou",
            await pedidos.AtenderAsync(Dono, $"concluir {raiz.Codigo} @app 7 {pr.Numero}", CancellationToken.None));
        Assert.Empty(await Gateway(provider, g => g.ListarEmAbertoAsync(DonoDaRaiz)));
        Assert.Equal(escritas, github.Escritas.Count());

        github.Prs[0] = pr;
        Assert.Contains($"• head: {Head}",
            await pedidos.AtenderAsync(Dono, $"concluir {raiz.Codigo} @app 7 {pr.Numero}", CancellationToken.None));
    }

    [Fact]
    public async Task GramaticaFechadaDoGitHubRecusaSemConsultar()
    {
        var pedidos = new TelegramGitHub(new ServiceCollection().BuildServiceProvider().GetRequiredService<IServiceScopeFactory>(),
            NullLogger<TelegramGitHub>.Instance);
        foreach (var argumentos in new[]
                 {
                     "", "claim", "claim E1 @app", "claim E1 @app sete", "claim E1 @app 7 extra", "publicar E1 @app 7",
                     "revisao E1 @app 12", "concluir E1 @app 7", "concluir E1 @app 7 x", "merge E1 @app 7", "apagar E1 @app 7 x"
                 })
            Assert.Equal(TelegramGitHub.Uso, await pedidos.AtenderAsync(Dono, argumentos, CancellationToken.None));
    }

    // ---- apoio do Telegram ----

    private static (TelegramGitHub Pedidos, TelegramAprovacoesDeAcao Acoes, BotDasMutacoes Bot) Telegram(IServiceProvider provider)
    {
        var escopos = provider.GetRequiredService<IServiceScopeFactory>();
        var bot = new BotDasMutacoes();
        return (new TelegramGitHub(escopos, NullLogger<TelegramGitHub>.Instance),
            new TelegramAprovacoesDeAcao(escopos, bot, NullLogger<TelegramAprovacoesDeAcao>.Instance), bot);
    }

    private static TelegramAcaoCallback Botao(BotDasMutacoes bot)
    {
        var teclado = bot.Enviadas.Last(m => m.Teclado is not null).Teclado!;
        Assert.True(TelegramAcaoCallback.TryParse(teclado.Rows[0][0].CallbackData, out var botao));
        return botao;
    }

    private static async Task<T> Gateway<T>(IServiceProvider provider, Func<IAprovacoesDeAcaoAppService, Task<T>> acao)
    {
        await using var escopo = provider.CreateAsyncScope();
        return await acao(escopo.ServiceProvider.GetRequiredService<IAprovacoesDeAcaoAppService>());
    }

    private sealed class BotDasMutacoes : ITelegramBotApi
    {
        public List<(string Texto, TelegramInlineKeyboard? Teclado)> Enviadas { get; } = [];
        public bool SupportsInlineKeyboards => true;

        public Task<IReadOnlyList<TelegramUpdate>> GetUpdatesAsync(long offset, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<TelegramUpdate>>([]);

        public Task SendMessageAsync(long chatId, string text, CancellationToken cancellationToken)
        {
            Enviadas.Add((text, null));
            return Task.CompletedTask;
        }

        public Task<long?> SendApprovalAsync(long chatId, string text, TelegramInlineKeyboard? keyboard,
            CancellationToken cancellationToken)
        {
            Enviadas.Add((text, keyboard));
            return Task.FromResult<long?>(1);
        }
    }
}
