using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Dante.Application.IntegracaoDeCi;
using Dante.Application.IntegracaoDeCodigo;
using Dante.Infrastructure.Contextos;
using Dante.Infrastructure.IntegracaoDeCi;

namespace Dante.Infrastructure.IntegracaoDeCodigo;

// Escrita no GitHub (#350) pela porta IMutacoesDeCodigo, autenticada como a mesma GitHub App dedicada da leitura (AD-80),
// mas com um token por mutação: exatamente as permissões da operação, só deste repositório, fora do cache e revogado ao
// fim. Ordem fixa, sem rede até o passo 3:
// 1. a conferência no ledger (IConferenciaDeMutacaoAutorizada): sem ela, ou se não confere, nada acontece;
// 2. conexão configurada, que libera o alias e esta operação de escrita, e o cadastro com o mesmo nome no GitHub;
// 3. o token dedicado, e então a releitura do estado, a decisão e a escrita.
//
// Rotas fechadas (RotaDeEscrita): cada escrita é um método e um caminho montados de valores conferidos (números, nome de
// label exato, nada livre). Escrita nunca é repetida: a resposta não conclusiva (tempo limite, rede, 5xx, corpo
// ilegível) é seguida da releitura, e o desfecho é o estado relido. Leituras repetem como as da AD-76.
internal sealed class MutacoesDeCodigoGitHub(
    ConexoesDeCodigoAutorizadas conexoes,
    RepositoryRegistry cadastro,
    ClienteDaApiDoGitHub api,
    HttpClient http,
    TokensDeInstalacaoDoGitHubApp tokens,
    PublicacaoDeBranchesGit publicacao,
    IConferenciaDeMutacaoAutorizada? conferencia,
    TimeSpan? tempoLimiteDaEscrita = null,
    Func<TimeSpan, CancellationToken, Task>? esperar = null) : IMutacoesDeCodigo
{
    internal const int PaginasDeComentarios = 10;
    private const int TamanhoMaximoDoJson = 4 * 1024 * 1024;
    // A API do GitHub pode demorar alguns segundos para mostrar o que acabou de aceitar (#454, AD-144): só a leitura se repete.
    internal static readonly TimeSpan[] EsperasDaReleitura = [TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(6)];
    private readonly Func<TimeSpan, CancellationToken, Task> esperar = esperar ?? Task.Delay;
    private readonly TimeSpan tempoLimiteDaEscrita = tempoLimiteDaEscrita ?? TimeSpan.FromSeconds(20);

    // As permissões exatas de cada operação (metadata: read é a mínima de toda instalação).
    internal static IReadOnlyDictionary<string, string> Permissoes(OperacaoDeEscritaDeCodigo operacao) => operacao switch
    {
        OperacaoDeEscritaDeCodigo.ReivindicarIssue => new Dictionary<string, string> { ["issues"] = "write", ["metadata"] = "read" },
        OperacaoDeEscritaDeCodigo.PublicarBranch => new Dictionary<string, string> { ["contents"] = "write", ["metadata"] = "read" },
        OperacaoDeEscritaDeCodigo.AbrirPullRequest => new Dictionary<string, string>
            { ["contents"] = "read", ["metadata"] = "read", ["pull_requests"] = "write" },
        OperacaoDeEscritaDeCodigo.ComentarRevisao => new Dictionary<string, string> { ["metadata"] = "read", ["pull_requests"] = "write" },
        // Labels e comentário na Issue; a PR só é relida.
        OperacaoDeEscritaDeCodigo.EncaminharParaRevisao => new Dictionary<string, string>
            { ["issues"] = "write", ["metadata"] = "read", ["pull_requests"] = "read" },
        _ => throw new ArgumentOutOfRangeException(nameof(operacao))
    };

    public async Task<DesfechoDaMutacaoDeCodigo> ExecutarAsync(ComandoDeMutacaoDeCodigo comando,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(comando);
        if (conferencia is null)
            return new DesfechoDaMutacaoDeCodigo.Recusada(MotivoDaFalhaDeCodigo.NaoConfigurado,
                "Sem o ledger de aprovações, nenhuma mutação é conferida; nada foi escrito.");
        if (await conferencia.ConferirAsync(comando, cancellationToken) is { } motivo)
            return new DesfechoDaMutacaoDeCodigo.Recusada(MotivoDaFalhaDeCodigo.NaoAutorizado, motivo);

        Acesso acesso;
        try
        {
            acesso = await AutorizarAsync(comando, cancellationToken);
        }
        catch (FalhaNoProvedorDeCodigoException ex)
        {
            return new DesfechoDaMutacaoDeCodigo.Recusada(ex.Motivo, ex.Message);
        }

        try
        {
            return comando switch
            {
                ReivindicacaoDeIssue claim => await ReivindicarAsync(acesso, claim, cancellationToken),
                PublicacaoDeBranch push => await PublicarAsync(acesso, push, cancellationToken),
                AberturaDePullRequest pr => await AbrirPullRequestAsync(acesso, pr, cancellationToken),
                ComentarioDeRevisao revisao => await ComentarRevisaoAsync(acesso, revisao, cancellationToken),
                EncaminhamentoParaRevisao encaminhamento => await EncaminharAsync(acesso, encaminhamento, cancellationToken),
                _ => new DesfechoDaMutacaoDeCodigo.Recusada(null, "Operação de escrita desconhecida.")
            };
        }
        finally
        {
            await tokens.RevogarAsync(acesso.Token);
        }
    }

    public async Task<string?> ObservarAsync(ComandoDeMutacaoDeCodigo comando, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(comando);
        try
        {
            var acesso = await AcessoDeLeituraAsync(comando.Repositorio, cancellationToken);
            return comando switch
            {
                ReivindicacaoDeIssue claim => await DescreverTrocaAsync(acesso, Troca(claim), cancellationToken),
                EncaminhamentoParaRevisao encaminhamento => await DescreverTrocaAsync(acesso, Troca(encaminhamento),
                    cancellationToken),
                PublicacaoDeBranch push => $"Branch remota {push.Branch}: " +
                    (await ShaRemotoAsync(acesso, push.Branch, cancellationToken) ?? "ausente") + ".",
                AberturaDePullRequest pr => await DescreverPullRequestsAsync(acesso, pr, cancellationToken),
                ComentarioDeRevisao revisao => (await ComentarioExistenteAsync(acesso, revisao.PullRequest,
                    revisao.Autorizacao.Marcador, cancellationToken)) switch
                {
                    true => $"Comentário de revisão presente na PR #{revisao.PullRequest}.",
                    false => $"Comentário de revisão ausente na PR #{revisao.PullRequest}.",
                    null => $"Comentários da PR #{revisao.PullRequest} acima do limite de leitura."
                },
                _ => null
            };
        }
        catch (Exception ex) when (ex is FalhaNoProvedorDeCodigoException or InvalidOperationException)
        {
            return null;
        }
    }

    public async Task<bool?> EfeitoConfirmadoAsync(ComandoDeMutacaoDeCodigo comando, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(comando);
        if (comando is not PublicacaoDeBranch push) return false;
        try
        {
            var acesso = await AcessoDeLeituraAsync(comando.Repositorio, cancellationToken);
            return await ShaRemotoAsync(acesso, push.Branch, cancellationToken) == push.Commit;
        }
        catch (Exception ex) when (ex is FalhaNoProvedorDeCodigoException or InvalidOperationException)
        {
            return null;
        }
    }

    // Só leitura: o token de leitura da AD-80, nunca um de escrita.
    private async Task<Acesso> AcessoDeLeituraAsync(RepositorioDeCodigo repositorio, CancellationToken cancellationToken)
    {
        var conexao = conexoes.ExigirAutorizada(repositorio);
        ConferirCadastro(repositorio);
        var token = await tokens.ObterAsync(conexao, () => conexoes.LerChavePrivada(conexao), repositorio, cancellationToken);
        return new Acesso(conexao, repositorio, token, Caminho(repositorio));
    }

    // Releitura depois de uma escrita que o GitHub aceitou: enquanto o efeito não aparece, lê de novo, com espera e limite.
    private async Task<T?> RelerAsync<T>(Func<Task<T?>> ler, bool aceita, CancellationToken cancellationToken) where T : class
    {
        var lido = await ler();
        foreach (var espera in aceita ? EsperasDaReleitura : [])
        {
            if (lido is not null) break;
            await esperar(espera, cancellationToken);
            lido = await ler();
        }
        return lido;
    }

    // ---- troca de status: claim (#350) e encaminhamento para revisão (#352) ----

    // A troca de status de uma Issue (número + ID) com o comentário do D.A.N.T.E. Nome entra nas mensagens ("claim",
    // "encaminhamento"); OutraVia é a recusa quando a Issue já está no destino sem o comentário desta aprovação.
    private sealed record TrocaDeStatus(int Numero, long IdDaIssue, string Remover, string Adicionar, string Comentario,
        AutorizacaoDeMutacao Autorizacao, string Nome, string OutraVia);

    private static TrocaDeStatus Troca(ReivindicacaoDeIssue claim) => new(claim.Numero, claim.IdDaIssue, claim.Remover,
        claim.Adicionar, claim.Comentario, claim.Autorizacao, "claim",
        $"A Issue #{claim.Numero} já está em andamento por outra via; nada foi escrito.");

    private static TrocaDeStatus Troca(EncaminhamentoParaRevisao encaminhamento) => new(encaminhamento.Issue,
        encaminhamento.IdDaIssue, encaminhamento.Remover, encaminhamento.Adicionar, encaminhamento.Comentario,
        encaminhamento.Autorizacao, "encaminhamento",
        $"A Issue #{encaminhamento.Issue} já está em revisão por outra via; nada foi escrito.");

    private Task<DesfechoDaMutacaoDeCodigo> ReivindicarAsync(Acesso acesso, ReivindicacaoDeIssue claim,
        CancellationToken cancellationToken) => TrocarStatusAsync(acesso, Troca(claim), cancellationToken);

    // A PR relida agora (mesmo ID, aberta, do repositório, mesmo head) antes de qualquer escrita; depois, a mesma troca
    // de status do claim, com as mesmas garantias (acrescenta antes de remover, releitura, comentário uma vez).
    private async Task<DesfechoDaMutacaoDeCodigo> EncaminharAsync(Acesso acesso, EncaminhamentoParaRevisao encaminhamento,
        CancellationToken cancellationToken)
    {
        try
        {
            var dados = await LerAsync(acesso, $"{acesso.Caminho}/pulls/{encaminhamento.PullRequest}", cancellationToken) ??
                throw new FalhaNoProvedorDeCodigoException(MotivoDaFalhaDeCodigo.NaoEncontrado, "A PR não existe mais neste repositório.");
            var pr = MapeamentoDeCodigoDoGitHub.PullRequest(acesso.Repositorio, encaminhamento.PullRequest, dados);
            if (pr.IdNoProvedor != encaminhamento.IdDoPullRequest)
                return Recusada("A PR relida não é a do pedido (ID); nada foi escrito.");
            if (pr.Estado != EstadoDoPullRequestDeCodigo.Aberto || pr.DeFork)
                return Recusada($"A PR #{encaminhamento.PullRequest} não está aberta neste repositório; nada foi escrito.");
            if (pr.ShaDoHead != encaminhamento.Head)
                return Recusada($"O head da PR mudou depois do pedido (pedido {encaminhamento.Head[..12]}, agora " +
                                $"{pr.ShaDoHead[..12]}); nada foi escrito.");
        }
        catch (FalhaNoProvedorDeCodigoException ex)
        {
            return new DesfechoDaMutacaoDeCodigo.Recusada(ex.Motivo, ex.Message);
        }
        return await TrocarStatusAsync(acesso, Troca(encaminhamento), cancellationToken);
    }

    private async Task<DesfechoDaMutacaoDeCodigo> TrocarStatusAsync(Acesso acesso, TrocaDeStatus claim,
        CancellationToken cancellationToken)
    {
        IssueDeCodigoDto antes;
        try
        {
            antes = await IssueAsync(acesso, claim, cancellationToken);
        }
        catch (FalhaNoProvedorDeCodigoException ex)
        {
            return new DesfechoDaMutacaoDeCodigo.Recusada(ex.Motivo, ex.Message);
        }
        if (antes.EhPullRequest || antes.Estado != EstadoDoItemDeCodigo.Aberto)
            return Recusada($"A Issue #{claim.Numero} não está aberta; nada foi escrito.");

        if (NoDestino(antes.Labels, claim))
        {
            // Já em andamento: é o efeito desta aprovação só se o comentário dela (da própria App) está lá; senão outra
            // via reivindicou a Issue entre a conferência e agora, e o D.A.N.T.E. não assina um claim que não fez.
            bool? nosso;
            try
            {
                nosso = await ComentarioExistenteAsync(acesso, claim.Numero, claim.Autorizacao.Marcador, cancellationToken);
            }
            catch (FalhaNoProvedorDeCodigoException ex)
            {
                return new DesfechoDaMutacaoDeCodigo.Recusada(ex.Motivo, ex.Message);
            }
            return nosso is true
                ? new DesfechoDaMutacaoDeCodigo.JaAplicada(claim.Nome == "claim"
                    ? $"Issue #{claim.Numero} já reivindicada por esta aprovação."
                    : $"Issue #{claim.Numero} já em {claim.Adicionar} por esta aprovação.")
                : Recusada(claim.OutraVia);
        }
        if (Status(antes.Labels) is not [var atual] || atual != claim.Remover)
            return Recusada($"As labels de status da Issue #{claim.Numero} mudaram ({string.Join(", ", Status(antes.Labels))}); " +
                            "nada foi escrito.");

        // Primeiro acrescenta, depois remove: no meio, a Issue tem dois status e nenhuma seleção a escolhe.
        var adicao = await EscreverAsync(acesso, RotaDeEscrita.AdicionarLabels(claim.Numero),
            new Dictionary<string, object> { ["labels"] = new[] { claim.Adicionar } }, cancellationToken);
        if (adicao.Definitiva && !adicao.Sucesso)
            return new DesfechoDaMutacaoDeCodigo.Recusada(adicao.Motivo,
                $"O GitHub recusou a label de {claim.Nome} ({adicao.Mensagem}); nada foi escrito.");
        if (!adicao.Sucesso)
        {
            // Sem resposta: a remoção só segue se a releitura mostra a label nova (nunca uma Issue sem status).
            IssueDeCodigoDto relida;
            try
            {
                relida = await IssueAsync(acesso, claim, cancellationToken);
            }
            catch (FalhaNoProvedorDeCodigoException)
            {
                return new DesfechoDaMutacaoDeCodigo.Incerta($"A label de {claim.Nome} foi enviada sem resposta, e a Issue não pôde ser relida.", null);
            }
            if (!relida.Labels.Contains(claim.Adicionar))
                return Status(relida.Labels) is [var igual] && igual == claim.Remover
                    ? Recusada($"O {claim.Nome} não teve efeito, conferido na releitura ({adicao.Mensagem}).")
                    : new DesfechoDaMutacaoDeCodigo.Incerta($"As labels mudaram durante o {claim.Nome}.",
                        $"Labels de status da Issue #{claim.Numero}: {string.Join(", ", Status(relida.Labels))}.");
        }
        var remocao = await EscreverAsync(acesso, RotaDeEscrita.RemoverLabel(claim.Numero, claim.Remover), null,
            cancellationToken);

        IssueDeCodigoDto depois;
        try
        {
            depois = await IssueAsync(acesso, claim, cancellationToken);
        }
        catch (FalhaNoProvedorDeCodigoException)
        {
            return new DesfechoDaMutacaoDeCodigo.Incerta($"O {claim.Nome} foi enviado, mas a Issue não pôde ser relida.", null);
        }
        if (!NoDestino(depois.Labels, claim))
        {
            var observado = $"Labels de status da Issue #{claim.Numero}: {string.Join(", ", Status(depois.Labels))}.";
            return Status(depois.Labels) is [var igual] && igual == claim.Remover && !adicao.Sucesso && !remocao.Sucesso
                ? Recusada($"O {claim.Nome} não teve efeito, conferido na releitura ({adicao.Mensagem}).")
                : new DesfechoDaMutacaoDeCodigo.Incerta($"O {claim.Nome} ficou pela metade e não é repetido.", observado);
        }

        // O comentário é a trilha da troca no GitHub; as labels são a troca. Sem ele, a troca continua feita e o motivo é
        // relatado no resultado.
        var comentario = await ComentarUmaVezAsync(acesso, claim.Numero, claim.Comentario, claim.Autorizacao, cancellationToken);
        return new DesfechoDaMutacaoDeCodigo.Aplicada($"Issue #{claim.Numero}: {claim.Remover} → {claim.Adicionar}; " +
                                                      comentario.Detalhe + ".");
    }

    private static bool NoDestino(IReadOnlyList<string> labels, TrocaDeStatus claim) =>
        Status(labels) is [var unico] && unico == claim.Adicionar;

    private static string[] Status(IReadOnlyList<string> labels) =>
        labels.Where(l => l.StartsWith(PoliticaDaEsteira.PrefixoDeStatus, StringComparison.Ordinal)).Order(StringComparer.Ordinal).ToArray();

    private async Task<IssueDeCodigoDto> IssueAsync(Acesso acesso, TrocaDeStatus claim, CancellationToken cancellationToken)
    {
        var dados = await LerAsync(acesso, $"{acesso.Caminho}/issues/{claim.Numero}", cancellationToken) ??
            throw new FalhaNoProvedorDeCodigoException(MotivoDaFalhaDeCodigo.NaoEncontrado, "A Issue não existe mais neste repositório.");
        var issue = MapeamentoDeCodigoDoGitHub.Issue(acesso.Repositorio, dados);
        return issue.Numero == claim.Numero && issue.IdNoProvedor == claim.IdDaIssue
            ? issue
            : throw MapeamentoDeCodigoDoGitHub.Inconsistente("A Issue relida não é a do pedido (número ou ID); nada foi escrito.");
    }

    private async Task<string> DescreverTrocaAsync(Acesso acesso, TrocaDeStatus claim, CancellationToken cancellationToken)
    {
        var issue = await IssueAsync(acesso, claim, cancellationToken);
        var comentario = await ComentarioExistenteAsync(acesso, claim.Numero, claim.Autorizacao.Marcador, cancellationToken);
        return $"Issue #{claim.Numero}: status {string.Join(", ", Status(issue.Labels))}; comentário de {claim.Nome} " +
               (comentario switch { true => "presente", false => "ausente", null => "não conferido (limite)" }) + ".";
    }

    // ---- publicação ----

    private async Task<DesfechoDaMutacaoDeCodigo> PublicarAsync(Acesso acesso, PublicacaoDeBranch push,
        CancellationToken cancellationToken)
    {
        string? remoto;
        try
        {
            remoto = await ShaRemotoAsync(acesso, push.Branch, cancellationToken);
        }
        catch (FalhaNoProvedorDeCodigoException ex)
        {
            return new DesfechoDaMutacaoDeCodigo.Recusada(ex.Motivo, ex.Message);
        }
        if (remoto == push.Commit)
            return new DesfechoDaMutacaoDeCodigo.JaAplicada($"Branch {push.Branch} já está em {push.Commit[..12]}.");
        if (remoto is not null)
            return Recusada($"A branch {push.Branch} já existe no GitHub em {remoto[..12]}; nada foi enviado (sem --force).");

        // A inspeção de agora, imediatamente antes do push: o mesmo commit, a mesma base e a mesma contenção do pedido.
        InspecaoDePublicacaoDto inspecao;
        try
        {
            inspecao = await publicacao.InspecionarAsync(acesso.Repositorio, push.Branch, push.Base, cancellationToken);
        }
        catch (InvalidOperationException ex)
        {
            return Recusada($"A branch local não pôde ser inspecionada ({ex.Message}); nada foi enviado.");
        }
        if (inspecao.Violacao is { } violacao) return Recusada($"Publicação recusada: {violacao}. Nada foi enviado.");
        if (inspecao.Commit != push.Commit || inspecao.Commits != push.Commits || inspecao.Arquivos != push.Arquivos)
            return Recusada($"A branch local mudou depois da aprovação (agora {inspecao.Commit[..12]}); nada foi enviado.");

        ResultadoDoPush resultado;
        try
        {
            resultado = await publicacao.EmpurrarAsync(acesso.Repositorio, push.Branch, push.Commit, acesso.Token,
                cancellationToken);
        }
        catch (InvalidOperationException ex)
        {
            return Recusada($"O push não pôde ser iniciado ({ex.Message}); nada foi enviado.");
        }

        string? depois;
        try
        {
            depois = await RelerAsync(() => ShaRemotoAsync(acesso, push.Branch, cancellationToken),
                resultado.Situacao == SituacaoDoPush.Enviado, cancellationToken);
        }
        catch (FalhaNoProvedorDeCodigoException)
        {
            return new DesfechoDaMutacaoDeCodigo.Incerta("O push foi tentado, mas a branch remota não pôde ser relida.",
                $"Push: {resultado.Situacao}.");
        }
        if (depois == push.Commit)
            return resultado.Situacao == SituacaoDoPush.JaAtualizado
                ? new DesfechoDaMutacaoDeCodigo.JaAplicada($"Branch {push.Branch} já estava em {push.Commit[..12]}.")
                : new DesfechoDaMutacaoDeCodigo.Aplicada($"Branch {push.Branch} publicada em {push.Commit[..12]}, sem --force.");
        if (depois is null && resultado.Situacao != SituacaoDoPush.Enviado)
            return Recusada($"O push não teve efeito, conferido na releitura ({resultado.Detalhe ?? resultado.Situacao.ToString()}).");
        // Rejeitado sem --force: outra escrita criou a branch antes; a nossa não teve efeito.
        if (resultado.Situacao == SituacaoDoPush.Rejeitado)
            return Recusada($"O GitHub rejeitou o push sem --force; a branch {push.Branch} está em {depois?[..12] ?? "ausente"} " +
                            $"({resultado.Detalhe}).");
        return new DesfechoDaMutacaoDeCodigo.Incerta("A branch remota não ficou no commit aprovado.",
            $"Branch remota {push.Branch}: {depois ?? "ausente"}; push: {resultado.Situacao}.");
    }

    private async Task<string?> ShaRemotoAsync(Acesso acesso, string branch, CancellationToken cancellationToken)
    {
        var dados = await LerAsync(acesso, $"{acesso.Caminho}/git/ref/heads/{ProvedorDeCodigoGitHub.Segmentos(branch)}",
            cancellationToken);
        if (dados is not { } referencia) return null;
        var sha = MapeamentoDeCodigoDoGitHub.ShaDaBranch(branch, referencia);
        return System.Text.RegularExpressions.Regex.IsMatch(sha, "^([0-9a-f]{40}|[0-9a-f]{64})$")
            ? sha
            : throw MapeamentoDeCodigoDoGitHub.Inconsistente("O GitHub devolveu um SHA de branch inválido.");
    }

    // ---- pull request ----

    private async Task<DesfechoDaMutacaoDeCodigo> AbrirPullRequestAsync(Acesso acesso, AberturaDePullRequest pr,
        CancellationToken cancellationToken)
    {
        try
        {
            if (await PullRequestDaBranchAsync(acesso, pr, cancellationToken) is { } existente)
                return existente.Estado == EstadoDoPullRequestDeCodigo.Aberto && existente.ShaDoHead == pr.Commit
                    ? new DesfechoDaMutacaoDeCodigo.JaAplicada($"PR #{existente.Numero} já aberta de {pr.Branch}.")
                    : Recusada($"Já existe a PR #{existente.Numero} da branch {pr.Branch} ({existente.Estado}, head " +
                               $"{existente.ShaDoHead[..12]}); nada foi criado.");
            var head = await ShaRemotoAsync(acesso, pr.Branch, cancellationToken);
            if (head != pr.Commit)
                return Recusada($"A branch {pr.Branch} não está no commit aprovado (agora {head?[..12] ?? "ausente"}); nada foi criado.");
        }
        catch (FalhaNoProvedorDeCodigoException ex)
        {
            return new DesfechoDaMutacaoDeCodigo.Recusada(ex.Motivo, ex.Message);
        }

        var criacao = await EscreverAsync(acesso, RotaDeEscrita.CriarPullRequest(), new Dictionary<string, object>
        {
            ["title"] = pr.Titulo,
            ["head"] = pr.Branch,
            ["base"] = pr.BranchDaBase,
            ["body"] = pr.Corpo + "\n\n" + pr.Autorizacao.Marcador,
            ["draft"] = false,
            ["maintainer_can_modify"] = false
        }, cancellationToken);

        PullRequestDeCodigoDto? criada;
        try
        {
            criada = await RelerAsync(() => PullRequestDaBranchAsync(acesso, pr, cancellationToken), criacao.Sucesso, cancellationToken);
        }
        catch (FalhaNoProvedorDeCodigoException)
        {
            return new DesfechoDaMutacaoDeCodigo.Incerta("A PR foi pedida, mas as PRs da branch não puderam ser relidas.",
                criacao.Sucesso ? "O GitHub respondeu à criação." : null);
        }
        if (criada is { Estado: EstadoDoPullRequestDeCodigo.Aberto } && criada.ShaDoHead == pr.Commit)
            return new DesfechoDaMutacaoDeCodigo.Aplicada($"PR #{criada.Numero} aberta de {pr.Branch} para {pr.BranchDaBase}, sem merge.");
        if (criada is null && !criacao.Sucesso)
            return new DesfechoDaMutacaoDeCodigo.Recusada(criacao.Motivo,
                $"A PR não foi criada, conferido na releitura ({criacao.Mensagem}).");
        return new DesfechoDaMutacaoDeCodigo.Incerta("A PR da branch não ficou como a aprovada.",
            criada is null ? "Nenhuma PR da branch." : $"PR #{criada.Numero} ({criada.Estado}, head {criada.ShaDoHead[..12]}).");
    }

    // A PR da branch de origem no próprio repositório para a base pedida, se houver. Mais de uma é incoerente.
    private async Task<PullRequestDeCodigoDto?> PullRequestDaBranchAsync(Acesso acesso, AberturaDePullRequest pr,
        CancellationToken cancellationToken)
    {
        var dono = acesso.Repositorio.NomeCompleto.Split('/')[0];
        var lista = await LerAsync(acesso, $"{acesso.Caminho}/pulls?state=all&head=" +
            Uri.EscapeDataString($"{dono}:{pr.Branch}") + "&per_page=100", cancellationToken);
        if (lista is not { ValueKind: JsonValueKind.Array } itens)
            throw MapeamentoDeCodigoDoGitHub.Inconsistente("Resposta do GitHub sem a lista de PRs.");
        var daBranch = itens.EnumerateArray()
            .Select(i => MapeamentoDeCodigoDoGitHub.PullRequest(acesso.Repositorio, MapeamentoDeCodigoDoGitHub.Numero(i), i))
            .Where(p => !p.DeFork && p.BranchDoHead == pr.Branch && p.BranchDaBase == pr.BranchDaBase).ToArray();
        return daBranch.Length <= 1
            ? daBranch.SingleOrDefault()
            : throw MapeamentoDeCodigoDoGitHub.Inconsistente("Há mais de uma PR da branch; nada foi criado.");
    }

    private async Task<string> DescreverPullRequestsAsync(Acesso acesso, AberturaDePullRequest pr, CancellationToken cancellationToken) =>
        await PullRequestDaBranchAsync(acesso, pr, cancellationToken) is { } existente
            ? $"PR #{existente.Numero} da branch {pr.Branch}: {existente.Estado}, head {existente.ShaDoHead[..12]}."
            : $"Nenhuma PR da branch {pr.Branch}.";

    // ---- comentário de revisão ----

    private async Task<DesfechoDaMutacaoDeCodigo> ComentarRevisaoAsync(Acesso acesso, ComentarioDeRevisao revisao,
        CancellationToken cancellationToken)
    {
        try
        {
            var dados = await LerAsync(acesso, $"{acesso.Caminho}/pulls/{revisao.PullRequest}", cancellationToken) ??
                throw new FalhaNoProvedorDeCodigoException(MotivoDaFalhaDeCodigo.NaoEncontrado, "A PR não existe mais neste repositório.");
            var pr = MapeamentoDeCodigoDoGitHub.PullRequest(acesso.Repositorio, revisao.PullRequest, dados);
            if (pr.IdNoProvedor != revisao.IdDoPullRequest)
                return Recusada("A PR relida não é a do pedido (ID); nada foi escrito.");
            if (pr.Estado != EstadoDoPullRequestDeCodigo.Aberto || pr.DeFork)
                return Recusada($"A PR #{revisao.PullRequest} não está aberta neste repositório; nada foi escrito.");
            if (pr.ShaDoHead != revisao.Head)
                return Recusada($"O head da PR mudou depois da revisão (revisado {revisao.Head[..12]}, agora " +
                                $"{pr.ShaDoHead[..12]}); nada foi escrito.");
        }
        catch (FalhaNoProvedorDeCodigoException ex)
        {
            return new DesfechoDaMutacaoDeCodigo.Recusada(ex.Motivo, ex.Message);
        }

        var comentario = await ComentarUmaVezAsync(acesso, revisao.PullRequest, revisao.Corpo, revisao.Autorizacao,
            cancellationToken);
        return comentario switch
        {
            { JaExistia: true } => new DesfechoDaMutacaoDeCodigo.JaAplicada(comentario.Detalhe),
            { Publicado: true } => new DesfechoDaMutacaoDeCodigo.Aplicada(comentario.Detalhe),
            { Incerto: true } => new DesfechoDaMutacaoDeCodigo.Incerta(comentario.Detalhe, null),
            _ => Recusada(comentario.Detalhe)
        };
    }

    // ---- comentário com idempotência ----

    private sealed record ResultadoDoComentario(bool Publicado, bool JaExistia, bool Incerto, string Detalhe);

    // Publica o corpo com o marcador da aprovação, uma vez: se um comentário da própria App já tem o marcador, é o efeito
    // desta aprovação. Comentários além do limite de leitura impedem conferir, e nada é publicado.
    private async Task<ResultadoDoComentario> ComentarUmaVezAsync(Acesso acesso, int numero, string corpo,
        AutorizacaoDeMutacao autorizacao, CancellationToken cancellationToken)
    {
        bool? existente;
        try
        {
            existente = await ComentarioExistenteAsync(acesso, numero, autorizacao.Marcador, cancellationToken);
        }
        catch (FalhaNoProvedorDeCodigoException ex)
        {
            return new(false, false, false, $"comentário não publicado ({ex.Message})");
        }
        if (existente is true) return new(false, true, false, "comentário já publicado");
        if (existente is null) return new(false, false, false, "comentário não publicado (comentários acima do limite de leitura)");

        var escrita = await EscreverAsync(acesso, RotaDeEscrita.Comentar(numero),
            new Dictionary<string, object> { ["body"] = corpo + "\n\n" + autorizacao.Marcador }, cancellationToken);
        if (escrita.Sucesso) return new(true, false, false, "comentário publicado");
        if (escrita.Definitiva) return new(false, false, false, $"comentário não publicado ({escrita.Mensagem})");
        try
        {
            return await ComentarioExistenteAsync(acesso, numero, autorizacao.Marcador, cancellationToken) is true
                ? new(true, false, false, "comentário publicado (conferido na releitura)")
                : new(false, false, false, $"comentário não publicado, conferido na releitura ({escrita.Mensagem})");
        }
        catch (FalhaNoProvedorDeCodigoException)
        {
            return new(false, false, true, "comentário enviado sem confirmação, e os comentários não puderam ser relidos");
        }
    }

    // Verdadeiro se um comentário da própria App tem o marcador; nulo se os comentários passam do limite de leitura.
    private async Task<bool?> ComentarioExistenteAsync(Acesso acesso, int numero, string marcador,
        CancellationToken cancellationToken)
    {
        for (var pagina = 1; pagina <= PaginasDeComentarios; pagina++)
        {
            var dados = await LerAsync(acesso,
                $"{acesso.Caminho}/issues/{numero}/comments?per_page=100&page={pagina.ToString(CultureInfo.InvariantCulture)}",
                cancellationToken);
            if (dados is not { ValueKind: JsonValueKind.Array } comentarios)
                throw MapeamentoDeCodigoDoGitHub.Inconsistente("Resposta do GitHub sem a lista de comentários.");
            foreach (var item in comentarios.EnumerateArray())
            {
                var (corpo, app) = MapeamentoDeCodigoDoGitHub.Comentario(item);
                if (app == acesso.Conexao.AppId && corpo.Contains(marcador, StringComparison.Ordinal)) return true;
            }
            if (comentarios.GetArrayLength() < 100) return false;
        }
        return null;
    }

    // ---- transporte ----

    private async Task<Acesso> AutorizarAsync(ComandoDeMutacaoDeCodigo comando, CancellationToken cancellationToken)
    {
        var conexao = conexoes.ExigirEscrita(comando.Repositorio, comando.Operacao);
        ConferirCadastro(comando.Repositorio);
        var token = await tokens.EmitirParaEscritaAsync(conexao, () => conexoes.LerChavePrivada(conexao), comando.Repositorio,
            Permissoes(comando.Operacao), cancellationToken);
        return new Acesso(conexao, comando.Repositorio, token, Caminho(comando.Repositorio));
    }

    private void ConferirCadastro(RepositorioDeCodigo repositorio)
    {
        if (cadastro.Get(repositorio.Alias)?.GitHub is not { } cadastrado
            || !string.Equals(cadastrado, repositorio.NomeCompleto, StringComparison.OrdinalIgnoreCase))
            throw new FalhaNoProvedorDeCodigoException(MotivoDaFalhaDeCodigo.NaoAutorizado,
                "O repositório não está cadastrado no D.A.N.T.E. com este nome no GitHub.");
    }

    private static string Caminho(RepositorioDeCodigo repositorio)
    {
        var partes = repositorio.NomeCompleto.Split('/');
        return $"repos/{Uri.EscapeDataString(partes[0])}/{Uri.EscapeDataString(partes[1])}";
    }

    // GET pelo transporte da AD-76 (com repetição). 404 é nulo; outras falhas, FalhaNoProvedorDeCodigoException.
    private async Task<JsonElement?> LerAsync(Acesso acesso, string recurso, CancellationToken cancellationToken)
    {
        try
        {
            return await api.ObterAsync<JsonElement?>(new Uri(ClienteDaApiDoGitHub.Base, recurso), acesso.Token,
                async (resposta, token) => (int)resposta.StatusCode switch
                {
                    200 => await LerJsonAsync(resposta, token),
                    404 => null,
                    401 => throw new FalhaNoProvedorDeCodigoException(MotivoDaFalhaDeCodigo.NaoAutorizado,
                        "O GitHub recusou a credencial de escrita da App."),
                    403 => throw new FalhaNoProvedorDeCodigoException(MotivoDaFalhaDeCodigo.SemPermissao,
                        "A credencial de escrita da App não tem permissão para ler isto."),
                    _ => throw MapeamentoDeCodigoDoGitHub.Inconsistente("O GitHub respondeu de forma inesperada a uma leitura.")
                }, cancellationToken);
        }
        catch (FalhaNaConsultaDeCiException ex)
        {
            throw ex.Motivo switch
            {
                MotivoDaFalhaNaConsultaDeCi.LimiteDeTaxa => new FalhaNoProvedorDeCodigoException(MotivoDaFalhaDeCodigo.LimiteDeTaxa,
                    "O GitHub limitou a taxa de consultas; tente de novo mais tarde.", ex.RepetirApos),
                MotivoDaFalhaNaConsultaDeCi.Indisponivel => new FalhaNoProvedorDeCodigoException(MotivoDaFalhaDeCodigo.Indisponivel,
                    "O GitHub está indisponível ou não respondeu dentro do tempo limite.", ex.RepetirApos),
                _ => MapeamentoDeCodigoDoGitHub.Inconsistente("O GitHub respondeu de forma inesperada.")
            };
        }
    }

    private static async Task<JsonElement?> LerJsonAsync(HttpResponseMessage resposta, CancellationToken cancellationToken)
    {
        if (resposta.Content.Headers.ContentLength > TamanhoMaximoDoJson)
            throw MapeamentoDeCodigoDoGitHub.Inconsistente("O GitHub devolveu uma resposta maior que o limite.");
        var bytes = await resposta.Content.ReadAsByteArrayAsync(cancellationToken);
        if (bytes.Length > TamanhoMaximoDoJson)
            throw MapeamentoDeCodigoDoGitHub.Inconsistente("O GitHub devolveu uma resposta maior que o limite.");
        try
        {
            using var documento = JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = 32 });
            return documento.RootElement.Clone();
        }
        catch (JsonException)
        {
            throw MapeamentoDeCodigoDoGitHub.Inconsistente("O GitHub devolveu uma resposta que não é JSON válido.");
        }
    }

    // Uma escrita, uma vez, sem seguir redirect. Definitiva: o GitHub respondeu (2xx ou 4xx); a não conclusiva (tempo
    // limite, rede, 5xx) pode ou não ter tido efeito, e quem chama relê. 404 num DELETE de label é a label já ausente.
    internal sealed record RespostaDaEscrita(bool Sucesso, bool Definitiva, MotivoDaFalhaDeCodigo? Motivo, string Mensagem);

    private async Task<RespostaDaEscrita> EscreverAsync(Acesso acesso, RotaDeEscrita rota, object? corpo,
        CancellationToken cancellationToken)
    {
        using var prazo = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        prazo.CancelAfter(tempoLimiteDaEscrita);
        using var requisicao = new HttpRequestMessage(rota.Metodo, new Uri(ClienteDaApiDoGitHub.Base, $"{acesso.Caminho}/{rota.Caminho}"));
        requisicao.Headers.UserAgent.Add(new ProductInfoHeaderValue("dante-codigo", "1"));
        requisicao.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        requisicao.Headers.Add("X-GitHub-Api-Version", ClienteDaApiDoGitHub.VersaoDaApi);
        requisicao.Headers.Authorization = new AuthenticationHeaderValue("Bearer", acesso.Token);
        if (corpo is not null)
            requisicao.Content = new StringContent(JsonSerializer.Serialize(corpo), Encoding.UTF8, "application/json");
        try
        {
            using var resposta = await http.SendAsync(requisicao, HttpCompletionOption.ResponseHeadersRead, prazo.Token);
            var codigo = (int)resposta.StatusCode;
            return codigo switch
            {
                >= 200 and < 300 => new(true, true, null, "aceita"),
                404 when rota.Metodo == HttpMethod.Delete => new(true, true, null, "já ausente"),
                401 => new(false, true, MotivoDaFalhaDeCodigo.NaoAutorizado, "credencial recusada"),
                403 or 429 when resposta.Headers.RetryAfter is not null || codigo == 429 ||
                                Cabecalho(resposta, "x-ratelimit-remaining") == "0" =>
                    new(false, true, MotivoDaFalhaDeCodigo.LimiteDeTaxa, "limite de taxa"),
                403 => new(false, true, MotivoDaFalhaDeCodigo.SemPermissao, "sem permissão"),
                404 => new(false, true, MotivoDaFalhaDeCodigo.NaoEncontrado, "não encontrado"),
                409 => new(false, true, MotivoDaFalhaDeCodigo.Inconsistente, "conflito"),
                422 => new(false, true, MotivoDaFalhaDeCodigo.Inconsistente, "recusada pela validação do GitHub"),
                >= 500 => new(false, false, MotivoDaFalhaDeCodigo.Indisponivel, "GitHub indisponível"),
                _ => new(false, false, MotivoDaFalhaDeCodigo.Inconsistente, "resposta inesperada")
            };
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new(false, false, MotivoDaFalhaDeCodigo.Indisponivel, "sem resposta no tempo limite");
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException)
        {
            return new(false, false, MotivoDaFalhaDeCodigo.Indisponivel, "falha de rede");
        }
    }

    private static string? Cabecalho(HttpResponseMessage resposta, string nome) =>
        resposta.Headers.TryGetValues(nome, out var valores) ? valores.FirstOrDefault()?.Trim() : null;

    private static DesfechoDaMutacaoDeCodigo.Recusada Recusada(string mensagem) => new(null, mensagem);

    // O token nunca aparece em ToString (log, exceção, depuração).
    private sealed record Acesso(ConexaoDeAppDoGitHub Conexao, RepositorioDeCodigo Repositorio, string Token, string Caminho)
    {
        public override string ToString() => $"Acesso {{ Repositorio = {Repositorio.NomeCompleto} }}";
    }
}

// As únicas escritas da API: método fixo e caminho montado de valores conferidos (número positivo; label exata, com
// escape). Não há construtor público com caminho livre.
internal sealed record RotaDeEscrita
{
    private RotaDeEscrita(HttpMethod metodo, string caminho)
    {
        Metodo = metodo;
        Caminho = caminho;
    }

    public HttpMethod Metodo { get; }
    public string Caminho { get; }

    public static RotaDeEscrita AdicionarLabels(int issue) => new(HttpMethod.Post, $"issues/{Numero(issue)}/labels");

    public static RotaDeEscrita RemoverLabel(int issue, string label) =>
        new(HttpMethod.Delete, $"issues/{Numero(issue)}/labels/{Uri.EscapeDataString(label)}");

    public static RotaDeEscrita Comentar(int numero) => new(HttpMethod.Post, $"issues/{Numero(numero)}/comments");

    public static RotaDeEscrita CriarPullRequest() => new(HttpMethod.Post, "pulls");

    private static string Numero(int numero) =>
        numero > 0 ? numero.ToString(CultureInfo.InvariantCulture) : throw new ArgumentOutOfRangeException(nameof(numero));
}
