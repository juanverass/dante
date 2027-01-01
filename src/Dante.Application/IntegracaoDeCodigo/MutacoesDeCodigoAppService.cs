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
    IDisparosDeCi? disparos = null,
    IIssueDaEsteiraRepository? issuesDaEsteira = null,
    IPoliticasDaEsteira? politicas = null,
    IEventoDeOrquestracaoRepository? eventos = null,
    IEtapaDaExecucaoRepository? etapas = null,
    IParticipanteDaExecucaoRepository? participantes = null) : IMutacoesDeCodigoAppService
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
        "github.atualizar_branch" => ["git.push"],
        _ => throw new ArgumentOutOfRangeException(nameof(acao), "Ação fora das mutações de código.")
    };

    public async Task<PedidoDeAcaoDto> SolicitarReivindicacaoAsync(ProprietarioDaExecucao dono, Guid idExecucao, string alias,
        int issue, CancellationToken cancellationToken = default)
    {
        var execucao = await ExecucaoDoDonoAsync(dono, idExecucao, cancellationToken);
        var (repositorio, parametros) = await FatosDaReivindicacaoAsync(alias, issue, execucao, cancellationToken);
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
        var (repositorio, parametros) = await FatosDoPullRequestAsync(alias, issue, nome, titulo?.Trim(), execucao, null,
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
        var (repositorio, parametros) = await FatosDoEncaminhamentoAsync(alias, issue, pullRequest, execucao, null, null,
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

    public async Task<PedidoDeAcaoDto> SolicitarAtualizacaoAsync(ProprietarioDaExecucao dono, Guid idExecucao, string alias,
        int issue, int pullRequest, string branch, CancellationToken cancellationToken = default)
    {
        var execucao = await ExecucaoDoDonoAsync(dono, idExecucao, cancellationToken);
        var nome = CodigoValidator.ExigirBranchDoDante(branch);
        var (repositorio, parametros, _) = await FatosDaAtualizacaoAsync(alias, issue, pullRequest, nome, execucao, cancellationToken);
        return await PedirAsync(dono, execucao, CatalogoDeAcoes.AtualizarBranch, repositorio, parametros, cancellationToken);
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
        IReadOnlyDictionary<string, MergeAutorizadoDto>? merges = null;
        var execucao = new ExecucaoDaAcaoProtegida(acao,
            async (gravada, token) =>
            {
                var (payload, repositorio, provados) = await RemontarAsync(gravada, acao, token);
                (confirmado, merges) = (repositorio, provados);
                return payload;
            },
            async (gravada, token) => Desfecho(await mutacoes.ExecutarAsync(
                ComandosDaAprovacao.Montar(gravada, confirmado!) switch
                {
                    // Os merges provados na remontagem vão à inspeção do adapter, imediatamente antes do push.
                    AtualizacaoDeBranch atualizacao when merges is not null => atualizacao with { Merges = merges },
                    var comando => comando
                }, token)));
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

    public async Task<SituacaoDaEntregaDto> LerEntregaAsync(string alias, int issue, int? pullRequest,
        CancellationToken cancellationToken = default)
    {
        RepositorioDeCodigo repositorio;
        try
        {
            (repositorio, _) = await RepositorioAsync(alias, cancellationToken);
        }
        catch (Exception falha) when (Inconclusiva(falha))
        {
            return new(null, null);
        }
        // Cada leitura vale sozinha: a PR mesclada encerra a espera mesmo sem a Issue lida, e a Issue concluída mesmo sem PR.
        PullRequestDaEntregaDto? lidaPr = null;
        if (pullRequest is { } numero)
            try
            {
                var pr = await provedor.ObterPullRequestAsync(repositorio, CodigoValidator.ExigirNumero(numero, nameof(pullRequest)),
                    cancellationToken);
                if (repositorio.Corresponde(pr.Repositorio) && pr.Repositorio.IdNoProvedor == repositorio.IdNoProvedor && pr.Numero == numero)
                    lidaPr = new(pr.Estado, pr.ShaDoHead, pr.DeFork);
            }
            catch (Exception falha) when (Inconclusiva(falha))
            {
            }
        EstadoDoItemDeCodigo? estadoDaIssue = null;
        try
        {
            var lida = await provedor.ObterIssueAsync(repositorio, CodigoValidator.ExigirNumero(issue, nameof(issue)), cancellationToken);
            if (repositorio.Corresponde(lida.Repositorio) && lida.Repositorio.IdNoProvedor == repositorio.IdNoProvedor &&
                lida.Numero == issue && !lida.EhPullRequest)
                estadoDaIssue = lida.Estado;
        }
        catch (Exception falha) when (Inconclusiva(falha))
        {
        }
        return new(lidaPr, estadoDaIssue);

        static bool Inconclusiva(Exception falha) =>
            falha is FalhaNoProvedorDeCodigoException or InvalidOperationException or ArgumentException;
    }

    public async Task<LeituraDaDevolucaoDto> LerDevolucaoAsync(string alias, int issue, int pullRequest,
        CancellationToken cancellationToken = default)
    {
        RepositorioDeCodigo repositorio;
        try
        {
            (repositorio, _) = await RepositorioAsync(alias, cancellationToken);
        }
        catch (Exception falha) when (Inconclusiva(falha))
        {
            return new(null, null, [], null);
        }
        var numero = CodigoValidator.ExigirNumero(pullRequest, nameof(pullRequest));
        PullRequestDaEntregaDto? lidaPr = null;
        try
        {
            var pr = await provedor.ObterPullRequestAsync(repositorio, numero, cancellationToken);
            if (repositorio.Corresponde(pr.Repositorio) && pr.Repositorio.IdNoProvedor == repositorio.IdNoProvedor && pr.Numero == numero)
                lidaPr = new(pr.Estado, pr.ShaDoHead, pr.DeFork);
        }
        catch (Exception falha) when (Inconclusiva(falha))
        {
        }
        // Sem leitura da PR, nada decide. Mesclada, fechada ou de fork, ela não é corrigida, mas as revisões são lidas do mesmo jeito: o
        // pedido de alterações que não vai ser atendido aparece com o motivo.
        if (lidaPr is null) return new(null, null, [], null);
        EstadoDoItemDeCodigo? estadoDaIssue = null;
        IReadOnlyList<string> labels = [];
        try
        {
            var lida = await provedor.ObterIssueAsync(repositorio, CodigoValidator.ExigirNumero(issue, nameof(issue)), cancellationToken);
            if (repositorio.Corresponde(lida.Repositorio) && lida.Repositorio.IdNoProvedor == repositorio.IdNoProvedor &&
                lida.Numero == issue && !lida.EhPullRequest)
                (estadoDaIssue, labels) = (lida.Estado, lida.Labels);
        }
        catch (Exception falha) when (Inconclusiva(falha))
        {
        }
        ListaDeRevisoesDto? revisoes = null;
        try
        {
            revisoes = await provedor.ListarRevisoesAsync(repositorio, numero, cancellationToken);
        }
        catch (Exception falha) when (Inconclusiva(falha))
        {
        }
        return new(lidaPr, estadoDaIssue, labels, revisoes);

        static bool Inconclusiva(Exception falha) =>
            falha is FalhaNoProvedorDeCodigoException or InvalidOperationException or ArgumentException;
    }

    // O ledger que prova a branch da PR: o da execução e, quando ela é a correção de uma PR devolvida pela revisão (#240, AD-165), os
    // das vezes anteriores da mesma Issue na mesma PR. Só entra quem o vínculo da própria execução liga a esta PR.
    private async Task<IReadOnlyList<AprovacaoDeAcao>> LedgerDaPrAsync(Execucao execucao, string alias, int issue, int pullRequest,
        CancellationToken cancellationToken)
    {
        var proprio = await aprovacoes.ListarDaExecucaoAsync(execucao.Id, cancellationToken);
        if (issuesDaEsteira is null || await issuesDaEsteira.ObterDaExecucaoAsync(execucao.Id, cancellationToken) is not
                { PullRequest: { } pr } vinculo || pr != pullRequest || vinculo.Issue != issue ||
            !string.Equals(vinculo.Alias, alias, StringComparison.OrdinalIgnoreCase))
            return proprio;
        var vezes = await ContinuacaoDaPr.VezesAsync(issuesDaEsteira, vinculo.Alias, issue, pr, cancellationToken);
        if (!ContinuacaoDaPr.EhDevolucao(vezes, vinculo)) return proprio;
        var anteriores = await ContinuacaoDaPr.LedgerAsync(aprovacoes,
            vezes.Where(v => v.Id != vinculo.Id && v.CriadaEm <= vinculo.CriadaEm), alias, cancellationToken);
        return [.. anteriores, .. proprio];
    }

    // ---- fatos de cada ação ----

    // O claim da execução: o da Issue pronta (FatosDoClaimAsync) ou, quando a execução é a correção de uma PR devolvida pela revisão
    // humana (#240, AD-165), o da retomada (FatosDaRetomadaAsync). Quem decide é o vínculo da própria execução, nunca o chamador.
    private async Task<(RepositorioDeCodigo, string)> FatosDaReivindicacaoAsync(string alias, int issue, Execucao execucao,
        CancellationToken cancellationToken) =>
        await DevolucaoDaExecucaoAsync(execucao, alias, issue, cancellationToken) is { } devolucao
            ? await FatosDaRetomadaAsync(alias, issue, execucao, devolucao.Vinculo, devolucao.Anteriores, cancellationToken)
            : await FatosDoClaimAsync(alias, issue, execucao.Codigo, cancellationToken);

    // O vínculo da execução que corrige uma PR devolvida, e as vezes anteriores da mesma Issue nessa PR; nulo nas outras execuções.
    private async Task<(IssueDaEsteira Vinculo, IReadOnlyList<IssueDaEsteira> Anteriores)?> DevolucaoDaExecucaoAsync(Execucao execucao,
        string alias, int issue, CancellationToken cancellationToken)
    {
        if (issuesDaEsteira is null || await issuesDaEsteira.ObterDaExecucaoAsync(execucao.Id, cancellationToken) is not
                { PullRequest: { } pr } vinculo || vinculo.Issue != issue ||
            !string.Equals(vinculo.Alias, alias?.Trim(), StringComparison.OrdinalIgnoreCase))
            return null;
        var vezes = await ContinuacaoDaPr.VezesAsync(issuesDaEsteira, vinculo.Alias, issue, pr, cancellationToken);
        return ContinuacaoDaPr.EhDevolucao(vezes, vinculo)
            ? (vinculo, vezes.Where(v => v.Id != vinculo.Id && v.CriadaEm <= vinculo.CriadaEm).ToArray())
            : null;
    }

    // A retomada da PR devolvida pela revisão humana (#240, AD-165): status:review → status:in-progress, com um comentário do D.A.N.T.E.,
    // só enquanto tudo o que a devolução leu continua valendo, relido agora no pedido e de novo na remontagem antes de executar: a Issue
    // aberta e só em status:review, a PR aberta no mesmo repositório, o head dela exatamente no último commit que o D.A.N.T.E. publicou
    // (a mesma prova da seleção e da worktree, ContinuacaoDaPr.ProvarHeadAsync) e um pedido de alterações pendente, nesse head, de quem
    // pode autorizar (SinalDeDevolucao), o mesmo que originou a execução e nenhum que uma vez anterior já atendeu. PR mesclada, fechada, com commit de pessoa, pedido desfeito ou Issue que
    // saiu de revisão: nada é pedido, e nenhuma escrita começa. O payload é o do claim; a base é a branch e o head da PR, de onde a
    // correção parte.
    private async Task<(RepositorioDeCodigo, string)> FatosDaRetomadaAsync(string alias, int issue, Execucao execucao,
        IssueDaEsteira vinculo, IReadOnlyList<IssueDaEsteira> anteriores, CancellationToken cancellationToken)
    {
        var politica = politicas?.Obter(alias.Trim().ToLowerInvariant()) ??
            throw new InvalidOperationException("A política da esteira não está disponível neste host; nada foi pedido.");
        var pullRequest = vinculo.PullRequest!.Value;
        var (repositorio, _) = await RepositorioAsync(alias, cancellationToken);
        var lida = await provedor.ObterIssueAsync(repositorio, CodigoValidator.ExigirNumero(issue, nameof(issue)), cancellationToken);
        if (!repositorio.Corresponde(lida.Repositorio) || lida.Repositorio.IdNoProvedor != repositorio.IdNoProvedor || lida.Numero != issue)
            throw new InvalidOperationException("O provedor devolveu outra Issue; nada foi pedido.");
        if (lida.EhPullRequest || lida.Estado != EstadoDoItemDeCodigo.Aberto)
            throw new InvalidOperationException($"A Issue #{issue} não está aberta; nada foi pedido.");
        var status = lida.Labels.Where(l => l.StartsWith(PoliticaDaEsteira.PrefixoDeStatus, StringComparison.Ordinal)).ToArray();
        if (status is not [TransicoesDeStatus.EmRevisao])
            throw new InvalidOperationException($"A Issue #{issue} não está em {TransicoesDeStatus.EmRevisao}; nada foi pedido.");
        var pr = await provedor.ObterPullRequestAsync(repositorio, CodigoValidator.ExigirNumero(pullRequest, nameof(pullRequest)),
            cancellationToken);
        if (!repositorio.Corresponde(pr.Repositorio) || pr.Repositorio.IdNoProvedor != repositorio.IdNoProvedor || pr.Numero != pullRequest)
            throw new InvalidOperationException("O provedor devolveu uma PR de outro repositório; nada foi pedido.");
        if (pr.Estado == EstadoDoPullRequestDeCodigo.Mesclado)
            throw new InvalidOperationException($"A PR #{pullRequest} já foi mesclada; nada foi pedido.");
        if (pr.Estado != EstadoDoPullRequestDeCodigo.Aberto || pr.DeFork)
            throw new InvalidOperationException($"A PR #{pullRequest} não está aberta neste repositório; nada foi pedido.");
        var ledger = await ContinuacaoDaPr.LedgerAsync(aprovacoes, anteriores, repositorio.Alias, cancellationToken);
        var prova = await ContinuacaoDaPr.ProvarHeadAsync(ledger, EfeitoConfirmadoAsync, cancellationToken);
        if (prova.Pendente is { } incerto)
            throw new InvalidOperationException($"O avanço da branch da PR #{pullRequest} para " +
                $"{PayloadDaAcao.Parametro(incerto.Payload, "commit")?[..12]} ficou incerto e o GitHub não o confirma; nada foi pedido.");
        if (prova.Head is not { } head)
            throw new InvalidOperationException($"O ledger não prova o commit que o D.A.N.T.E. publicou na PR #{pullRequest}; nada foi pedido.");
        if (!string.Equals(pr.ShaDoHead, head, StringComparison.OrdinalIgnoreCase))
            throw new RemontagemRecusadaComAvisoException(IntervencaoNaPr(pullRequest, pr.BranchDoHead, pr.ShaDoHead, head));
        var revisoes = await provedor.ListarRevisoesAsync(repositorio, pullRequest, cancellationToken);
        // A revisão pendente é a que esta execução nasceu para atender (gravada no ledger ao nascer), nunca uma que uma vez anterior já
        // atendeu: a idempotência é pelo id, não pelo horário do GitHub comparado com o relógio local. Sem o ledger de eventos neste host,
        // vale o horário da vez anterior.
        var esperada = eventos is null ? null : await ContinuacaoDaPr.RevisaoDaExecucaoAsync(eventos, execucao.Id, cancellationToken);
        var pedido = eventos is null
            ? Esteira.SinalDeDevolucao.Ler(revisoes, politica.Autorizadores, head,
                anteriores.Count == 0 ? vinculo.CriadaEm : anteriores.Max(v => v.CriadaEm))
            : Esteira.SinalDeDevolucao.Ler(revisoes, politica.Autorizadores, head, DateTimeOffset.MinValue,
                await ContinuacaoDaPr.RevisoesAtendidasAsync(eventos, anteriores, cancellationToken));
        if (pedido is null)
            throw new InvalidOperationException($"A PR #{pullRequest} não tem, no head {head[..12]}, um pedido de alterações pendente de " +
                "quem pode autorizar; nada foi pedido.");
        if (esperada is { } revisao && pedido.IdDaRevisao != revisao)
            throw new InvalidOperationException($"O pedido de alterações que vale agora na PR #{pullRequest} não é o que originou a " +
                $"execução {execucao.Codigo}; nada foi pedido.");
        var comentario = $"Issue retomada pelo D.A.N.T.E. para a execução {execucao.Codigo}: a revisão de {pedido.Revisor.Login} pediu " +
                         $"alterações na PR #{pullRequest} em `{head[..12]}`. A correção vai à mesma branch e à mesma PR, sem reescrever o " +
                         "histórico; revisão e merge são humanos.";
        return (repositorio, Json(new Dictionary<string, string>
        {
            ["adicionar"] = TransicoesDeStatus.EmAndamento,
            ["base_branch"] = CodigoValidator.ExigirBranchDoDante(pr.BranchDoHead),
            ["base_sha"] = head,
            ["comentario"] = comentario,
            ["issue"] = Numero(issue),
            ["issue_id"] = Numero(lida.IdNoProvedor),
            ["politica_hash"] = politica.Hash,
            ["politica_versao"] = Numero(politica.Versao),
            ["remover"] = TransicoesDeStatus.EmRevisao,
            ["repositorio_id"] = Numero(repositorio.IdNoProvedor!.Value)
        }));
    }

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
        string? titulo, Execucao execucao, string? corpoDoPedido, CancellationToken cancellationToken)
    {
        var (repositorio, baseLida) = await RepositorioAsync(alias, cancellationToken);
        var lida = await IssueReivindicadaAsync(repositorio, issue, cancellationToken);
        var head = await provedor.ObterShaDaBranchAsync(repositorio, branch, cancellationToken) ??
            throw new InvalidOperationException($"A branch {branch} não existe no provedor; publique-a antes. Nada foi pedido.");
        var corpo = $"Closes #{issue}\n\nPR aberta pelo D.A.N.T.E. a partir da execução {execucao.Codigo}: branch `{branch}` em " +
                    $"`{head[..12]}`. Revisão e merge são humanos.{await RevisaoAutomaticaAsync(execucao, corpoDoPedido, cancellationToken)}";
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
    // headDoPedido: na remontagem, o head gravado no pedido; nulo ao pedir.
    private async Task<(RepositorioDeCodigo, string)> FatosDoEncaminhamentoAsync(string alias, int issue, int pullRequest,
        Execucao execucao, string? headDoPedido, string? comentarioDoPedido, CancellationToken cancellationToken)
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
        // A abertura que criou esta PR (#416): "já aplicada" ou outra PR da mesma branch não contam. Na correção de uma PR devolvida pela
        // revisão humana (#240, AD-165), a abertura e a cadeia publicada vêm também das vezes anteriores ligadas a esta PR pelo vínculo.
        var ledger = await LedgerDaPrAsync(execucao, repositorio.Alias, issue, pullRequest, cancellationToken);
        var abertura = ledger.Any(a =>
            a.Alvo == repositorio.Alias && PayloadDaAcao.Parametro(a.Payload, "repositorio_id") == idDoRepositorio &&
            PayloadDaAcao.Parametro(a.Payload, "issue") == Numero(issue) &&
            ProvaDaAbertura.ComprovaParaEncaminhar(a, pr.Numero, pr.BranchDoHead));
        if (!abertura)
            throw new InvalidOperationException($"A PR #{pullRequest} não foi aberta pelo D.A.N.T.E. para a Issue #{issue} " +
                $"na execução {execucao.Codigo}; nada foi pedido.");
        // O head lido agora tem de ser o último que esta execução publicou (#497, AD-163): commit de outro autor não vai à revisão em nome
        // da execução. Vale ao pedir e na remontagem antes de executar. Na remontagem, o head que mudou desde o pedido já muda o payload
        // (e nada roda); o que recusa aqui é o pedido preso a um head que esta execução não publicou.
        var doRepositorio = ledger.Where(a => a.Alvo == repositorio.Alias).ToArray();
        var confirmadas = new HashSet<Guid>();
        foreach (var incerta in CadeiaDePublicacao.Incertas(doRepositorio, pr.BranchDoHead)
                     .Where(a => PayloadDaAcao.Parametro(a.Payload, "commit") == pr.ShaDoHead))
            if (await EfeitoConfirmadoAsync(incerta, cancellationToken) == true) confirmadas.Add(incerta.Id);
        var publicado = CadeiaDePublicacao.HeadDaPr(doRepositorio, confirmadas);
        if (publicado is null)
            throw new InvalidOperationException($"A execução {execucao.Codigo} não registra o commit que levou à PR #{pullRequest}; " +
                "nada foi pedido.");
        if (!string.Equals(publicado, pr.ShaDoHead, StringComparison.OrdinalIgnoreCase) &&
            (headDoPedido is null || string.Equals(headDoPedido, pr.ShaDoHead, StringComparison.OrdinalIgnoreCase)))
            throw new RemontagemRecusadaComAvisoException(IntervencaoNaPr(pullRequest, pr.BranchDoHead, pr.ShaDoHead, publicado));
        var comentario = $"Issue encaminhada para revisão pelo D.A.N.T.E. a partir da execução {execucao.Codigo}: " +
                         $"PR #{pr.Numero} em `{pr.ShaDoHead[..12]}`. Revisão e merge são humanos." +
                         await RevisaoAutomaticaAsync(execucao, comentarioDoPedido, cancellationToken);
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
    // do próprio repositório. O texto da PR não prova nada; o ledger desta execução prova, para o mesmo repositório e branch:
    // - o head: é o último commit da cadeia publicada (CadeiaDePublicacao: a publicação e os avanços, #416), e a ação que o publicou foi
    //   cumprida (Executada, ou Incerta com o efeito comprovado agora no provedor; efeito negativo ou leitura inconclusiva não cumprem);
    // - a autoria: a abertura que criou esta PR, para a base dela (ProvaDaAbertura), sobre um commit da cadeia. A PR que já existia
    //   ("Já aplicada"), de outra base, ou o resultado gravado antes da AD-132 não comprovam autoria.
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
        var daBranch = acoes.Where(a => DoRepositorio(a) && PayloadDaAcao.Parametro(a.Payload, "branch") == pr.BranchDoHead).ToArray();

        var confirmadas = new HashSet<Guid>();
        foreach (var incerta in CadeiaDePublicacao.Incertas(daBranch, pr.BranchDoHead)
                     .Where(a => PayloadDaAcao.Parametro(a.Payload, "commit") == pr.ShaDoHead))
            if (await EfeitoConfirmadoAsync(incerta, cancellationToken) == true) confirmadas.Add(incerta.Id);
        var cadeia = CadeiaDePublicacao.De(daBranch, pr.BranchDoHead, confirmadas);
        if (cadeia?.Head != pr.ShaDoHead || !daBranch.Any(a =>
                (a.Acao == CatalogoDeAcoes.PublicarBranch.Nome || a.Acao == CatalogoDeAcoes.AtualizarBranch.Nome) &&
                PayloadDaAcao.Parametro(a.Payload, "commit") == pr.ShaDoHead &&
                (a.Estado == EstadoDaAprovacaoDeAcao.Executada || confirmadas.Contains(a.Id))))
            throw new InvalidOperationException($"A PR #{pullRequest} não está no head que o D.A.N.T.E. publicou na execução " +
                $"{execucao.Codigo}; nada foi pedido.");
        if (!daBranch.Any(a => ProvaDaAbertura.Comprova(a, pr.Numero, pr.BranchDoHead, pr.BranchDaBase) &&
                               cadeia.Commits.Contains(PayloadDaAcao.Parametro(a.Payload, "commit"))))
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

    // O avanço da branch da PR (#416, AD-131). A PR tem de ser a que o D.A.N.T.E. abriu nesta execução para a Issue, da branch
    // pedida, aberta. O head esperado não é lido no GitHub, é o do ledger: o commit da publicação executada nesta execução,
    // seguido pelos avanços executados depois dela. Se a PR ou a branch remota estão em outro commit, alguém mais escreveu
    // nela: nada é pedido, e a decisão é do dono. A branch local precisa avançar a partir desse head, sobre a mesma base.
    //
    // O commit que avança é a entrega do artefato revisado sobre o head, ou um merge da branch principal que os eventos da
    // atualização da PR provam (#423, AD-134): gravado pelo D.A.N.T.E. sobre este head, com a principal registrada como segundo
    // pai e o conteúdo validado (e revisado, se houve conflito). Os merges provados antes, já publicados, também passam pela
    // inspeção, pelos mesmos pais.
    private async Task<(RepositorioDeCodigo, string, IReadOnlyDictionary<string, MergeAutorizadoDto>)> FatosDaAtualizacaoAsync(
        string alias, int issue, int pullRequest, string branch, Execucao execucao, CancellationToken cancellationToken)
    {
        var (repositorio, baseLida) = await RepositorioAsync(alias, cancellationToken);
        await IssueEmTrabalhoAsync(repositorio, issue, cancellationToken);
        var pr = await provedor.ObterPullRequestAsync(repositorio, CodigoValidator.ExigirNumero(pullRequest, nameof(pullRequest)),
            cancellationToken);
        if (!repositorio.Corresponde(pr.Repositorio) || pr.Repositorio.IdNoProvedor != repositorio.IdNoProvedor ||
            pr.Numero != pullRequest)
            throw new InvalidOperationException("O provedor devolveu uma PR de outro repositório; nada foi pedido.");
        if (pr.Estado != EstadoDoPullRequestDeCodigo.Aberto || pr.DeFork)
            throw new InvalidOperationException($"A PR #{pullRequest} não está aberta neste repositório; nada foi pedido.");
        if (pr.BranchDoHead != branch || pr.BranchDaBase != baseLida.BranchPadrao)
            throw new InvalidOperationException($"A PR #{pullRequest} não é da branch {branch} para {baseLida.BranchPadrao}; " +
                "nada foi pedido.");

        var idDoRepositorio = Numero(repositorio.IdNoProvedor!.Value);
        var ledger = await LedgerDaPrAsync(execucao, repositorio.Alias, issue, pullRequest, cancellationToken);
        var doPedido = ledger.Where(a => a.Alvo == repositorio.Alias &&
            PayloadDaAcao.Parametro(a.Payload, "repositorio_id") == idDoRepositorio &&
            PayloadDaAcao.Parametro(a.Payload, "issue") == Numero(issue) &&
            PayloadDaAcao.Parametro(a.Payload, "branch") == branch).ToArray();
        var remoto = await provedor.ObterShaDaBranchAsync(repositorio, branch, cancellationToken);
        // Um push sem resposta cujo commit a branch mostra agora aconteceu (AD-144), por mais que tenha demorado a aparecer.
        var incertas = CadeiaDePublicacao.Incertas(doPedido, branch);
        var cadeia = CadeiaDePublicacao.De(doPedido, branch,
                incertas.Where(a => PayloadDaAcao.Parametro(a.Payload, "commit") == remoto).Select(a => a.Id).ToHashSet()) ??
            throw new InvalidOperationException($"A branch {branch} não foi publicada pelo D.A.N.T.E. na execução " +
                $"{execucao.Codigo}; nada foi pedido.");
        // A PR consultada é a que o D.A.N.T.E. criou (não uma que já existia, nem outra aberta depois com o mesmo head), e a
        // criação foi sobre um commit da cadeia publicada.
        if (!doPedido.Any(a => ProvaDaAbertura.Comprova(a, pr.Numero, branch) &&
                                 cadeia.Commits.Contains(PayloadDaAcao.Parametro(a.Payload, "commit"))))
            throw new InvalidOperationException($"A PR #{pullRequest} não foi aberta pelo D.A.N.T.E. para a Issue #{issue} " +
                $"na execução {execucao.Codigo}; nada foi pedido.");
        var baseDoCommit = cadeia.Base;
        var head = cadeia.Head;
        // Um avanço deste head ainda sem efeito visível: o push pode ter acontecido, e nada é enviado por cima dele.
        if (remoto == head && incertas.FirstOrDefault(a => PayloadDaAcao.Parametro(a.Payload, "head") == head) is { } incerta)
            throw new InvalidOperationException($"O avanço da branch {branch} para " +
                $"{PayloadDaAcao.Parametro(incerta.Payload, "commit")?[..12]} ficou incerto e ainda não aparece no GitHub; nada é reenviado.");
        // Commit de outra pessoa: o aviso vai ao dono também quando a mudança aparece só na remontagem da aprovação.
        if (pr.ShaDoHead != head)
            throw new RemontagemRecusadaComAvisoException(IntervencaoNaPr(pullRequest, branch, pr.ShaDoHead, head));
        if (remoto != head)
            throw new RemontagemRecusadaComAvisoException(IntervencaoNaPr(pullRequest, branch, remoto, head));

        // Os merges já publicados na PR podem ser de uma vez anterior da mesma Issue, quando esta execução corrige a PR devolvida (#240,
        // AD-165): a prova deles está nos eventos daquela execução. Só entram as execuções do ledger desta PR, ligadas pelo vínculo, e o
        // commit que avança agora continua exigindo a prova da própria execução.
        var provados = new List<Esteira.MergeProvado>();
        var proprios = new HashSet<string>(StringComparer.Ordinal);
        if (eventos is not null)
            foreach (var id in ledger.Select(a => a.IdExecucao).Append(execucao.Id).Distinct())
            {
                var daExecucao = Esteira.ProvaDaIntegracao.Provados(Esteira.RegistroDaAtualizacaoDaPr.Ler(
                    await eventos.ListarDaExecucaoAsync(id, cancellationToken), pr.Numero));
                provados.AddRange(daExecucao);
                if (id == execucao.Id) proprios.UnionWith(daExecucao.Select(m => m.Commit));
            }
        var merges = provados.GroupBy(m => m.Commit)
            .Where(g => g.Select(m => (m.Head, m.Principal, m.Arvore)).Distinct().Count() == 1)
            .ToDictionary(g => g.Key, g => new MergeAutorizadoDto(g.First().Head, g.First().Principal, g.First().Arvore),
                StringComparer.Ordinal);
        var inspecionada = await inspecao.InspecionarAtualizacaoAsync(repositorio, branch, baseDoCommit, head, merges,
            cancellationToken);
        if (inspecionada.Violacao is { } violacao)
            throw new InvalidOperationException($"A branch {branch} não pode avançar: {violacao}. Nada foi pedido.");
        if (inspecionada.Base != baseDoCommit || inspecionada.Head != head)
            throw new InvalidOperationException("A inspeção conferiu outra base ou outro head; nada foi pedido.");
        // A entrega incremental: o commit que avança é o da entrega executada do artefato revisado, gravado sobre o head
        // publicado. Um commit feito por outra via na branch local, mesmo descendente, não é o que o dono aprovou.
        if (!ledger.Any(a => a.Acao == CatalogoDeAcoes.EntregarArtefatoDoRoteiro.Nome &&
                             a.Estado == EstadoDaAprovacaoDeAcao.Executada &&
                             PayloadDaAcao.Parametro(a.Payload, "branch") == branch &&
                             PayloadDaAcao.Parametro(a.Payload, "base") == head &&
                             EntregaDoArtefatoAppService.CommitEntregue(a) == inspecionada.Commit) &&
            !(proprios.Contains(inspecionada.Commit) && merges.TryGetValue(inspecionada.Commit, out var merge) && merge.PrimeiroPai == head && inspecionada.Commits == 1))
            throw new InvalidOperationException($"O commit {inspecionada.Commit[..12]} da branch {branch} não é a entrega do " +
                $"artefato revisado nem um merge da branch principal validado sobre {head[..12]}; nada foi pedido.");
        return (repositorio, Json(new Dictionary<string, string>
        {
            ["arquivos"] = Numero(inspecionada.Arquivos),
            ["base"] = baseDoCommit,
            ["base_branch"] = baseLida.BranchPadrao,
            ["branch"] = branch,
            ["commit"] = inspecionada.Commit,
            ["commits"] = Numero(inspecionada.Commits),
            ["head"] = head,
            ["issue"] = Numero(issue),
            ["pull_request"] = Numero(pr.Numero),
            ["pull_request_id"] = Numero(pr.IdNoProvedor),
            ["repositorio_id"] = idDoRepositorio
        }), merges);
    }

    // Um commit que o D.A.N.T.E. não publicou na branch da PR: nada é pedido nem executado, e a correção volta ao dono.
    private static string IntervencaoNaPr(int pullRequest, string branch, string? atual, string esperado) =>
        $"A PR #{pullRequest} tem commit que o D.A.N.T.E. não publicou (branch {branch} em {atual?[..12] ?? "ausente"}, " +
        $"esperado {esperado[..12]}); nada foi pedido nem enviado, e a correção fica com o dono.";

    // ---- remontagem ----

    // O payload com os fatos de agora. Os parâmetros de intenção (o texto da revisão, o título, a base da publicação, a
    // branch) vêm do pedido gravado; todo o resto é relido. Qualquer diferença muda o hash e a aprovação não executa.
    private async Task<(PayloadDaAcao, RepositorioDeCodigo, IReadOnlyDictionary<string, MergeAutorizadoDto>?)> RemontarAsync(
        AprovacaoDeAcao aprovacao, DefinicaoDeAcao acao, CancellationToken cancellationToken)
    {
        var execucao = await execucoes.ObterPorIdAsync(aprovacao.IdExecucao, cancellationToken) ??
            throw new InvalidOperationException("Execução não encontrada.");
        var alias = aprovacao.Alvo ?? throw new InvalidOperationException("Pedido sem alvo.");
        string Parametro(string nome) => PayloadDaAcao.Parametro(aprovacao.Payload, nome) ??
            throw new InvalidOperationException($"Pedido sem {nome}.");
        int Inteiro(string nome) => int.Parse(Parametro(nome), NumberStyles.None, CultureInfo.InvariantCulture);

        (RepositorioDeCodigo Repositorio, string Parametros) fatos;
        IReadOnlyDictionary<string, MergeAutorizadoDto>? merges = null;
        if (ReferenceEquals(acao, CatalogoDeAcoes.ReivindicarIssue))
            fatos = await FatosDaReivindicacaoAsync(alias, Inteiro("issue"), execucao, cancellationToken);
        else if (ReferenceEquals(acao, CatalogoDeAcoes.PublicarBranch))
        {
            var (repositorio, baseLida) = await RepositorioAsync(alias, cancellationToken);
            var (parametros, _) = await FatosDaPublicacaoAsync(repositorio, baseLida.BranchPadrao, Parametro("base"),
                Inteiro("issue"), Parametro("branch"), cancellationToken);
            fatos = (repositorio, parametros);
        }
        else if (ReferenceEquals(acao, CatalogoDeAcoes.AbrirPullRequest))
            fatos = await FatosDoPullRequestAsync(alias, Inteiro("issue"), Parametro("branch"), Parametro("titulo"),
                execucao, Parametro("corpo"), cancellationToken);
        else if (ReferenceEquals(acao, CatalogoDeAcoes.ComentarRevisao))
            fatos = await FatosDoComentarioAsync(alias, Inteiro("pull_request"), Parametro("corpo"), cancellationToken);
        else if (ReferenceEquals(acao, CatalogoDeAcoes.EncaminharParaRevisao))
            fatos = await FatosDoEncaminhamentoAsync(alias, Inteiro("issue"), Inteiro("pull_request"), execucao,
                PayloadDaAcao.Parametro(aprovacao.Payload, "head"), Parametro("comentario"), cancellationToken);
        else if (ReferenceEquals(acao, CatalogoDeAcoes.DispararCi))
            fatos = await FatosDoDisparoAsync(alias, Inteiro("pull_request"), execucao, aprovacao.Id, cancellationToken);
        else if (ReferenceEquals(acao, CatalogoDeAcoes.AtualizarBranch))
        {
            var (repositorio, parametros, provados) = await FatosDaAtualizacaoAsync(alias, Inteiro("issue"), Inteiro("pull_request"),
                Parametro("branch"), execucao, cancellationToken);
            (fatos, merges) = ((repositorio, parametros), provados);
        }
        else throw new InvalidOperationException("Ação fora das mutações de código.");

        var payload = PayloadDaAcao.Montar(acao, execucao.Id, aprovacao.IdEtapa, fatos.Repositorio.Alias, Capacidades(acao),
            SolicitanteDaAcao.Dono(aprovacao.CanalDoDono, aprovacao.IdDoDono), fatos.Parametros);
        return (payload, fatos.Repositorio, merges);
    }

    // ---- apoio ----

    private const string MarcaDaRevisaoAutomatica = "\n\nRevisão automática: ";

    // Quem revisou o que foi entregue (#518, AD-173), lido do ledger: o agente e o provider da última revisão concluída desta execução, e
    // se foi a reserva. O pedido gravado antes desta versão não tem a linha: na remontagem, ele continua sem ela, com o mesmo hash.
    private async Task<string> RevisaoAutomaticaAsync(Execucao execucao, string? textoDoPedido, CancellationToken cancellationToken)
    {
        if (etapas is null || participantes is null ||
            textoDoPedido is not null && !textoDoPedido.Contains(MarcaDaRevisaoAutomatica, StringComparison.Ordinal)) return "";
        var revisao = (await etapas.ListarDaExecucaoAsync(execucao.Id, cancellationToken))
            .Where(e => e is { Passo: Domain.Grupos.TipoDePassoDoRoteiro.Revisar, Estado: EstadoDaEtapa.Concluida, Agente: not null })
            .MaxBy(e => e.Numero);
        if (revisao is null) return "";
        var agente = (await participantes.ListarDaExecucaoAsync(execucao.Id, cancellationToken)).SingleOrDefault(p => p.Papel == revisao.Papel);
        var reserva = eventos is not null && (await eventos.ConsultarDoTipoAsync([execucao.Id], TipoDeEventoDeOrquestracao.RevisorTrocado,
            cancellationToken)).Any(e => e.IdEtapa == revisao.Id);
        return $"{MarcaDaRevisaoAutomatica}provider {revisao.Agente}, agente {agente?.HandleDoAgente ?? revisao.Papel}" +
               $"{(reserva ? " (revisor reserva, por falta de cota do preferido)" : "")}, rodada {revisao.Rodada}, em sessão própria, " +
               "confinada e somente leitura.";
    }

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

    // A Issue aberta, ainda em trabalho do D.A.N.T.E.: reivindicada ou já encaminhada para revisão (a PR pode ser corrigida
    // nos dois). Qualquer outro status, ou mais de um, recusa.
    private async Task IssueEmTrabalhoAsync(RepositorioDeCodigo repositorio, int issue, CancellationToken cancellationToken)
    {
        var lida = await provedor.ObterIssueAsync(repositorio, CodigoValidator.ExigirNumero(issue, nameof(issue)),
            cancellationToken);
        if (!repositorio.Corresponde(lida.Repositorio) || lida.Repositorio.IdNoProvedor != repositorio.IdNoProvedor ||
            lida.Numero != issue)
            throw new InvalidOperationException("O provedor devolveu outra Issue; nada foi pedido.");
        if (lida.EhPullRequest || lida.Estado != EstadoDoItemDeCodigo.Aberto)
            throw new InvalidOperationException($"A Issue #{issue} não está aberta; nada foi pedido.");
        var status = lida.Labels.Where(l => l.StartsWith(PoliticaDaEsteira.PrefixoDeStatus, StringComparison.Ordinal)).ToArray();
        if (status is not [TransicoesDeStatus.EmAndamento or TransicoesDeStatus.EmRevisao])
            throw new InvalidOperationException($"A Issue #{issue} não está em {TransicoesDeStatus.EmAndamento} nem em " +
                $"{TransicoesDeStatus.EmRevisao}; nada foi pedido.");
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
