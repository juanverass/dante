using System.Globalization;
using System.Text.Json;
using Dante.Application.Execucoes;
using Dante.Application.IntegracaoDeCi;
using Dante.Application.SegurancaDoBrain;
using Dante.Domain.Execucoes;

namespace Dante.Application.IntegracaoDeCodigo;

// Mutações no provedor de código pelo gateway da AD-72 (#350). Aqui: os fatos de cada pedido (lidos no provedor e no Git
// local, nunca informados pelo chamador além do alvo), o payload canônico e a remontagem com os fatos de agora. Quem
// autoriza é o gateway (dono, hash, prazo, execução única por CAS); quem escreve é a porta IMutacoesDeCodigo, que confere
// de novo a autorização no ledger e o estado no provedor imediatamente antes de escrever.
public sealed class MutacoesDeCodigoAppService(
    IExecucaoRepository execucoes,
    IAprovacaoDeAcaoRepository aprovacoes,
    IAprovacoesDeAcaoAppService gateway,
    ISelecaoDeCandidatasAppService selecao,
    IRepositoriosDeCodigo repositorios,
    IProvedorDeCodigo provedor,
    IInspecaoDePublicacao inspecao,
    IMutacoesDeCodigo mutacoes,
    IDisparosDeCi? disparos = null) : IMutacoesDeCodigoAppService
{
    // O que cada ação faz no provedor, fixo no payload: mudar o alcance de uma ação é mudar o hash.
    public static IReadOnlyList<string> Capacidades(DefinicaoDeAcao acao) => acao.Nome switch
    {
        "github.reivindicar_issue" => ["github.issues.comentar", "github.issues.labels"],
        "github.publicar_branch" => ["git.push"],
        "github.abrir_pull_request" => ["github.pulls.criar"],
        "github.comentar_revisao" => ["github.pulls.comentar"],
        "github.encaminhar_para_revisao" => ["github.issues.comentar", "github.issues.labels"],
        "github.disparar_ci" => ["github.actions.disparar"],
        _ => throw new ArgumentOutOfRangeException(nameof(acao), "Ação fora das mutações de código.")
    };

    public async Task<PedidoDeAcaoDto> SolicitarReivindicacaoAsync(ProprietarioDaExecucao dono, Guid idExecucao, string alias,
        int issue, CancellationToken cancellationToken = default)
    {
        var execucao = await ExecucaoDoDonoAsync(dono, idExecucao, cancellationToken);
        var (repositorio, parametros) = await FatosDoClaimAsync(alias, issue, execucao.Codigo, cancellationToken);
        return await PedirAsync(dono, execucao, CatalogoDeAcoes.ReivindicarIssue, repositorio, parametros, cancellationToken);
    }

    public async Task<PedidoDeAcaoDto> SolicitarPublicacaoAsync(ProprietarioDaExecucao dono, Guid idExecucao, string alias,
        int issue, string branch, CancellationToken cancellationToken = default)
    {
        var execucao = await ExecucaoDoDonoAsync(dono, idExecucao, cancellationToken);
        var nome = CodigoValidator.ExigirBranchDoDante(branch);
        var (repositorio, baseLida) = await RepositorioAsync(alias, cancellationToken);
        // A base é a que o claim desta execução congelou (#369, AD-97): era a ponta da branch padrão, lida no provedor. Outra PR
        // mesclada depois não impede a publicação; atualizar a branch, se preciso, é da PR. Sem claim, a ponta de agora.
        var claim = (await aprovacoes.ListarDaExecucaoAsync(execucao.Id, cancellationToken)).SingleOrDefault(a =>
            a.Acao == CatalogoDeAcoes.ReivindicarIssue.Nome && a.Estado == EstadoDaAprovacaoDeAcao.Executada &&
            a.Alvo == repositorio.Alias && PayloadDaAcao.Parametro(a.Payload, "issue") == Numero(issue) &&
            PayloadDaAcao.Parametro(a.Payload, "repositorio_id") == Numero(repositorio.IdNoProvedor!.Value));
        var (parametros, _) = await FatosDaPublicacaoAsync(repositorio, baseLida.BranchPadrao,
            claim is null ? baseLida.ShaDaBranchPadrao : PayloadDaAcao.Parametro(claim.Payload, "base_sha") ?? baseLida.ShaDaBranchPadrao,
            issue, nome, cancellationToken);
        return await PedirAsync(dono, execucao, CatalogoDeAcoes.PublicarBranch, repositorio, parametros, cancellationToken);
    }

    public async Task<PedidoDeAcaoDto> SolicitarPullRequestAsync(ProprietarioDaExecucao dono, Guid idExecucao, string alias,
        int issue, string branch, string? titulo, CancellationToken cancellationToken = default)
    {
        var execucao = await ExecucaoDoDonoAsync(dono, idExecucao, cancellationToken);
        var nome = CodigoValidator.ExigirBranchDoDante(branch);
        if (titulo is not null && ProtecaoDeSegredos.ContemSegredo(titulo))
            throw new ArgumentException("O título parece conter uma credencial; reescreva sem ela.");
        var (repositorio, parametros) = await FatosDoPullRequestAsync(alias, issue, nome, titulo?.Trim(), execucao.Codigo,
            cancellationToken);
        return await PedirAsync(dono, execucao, CatalogoDeAcoes.AbrirPullRequest, repositorio, parametros, cancellationToken);
    }

    public async Task<PedidoDeAcaoDto> SolicitarComentarioDeRevisaoAsync(ProprietarioDaExecucao dono, Guid idExecucao,
        string alias, int pullRequest, string corpo, CancellationToken cancellationToken = default)
    {
        var execucao = await ExecucaoDoDonoAsync(dono, idExecucao, cancellationToken);
        var texto = CodigoValidator.ExigirTextoLongo(Normalizar(corpo), 8000, nameof(corpo));
        // O texto vai ao GitHub, ao ledger e ao Telegram: nunca com credencial.
        if (ProtecaoDeSegredos.ContemSegredo(texto))
            throw new ArgumentException("A revisão parece conter uma credencial; reescreva sem ela.");
        var (repositorio, parametros) = await FatosDoComentarioAsync(alias, pullRequest, texto, cancellationToken);
        return await PedirAsync(dono, execucao, CatalogoDeAcoes.ComentarRevisao, repositorio, parametros, cancellationToken);
    }

    public async Task<PedidoDeAcaoDto> SolicitarEncaminhamentoParaRevisaoAsync(ProprietarioDaExecucao dono, Guid idExecucao,
        string alias, int issue, int pullRequest, CancellationToken cancellationToken = default)
    {
        var execucao = await ExecucaoDoDonoAsync(dono, idExecucao, cancellationToken);
        var (repositorio, parametros) = await FatosDoEncaminhamentoAsync(alias, issue, pullRequest, execucao,
            cancellationToken);
        return await PedirAsync(dono, execucao, CatalogoDeAcoes.EncaminharParaRevisao, repositorio, parametros,
            cancellationToken);
    }

    public async Task<PedidoDeAcaoDto> SolicitarDisparoDeCiAsync(ProprietarioDaExecucao dono, Guid idExecucao, string alias,
        int pullRequest, CancellationToken cancellationToken = default)
    {
        var execucao = await ExecucaoDoDonoAsync(dono, idExecucao, cancellationToken);
        var (repositorio, parametros) = await FatosDoDisparoAsync(alias, pullRequest, execucao, null, cancellationToken);
        return await PedirAsync(dono, execucao, CatalogoDeAcoes.DispararCi, repositorio, parametros, cancellationToken);
    }

    public async Task<Guid?> LocalizarExecucaoAsync(ProprietarioDaExecucao dono, string codigo,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(dono);
        if (!Execucao.TentarInterpretarCodigo(codigo, out var numero, out var avulsa)) return null;
        var execucao = await execucoes.ConsultarPorNumeroAsync(numero, cancellationToken);
        // O prefixo precisa ser o do tipo (J… é o job avulso, E… uma execução nova), como o código exibido.
        return execucao is not null && (execucao.Tipo == TipoDeExecucao.Avulsa) == avulsa &&
               dono.EDono(execucao.Canal, execucao.IdDoUsuarioNoCanal)
            ? execucao.Id
            : null;
    }

    public async Task<ExecucaoDeAcaoDto?> ExecutarAprovadaAsync(ProprietarioDaExecucao dono, Guid idAprovacao,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(dono);
        var aprovacao = await aprovacoes.ObterPorIdAsync(idAprovacao, cancellationToken);
        if (aprovacao is null || !dono.EDono(aprovacao.CanalDoDono, aprovacao.IdDoDono) ||
            CatalogoDeAcoes.Obter(aprovacao.Acao) is not { } acao || !CatalogoDeAcoes.DoProvedorDeCodigo.Contains(acao))
            return null;

        // O repositório confirmado na remontagem é o do comando: as duas leituras são sobre o mesmo objeto.
        RepositorioDeCodigo? confirmado = null;
        var execucao = new ExecucaoDaAcaoProtegida(acao,
            async (gravada, token) =>
            {
                var (payload, repositorio) = await RemontarAsync(gravada, acao, token);
                confirmado = repositorio;
                return payload;
            },
            async (gravada, token) => Desfecho(await mutacoes.ExecutarAsync(
                ComandosDaAprovacao.Montar(gravada, confirmado!), token)));
        return await gateway.ExecutarAsync(aprovacao.Id, execucao, cancellationToken);
    }

    public async Task<bool?> EfeitoConfirmadoAsync(AprovacaoDeAcao aprovacao, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(aprovacao);
        if (aprovacao.Alvo is not { } alias || CatalogoDeAcoes.Obter(aprovacao.Acao) is not { } acao ||
            !CatalogoDeAcoes.DoProvedorDeCodigo.Contains(acao) ||
            !long.TryParse(PayloadDaAcao.Parametro(aprovacao.Payload, "repositorio_id"), NumberStyles.None,
                CultureInfo.InvariantCulture, out var idDoRepositorio)) return false;
        RepositorioDeCodigo repositorio;
        try
        {
            repositorio = repositorios.Resolver(alias).Confirmado(idDoRepositorio);
        }
        catch (FalhaNoProvedorDeCodigoException)
        {
            // Cadastro ou conexão que saiu do host: também não há como ler.
            return null;
        }
        return await mutacoes.EfeitoConfirmadoAsync(ComandosDaAprovacao.Montar(aprovacao, repositorio), cancellationToken);
    }

    public async Task<IssueReivindicadaDto> ConferirIssueReivindicadaAsync(string alias, int issue,
        CancellationToken cancellationToken = default)
    {
        var (repositorio, _) = await RepositorioAsync(alias, cancellationToken);
        try
        {
            return new(null, (await IssueReivindicadaAsync(repositorio, issue, cancellationToken)).Labels);
        }
        catch (InvalidOperationException recusa)
        {
            return new(recusa.Message, []);
        }
        catch (FalhaNoProvedorDeCodigoException falha) when (falha.Motivo == MotivoDaFalhaDeCodigo.NaoEncontrado)
        {
            // O repositório já foi confirmado acima: a ausência é da Issue (apagada ou transferida), fato sobre ela só. Recusa de
            // acesso, limite ou repositório continua escapando e interrompe a volta.
            return new($"A Issue #{issue} não existe mais neste repositório (apagada ou transferida).", [], NaoEncontrada: true);
        }
    }

    // ---- fatos de cada ação ----

    // A Issue tem de ser agora a candidata da esteira (todos os gates da AD-80, relidos), e o payload leva a identidade
    // da reavaliação: IDs, base lida no provedor e a política. Qualquer mudança até a execução muda o hash.
    private async Task<(RepositorioDeCodigo, string)> FatosDoClaimAsync(string alias, int issue, string codigo,
        CancellationToken cancellationToken)
    {
        var resultado = await selecao.ReavaliarAsync(alias, issue, cancellationToken);
        if (resultado.Situacao != SituacaoDaSelecao.Concluida || resultado.Candidatas.SingleOrDefault() is not { } candidata)
            throw new InvalidOperationException(resultado.Situacao == SituacaoDaSelecao.Falhou
                ? $"A Issue #{issue} não pôde ser conferida ({resultado.Mensagem}); nada foi pedido."
                : $"A Issue #{issue} não é candidata da esteira agora " +
                  $"({resultado.Excluidas.FirstOrDefault()?.Motivo.ToString() ?? resultado.Mensagem}); nada foi pedido.");
        var identidade = candidata.Identidade;
        var comentario = $"Issue reivindicada pelo D.A.N.T.E. para a execução {codigo}.\n\n" +
                         $"Base: `{identidade.BranchDaBase}` em `{identidade.ShaDaBase[..12]}`; política da esteira " +
                         $"v{identidade.VersaoDaPolitica} (`{identidade.HashDaPolitica[..12]}`).";
        return (identidade.Repositorio, Json(new Dictionary<string, string>
        {
            ["adicionar"] = TransicoesDeStatus.EmAndamento,
            ["base_branch"] = identidade.BranchDaBase,
            ["base_sha"] = identidade.ShaDaBase,
            ["comentario"] = comentario,
            ["issue"] = Numero(identidade.Numero),
            ["issue_id"] = Numero(identidade.IdDaIssue),
            ["politica_hash"] = identidade.HashDaPolitica,
            ["politica_versao"] = Numero(identidade.VersaoDaPolitica),
            ["remover"] = PoliticaDaEsteira.LabelPronta,
            ["repositorio_id"] = Numero(identidade.Repositorio.IdNoProvedor!.Value)
        }));
    }

    // O commit local da branch, inspecionado sobre a base (a branch padrão lida no provedor no pedido): ancestral,
    // histórico linear e contenção de caminhos. A Issue precisa estar aberta e reivindicada.
    private async Task<(string Parametros, InspecaoDePublicacaoDto Inspecao)> FatosDaPublicacaoAsync(
        RepositorioDeCodigo repositorio, string branchDaBase, string baseDoCommit, int issue, string branch,
        CancellationToken cancellationToken)
    {
        await IssueReivindicadaAsync(repositorio, issue, cancellationToken);
        var inspecionada = await inspecao.InspecionarAsync(repositorio, branch, baseDoCommit, cancellationToken);
        if (inspecionada.Violacao is { } violacao)
            throw new InvalidOperationException($"A branch {branch} não pode ser publicada: {violacao}. Nada foi pedido.");
        if (inspecionada.Base != baseDoCommit)
            throw new InvalidOperationException("A inspeção conferiu outra base; nada foi pedido.");
        return (Json(new Dictionary<string, string>
        {
            ["arquivos"] = Numero(inspecionada.Arquivos),
            ["base"] = baseDoCommit,
            ["base_branch"] = branchDaBase,
            ["branch"] = branch,
            ["commit"] = inspecionada.Commit,
            ["commits"] = Numero(inspecionada.Commits),
            ["issue"] = Numero(issue),
            ["repositorio_id"] = Numero(repositorio.IdNoProvedor!.Value)
        }), inspecionada);
    }

    // A branch publicada no provedor (o head esperado é o SHA dela agora) e a Issue aberta e reivindicada.
    private async Task<(RepositorioDeCodigo, string)> FatosDoPullRequestAsync(string alias, int issue, string branch,
        string? titulo, string codigo, CancellationToken cancellationToken)
    {
        var (repositorio, baseLida) = await RepositorioAsync(alias, cancellationToken);
        var lida = await IssueReivindicadaAsync(repositorio, issue, cancellationToken);
        var head = await provedor.ObterShaDaBranchAsync(repositorio, branch, cancellationToken) ??
            throw new InvalidOperationException($"A branch {branch} não existe no provedor; publique-a antes. Nada foi pedido.");
        var corpo = $"Closes #{issue}\n\nPR aberta pelo D.A.N.T.E. a partir da execução {codigo}: branch `{branch}` em " +
                    $"`{head[..12]}`. Revisão e merge são humanos.";
        return (repositorio, Json(new Dictionary<string, string>
        {
            ["base_branch"] = baseLida.BranchPadrao,
            ["branch"] = branch,
            ["commit"] = head,
            ["corpo"] = corpo,
            ["issue"] = Numero(issue),
            ["issue_id"] = Numero(lida.IdNoProvedor),
            ["repositorio_id"] = Numero(repositorio.IdNoProvedor!.Value),
            ["titulo"] = CodigoValidator.ExigirTitulo(string.IsNullOrEmpty(titulo) ? lida.Titulo : titulo,
                IssueDeCodigoDto.TamanhoMaximoDoTitulo)
        }));
    }

    // A PR aberta, do próprio repositório (nunca de fork) e o head lido agora: o comentário fica preso a ele.
    private async Task<(RepositorioDeCodigo, string)> FatosDoComentarioAsync(string alias, int pullRequest, string corpo,
        CancellationToken cancellationToken)
    {
        var (repositorio, _) = await RepositorioAsync(alias, cancellationToken);
        var pr = await provedor.ObterPullRequestAsync(repositorio, CodigoValidator.ExigirNumero(pullRequest, nameof(pullRequest)),
            cancellationToken);
        if (!repositorio.Corresponde(pr.Repositorio) || pr.Repositorio.IdNoProvedor != repositorio.IdNoProvedor)
            throw new InvalidOperationException("O provedor devolveu uma PR de outro repositório; nada foi pedido.");
        if (pr.Estado != EstadoDoPullRequestDeCodigo.Aberto || pr.DeFork)
            throw new InvalidOperationException($"A PR #{pullRequest} não está aberta neste repositório; nada foi pedido.");
        return (repositorio, Json(new Dictionary<string, string>
        {
            ["corpo"] = corpo,
            ["head"] = pr.ShaDoHead,
            ["pull_request"] = Numero(pr.Numero),
            ["pull_request_id"] = Numero(pr.IdNoProvedor),
            ["repositorio_id"] = Numero(repositorio.IdNoProvedor!.Value)
        }));
    }

    // A Issue aberta e em andamento, e a PR que o D.A.N.T.E. abriu para ela nesta execução (#352): uma abertura de PR
    // executada no ledger, do mesmo repositório e da mesma Issue, cuja branch de origem é a da PR lida agora. O texto da
    // PR no GitHub não é prova (qualquer pessoa escreve "Closes #n"); o ledger é. O head lido agora prende o pedido.
    private async Task<(RepositorioDeCodigo, string)> FatosDoEncaminhamentoAsync(string alias, int issue, int pullRequest,
        Execucao execucao, CancellationToken cancellationToken)
    {
        var (repositorio, _) = await RepositorioAsync(alias, cancellationToken);
        var lida = await IssueReivindicadaAsync(repositorio, issue, cancellationToken);
        var pr = await provedor.ObterPullRequestAsync(repositorio, CodigoValidator.ExigirNumero(pullRequest, nameof(pullRequest)),
            cancellationToken);
        if (!repositorio.Corresponde(pr.Repositorio) || pr.Repositorio.IdNoProvedor != repositorio.IdNoProvedor ||
            pr.Numero != pullRequest)
            throw new InvalidOperationException("O provedor devolveu uma PR de outro repositório; nada foi pedido.");
        if (pr.Estado != EstadoDoPullRequestDeCodigo.Aberto || pr.DeFork)
            throw new InvalidOperationException($"A PR #{pullRequest} não está aberta neste repositório; nada foi pedido.");
        var idDoRepositorio = Numero(repositorio.IdNoProvedor!.Value);
        var abertura = (await aprovacoes.ListarDaExecucaoAsync(execucao.Id, cancellationToken)).Any(a =>
            a.Acao == CatalogoDeAcoes.AbrirPullRequest.Nome && a.Estado == EstadoDaAprovacaoDeAcao.Executada &&
            a.Alvo == repositorio.Alias && PayloadDaAcao.Parametro(a.Payload, "repositorio_id") == idDoRepositorio &&
            PayloadDaAcao.Parametro(a.Payload, "issue") == Numero(issue) &&
            PayloadDaAcao.Parametro(a.Payload, "branch") == pr.BranchDoHead);
        if (!abertura)
            throw new InvalidOperationException($"A PR #{pullRequest} não foi aberta pelo D.A.N.T.E. para a Issue #{issue} " +
                $"na execução {execucao.Codigo}; nada foi pedido.");
        var comentario = $"Issue encaminhada para revisão pelo D.A.N.T.E. a partir da execução {execucao.Codigo}: " +
                         $"PR #{pr.Numero} em `{pr.ShaDoHead[..12]}`. Revisão e merge são humanos.";
        return (repositorio, Json(new Dictionary<string, string>
        {
            ["adicionar"] = TransicoesDeStatus.EmRevisao,
            ["comentario"] = comentario,
            ["head"] = pr.ShaDoHead,
            ["issue"] = Numero(issue),
            ["issue_id"] = Numero(lida.IdNoProvedor),
            ["pull_request"] = Numero(pr.Numero),
            ["pull_request_id"] = Numero(pr.IdNoProvedor),
            ["remover"] = TransicoesDeStatus.EmAndamento,
            ["repositorio_id"] = idDoRepositorio
        }));
    }

    // O disparo do CI manual (#417, AD-132): o host declara o workflow e o começo da branch para este repositório; a PR está aberta e é
    // do próprio repositório. O texto da PR não prova nada; o ledger desta execução prova, para o mesmo repositório, branch e head:
    // - a publicação: aprovada e cumprida (Executada, ou Incerta com o efeito comprovado agora no provedor; efeito negativo ou leitura
    //   inconclusiva não cumprem), no commit que é o head;
    // - a autoria: a abertura Executada cujo resultado é o da criação desta PR (número e base), que o adapter só grava com a criação
    //   comprovada pelo GitHub (resposta da criação apontando a PR, ou PR da própria App), nunca pelo marcador no corpo sozinho.
    //   A PR que já existia ("Já aplicada"), de outra base, ou o resultado gravado antes da AD-132 não comprovam autoria.
    // Um disparo por commit: outro pedido desta execução para o mesmo head, ainda vivo ou já cumprido, recusa. O head lido prende o pedido.
    private async Task<(RepositorioDeCodigo, string)> FatosDoDisparoAsync(string alias, int pullRequest, Execucao execucao,
        Guid? pedidoAtual, CancellationToken cancellationToken)
    {
        var (repositorio, _) = await RepositorioAsync(alias, cancellationToken);
        var disparo = disparos?.Obter(repositorio.Alias) ??
            throw new InvalidOperationException($"O host não declara disparo de CI para {repositorio.Alias}; nada foi pedido.");
        var pr = await provedor.ObterPullRequestAsync(repositorio, CodigoValidator.ExigirNumero(pullRequest, nameof(pullRequest)),
            cancellationToken);
        if (!repositorio.Corresponde(pr.Repositorio) || pr.Repositorio.IdNoProvedor != repositorio.IdNoProvedor ||
            pr.Numero != pullRequest)
            throw new InvalidOperationException("O provedor devolveu uma PR de outro repositório; nada foi pedido.");
        if (pr.Estado != EstadoDoPullRequestDeCodigo.Aberto || pr.DeFork)
            throw new InvalidOperationException($"A PR #{pullRequest} não está aberta neste repositório; nada foi pedido.");
        if (!disparo.Permite(pr.BranchDoHead))
            throw new InvalidOperationException($"A branch da PR #{pullRequest} não é das que o host permite disparar; nada foi pedido.");
        var idDoRepositorio = Numero(repositorio.IdNoProvedor!.Value);
        var acoes = await aprovacoes.ListarDaExecucaoAsync(execucao.Id, cancellationToken);
        bool DoRepositorio(AprovacaoDeAcao a) =>
            a.Alvo == repositorio.Alias && PayloadDaAcao.Parametro(a.Payload, "repositorio_id") == idDoRepositorio;
        bool NoHead(AprovacaoDeAcao a) => DoRepositorio(a) && PayloadDaAcao.Parametro(a.Payload, "branch") == pr.BranchDoHead &&
                                          PayloadDaAcao.Parametro(a.Payload, "commit") == pr.ShaDoHead;

        if (!await PublicadaPelaExecucaoAsync(acoes.Where(a => a.Acao == CatalogoDeAcoes.PublicarBranch.Nome && NoHead(a)),
                cancellationToken))
            throw new InvalidOperationException($"A PR #{pullRequest} não está no head que o D.A.N.T.E. publicou na execução " +
                $"{execucao.Codigo}; nada foi pedido.");
        var criacao = AberturaDePullRequest.ResultadoDaCriacao(pr.Numero, pr.BranchDoHead, pr.BranchDaBase);
        if (!acoes.Any(a => a.Acao == CatalogoDeAcoes.AbrirPullRequest.Nome && a.Estado == EstadoDaAprovacaoDeAcao.Executada &&
                NoHead(a) && PayloadDaAcao.Parametro(a.Payload, "base_branch") == pr.BranchDaBase &&
                string.Equals(a.Resultado, criacao, StringComparison.Ordinal)))
            throw new InvalidOperationException($"A PR #{pullRequest} não foi criada pelo D.A.N.T.E. na execução {execucao.Codigo} " +
                "(autoria não comprovada); nada foi pedido.");
        if (acoes.Any(a => a.Id != pedidoAtual && a.Acao == CatalogoDeAcoes.DispararCi.Nome && DoRepositorio(a) &&
                PayloadDaAcao.Parametro(a.Payload, "head") == pr.ShaDoHead && a.Estado is EstadoDaAprovacaoDeAcao.Pendente or
                    EstadoDaAprovacaoDeAcao.Aprovada or EstadoDaAprovacaoDeAcao.EmExecucao or EstadoDaAprovacaoDeAcao.Executada or
                    EstadoDaAprovacaoDeAcao.Incerto))
            throw new InvalidOperationException($"O CI da PR #{pullRequest} já foi pedido no head {pr.ShaDoHead[..12]}; nada foi pedido.");
        return (repositorio, Json(new Dictionary<string, string>
        {
            ["branch"] = pr.BranchDoHead,
            ["head"] = pr.ShaDoHead,
            ["pull_request"] = Numero(pr.Numero),
            ["pull_request_id"] = Numero(pr.IdNoProvedor),
            ["repositorio_id"] = idDoRepositorio,
            ["workflow"] = disparo.Workflow
        }));
    }

    // A publicação cumprida: Executada, ou Incerta cujo efeito (a branch remota no commit aprovado) o provedor comprova agora.
    private async Task<bool> PublicadaPelaExecucaoAsync(IEnumerable<AprovacaoDeAcao> publicacoes, CancellationToken cancellationToken)
    {
        foreach (var publicacao in publicacoes)
            if (publicacao.Estado == EstadoDaAprovacaoDeAcao.Executada ||
                publicacao.Estado == EstadoDaAprovacaoDeAcao.Incerto && await EfeitoConfirmadoAsync(publicacao, cancellationToken) == true)
                return true;
        return false;
    }

    // ---- remontagem ----

    // O payload com os fatos de agora. Os parâmetros de intenção (o texto da revisão, o título, a base da publicação, a
    // branch) vêm do pedido gravado; todo o resto é relido. Qualquer diferença muda o hash e a aprovação não executa.
    private async Task<(PayloadDaAcao, RepositorioDeCodigo)> RemontarAsync(AprovacaoDeAcao aprovacao, DefinicaoDeAcao acao,
        CancellationToken cancellationToken)
    {
        var execucao = await execucoes.ObterPorIdAsync(aprovacao.IdExecucao, cancellationToken) ??
            throw new InvalidOperationException("Execução não encontrada.");
        var alias = aprovacao.Alvo ?? throw new InvalidOperationException("Pedido sem alvo.");
        string Parametro(string nome) => PayloadDaAcao.Parametro(aprovacao.Payload, nome) ??
            throw new InvalidOperationException($"Pedido sem {nome}.");
        int Inteiro(string nome) => int.Parse(Parametro(nome), NumberStyles.None, CultureInfo.InvariantCulture);

        (RepositorioDeCodigo Repositorio, string Parametros) fatos;
        if (ReferenceEquals(acao, CatalogoDeAcoes.ReivindicarIssue))
            fatos = await FatosDoClaimAsync(alias, Inteiro("issue"), execucao.Codigo, cancellationToken);
        else if (ReferenceEquals(acao, CatalogoDeAcoes.PublicarBranch))
        {
            var (repositorio, baseLida) = await RepositorioAsync(alias, cancellationToken);
            var (parametros, _) = await FatosDaPublicacaoAsync(repositorio, baseLida.BranchPadrao, Parametro("base"),
                Inteiro("issue"), Parametro("branch"), cancellationToken);
            fatos = (repositorio, parametros);
        }
        else if (ReferenceEquals(acao, CatalogoDeAcoes.AbrirPullRequest))
            fatos = await FatosDoPullRequestAsync(alias, Inteiro("issue"), Parametro("branch"), Parametro("titulo"),
                execucao.Codigo, cancellationToken);
        else if (ReferenceEquals(acao, CatalogoDeAcoes.ComentarRevisao))
            fatos = await FatosDoComentarioAsync(alias, Inteiro("pull_request"), Parametro("corpo"), cancellationToken);
        else if (ReferenceEquals(acao, CatalogoDeAcoes.EncaminharParaRevisao))
            fatos = await FatosDoEncaminhamentoAsync(alias, Inteiro("issue"), Inteiro("pull_request"), execucao,
                cancellationToken);
        else if (ReferenceEquals(acao, CatalogoDeAcoes.DispararCi))
            fatos = await FatosDoDisparoAsync(alias, Inteiro("pull_request"), execucao, aprovacao.Id, cancellationToken);
        else throw new InvalidOperationException("Ação fora das mutações de código.");

        var payload = PayloadDaAcao.Montar(acao, execucao.Id, aprovacao.IdEtapa, fatos.Repositorio.Alias, Capacidades(acao),
            SolicitanteDaAcao.Dono(aprovacao.CanalDoDono, aprovacao.IdDoDono), fatos.Parametros);
        return (payload, fatos.Repositorio);
    }

    // ---- apoio ----

    private async Task<PedidoDeAcaoDto> PedirAsync(ProprietarioDaExecucao dono, Execucao execucao, DefinicaoDeAcao acao,
        RepositorioDeCodigo repositorio, string parametros, CancellationToken cancellationToken) =>
        await gateway.SolicitarAsync(new SolicitacaoDeAcaoDto(acao.Nome, execucao.Id, null, repositorio.Alias,
            Capacidades(acao), parametros, dono), cancellationToken);

    // A execução sob a qual a mutação é pedida, do próprio dono (outra é indistinguível de inexistente). Quem decide é o
    // dono da raiz dela; o gateway confere de novo.
    private async Task<Execucao> ExecucaoDoDonoAsync(ProprietarioDaExecucao dono, Guid idExecucao,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(dono);
        var execucao = await execucoes.ObterPorIdAsync(idExecucao, cancellationToken);
        return execucao is not null && dono.EDono(execucao.Canal, execucao.IdDoUsuarioNoCanal)
            ? execucao
            : throw new InvalidOperationException("Execução não encontrada.");
    }

    // O alias pelo cadastro e pela única conexão do host, confirmado agora no provedor (ID e branch padrão).
    private async Task<(RepositorioDeCodigo, RepositorioNoProvedorDto)> RepositorioAsync(string alias,
        CancellationToken cancellationToken)
    {
        var normalizado = CodigoValidator.ExigirAlias(alias?.Trim().ToLowerInvariant());
        var cadastrado = repositorios.Resolver(normalizado);
        var lido = await provedor.ObterRepositorioAsync(cadastrado, cancellationToken);
        if (!cadastrado.Corresponde(lido.Repositorio) || lido.Repositorio.IdNoProvedor is null)
            throw new InvalidOperationException("O provedor devolveu outro repositório; nada foi pedido.");
        return (lido.Repositorio, lido);
    }

    private async Task<IssueDeCodigoDto> IssueReivindicadaAsync(RepositorioDeCodigo repositorio, int issue,
        CancellationToken cancellationToken)
    {
        var lida = await provedor.ObterIssueAsync(repositorio, CodigoValidator.ExigirNumero(issue, nameof(issue)),
            cancellationToken);
        if (!repositorio.Corresponde(lida.Repositorio) || lida.Repositorio.IdNoProvedor != repositorio.IdNoProvedor ||
            lida.Numero != issue)
            throw new InvalidOperationException("O provedor devolveu outra Issue; nada foi pedido.");
        if (lida.EhPullRequest || lida.Estado != EstadoDoItemDeCodigo.Aberto)
            throw new InvalidOperationException($"A Issue #{issue} não está aberta; nada foi pedido.");
        var status = lida.Labels.Where(l => l.StartsWith(PoliticaDaEsteira.PrefixoDeStatus, StringComparison.Ordinal)).ToArray();
        if (status is not [TransicoesDeStatus.EmAndamento])
            throw new InvalidOperationException($"A Issue #{issue} não está reivindicada ({TransicoesDeStatus.EmAndamento}); " +
                "nada foi pedido.");
        return lida;
    }

    // O desfecho da porta no vocabulário do gateway: JaAplicada é a ação cumprida (o efeito já existia).
    private static DesfechoDaAcaoProtegida Desfecho(DesfechoDaMutacaoDeCodigo desfecho) => desfecho switch
    {
        DesfechoDaMutacaoDeCodigo.Aplicada a => new DesfechoDaAcaoProtegida.Executada(a.Detalhe),
        DesfechoDaMutacaoDeCodigo.JaAplicada j => new DesfechoDaAcaoProtegida.Executada($"Já aplicada: {j.Detalhe}"),
        DesfechoDaMutacaoDeCodigo.Recusada r => new DesfechoDaAcaoProtegida.SemEfeito(r.Mensagem),
        DesfechoDaMutacaoDeCodigo.Incerta i => new DesfechoDaAcaoProtegida.Incerta(i.Mensagem, i.EstadoObservado),
        _ => new DesfechoDaAcaoProtegida.Incerta(AprovacoesDeAcaoAppService.MotivoDaFalhaInesperada, null)
    };

    private static string Json(Dictionary<string, string> parametros) => JsonSerializer.Serialize(parametros);

    private static string Numero(long valor) => valor.ToString(CultureInfo.InvariantCulture);

    // A mesma normalização do payload (NFC, \n, sem pontas).
    private static string Normalizar(string? texto) =>
        (texto ?? "").Normalize(System.Text.NormalizationForm.FormC).Replace("\r\n", "\n", StringComparison.Ordinal)
        .Replace('\r', '\n').Trim();
}
