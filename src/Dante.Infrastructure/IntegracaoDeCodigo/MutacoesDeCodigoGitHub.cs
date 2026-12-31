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
    Func<TimeSpan, CancellationToken, Task>? esperar = null,
    IDisparosDeCi? disparos = null) : IMutacoesDeCodigo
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
        // O push na branch da PR; a PR só é relida.
        OperacaoDeEscritaDeCodigo.AtualizarBranch => new Dictionary<string, string>
            { ["contents"] = "write", ["metadata"] = "read", ["pull_requests"] = "read" },
        // Disparar o workflow e ler as execuções dele (#417); a PR e a ponta da branch só são relidas (contents: read lê a ref, que é o
        // que o disparo resolve). O workflow nunca é editado.
        OperacaoDeEscritaDeCodigo.DispararCi => new Dictionary<string, string>
            { ["actions"] = "write", ["contents"] = "read", ["metadata"] = "read", ["pull_requests"] = "read" },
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
        if (comando is DisparoDeCiDoPullRequest disparo && ConferirDisparo(disparo) is { } semDeclaracao) return semDeclaracao;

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
                AtualizacaoDeBranch atualizacao => await AtualizarAsync(acesso, atualizacao, cancellationToken),
                DisparoDeCiDoPullRequest ci => await DispararCiAsync(acesso, ci, cancellationToken),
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
                AtualizacaoDeBranch atualizacao => $"Branch remota {atualizacao.Branch}: " +
                    (await ShaRemotoAsync(acesso, atualizacao.Branch, cancellationToken) ?? "ausente") +
                    $" (head esperado {atualizacao.Head[..12]}, commit aprovado {atualizacao.Commit[..12]}).",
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
        var (branch, commit) = comando switch
        {
            PublicacaoDeBranch push => (push.Branch, push.Commit),
            AtualizacaoDeBranch atualizacao => (atualizacao.Branch, atualizacao.Commit),
            _ => (null, null)
        };
        if (branch is null || commit is null) return false;
        try
        {
            var acesso = await AcessoDeLeituraAsync(comando.Repositorio, cancellationToken);
            return await ShaRemotoAsync(acesso, branch, cancellationToken) == commit;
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
    private Task<T?> RelerAsync<T>(Func<Task<T?>> ler, bool aceita, CancellationToken cancellationToken) where T : class =>
        RelerAsync(ler, lido => lido is not null, aceita, cancellationToken);

    // Idem, com o que conta como "o efeito apareceu" (o avanço de uma branch que já existia: enquanto ela mostra o head antigo).
    private async Task<T?> RelerAsync<T>(Func<Task<T?>> ler, Func<T?, bool> apareceu, bool aceita,
        CancellationToken cancellationToken) where T : class
    {
        var lido = await ler();
        foreach (var espera in aceita ? EsperasDaReleitura : [])
        {
            if (apareceu(lido)) break;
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
                PodeTerEfeito(resultado), cancellationToken);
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

    // ---- avanço da branch da PR (#416, AD-131) ----

    // Ordem: a PR relida (mesmo ID, aberta, deste repositório, da branch do pedido); a branch remota no head esperado (no
    // commit aprovado é o efeito desta aprovação; em qualquer outro, alguém mais escreveu nela e nada é enviado); a inspeção
    // local de agora; o push sem --force, que o remoto só aceita em avanço direto; e a releitura, que decide o desfecho.
    private async Task<DesfechoDaMutacaoDeCodigo> AtualizarAsync(Acesso acesso, AtualizacaoDeBranch atualizacao,
        CancellationToken cancellationToken)
    {
        string? remoto;
        try
        {
            var dados = await LerAsync(acesso, $"{acesso.Caminho}/pulls/{atualizacao.PullRequest}", cancellationToken) ??
                throw new FalhaNoProvedorDeCodigoException(MotivoDaFalhaDeCodigo.NaoEncontrado, "A PR não existe mais neste repositório.");
            var pr = MapeamentoDeCodigoDoGitHub.PullRequest(acesso.Repositorio, atualizacao.PullRequest, dados);
            if (pr.IdNoProvedor != atualizacao.IdDoPullRequest)
                return Recusada("A PR relida não é a do pedido (ID); nada foi enviado.");
            if (pr.Estado != EstadoDoPullRequestDeCodigo.Aberto || pr.DeFork)
                return Recusada($"A PR #{atualizacao.PullRequest} não está aberta neste repositório; nada foi enviado.");
            if (pr.BranchDoHead != atualizacao.Branch || pr.BranchDaBase != atualizacao.BranchDaBase)
                return Recusada($"A PR #{atualizacao.PullRequest} não é mais da branch {atualizacao.Branch} para " +
                                $"{atualizacao.BranchDaBase}; nada foi enviado.");
            remoto = await ShaRemotoAsync(acesso, atualizacao.Branch, cancellationToken);
            if (remoto == atualizacao.Commit)
                return new DesfechoDaMutacaoDeCodigo.JaAplicada($"Branch {atualizacao.Branch} já está em {atualizacao.Commit[..12]}.");
            if (remoto is null)
                return Recusada($"A branch {atualizacao.Branch} não existe mais no GitHub; nada foi enviado.");
            if (remoto != atualizacao.Head || pr.ShaDoHead != atualizacao.Head)
                return Recusada(OutroCommit(atualizacao, remoto != atualizacao.Head ? remoto : pr.ShaDoHead));
        }
        catch (FalhaNoProvedorDeCodigoException ex)
        {
            return new DesfechoDaMutacaoDeCodigo.Recusada(ex.Motivo, ex.Message);
        }

        // A inspeção de agora, imediatamente antes do push: o mesmo commit sobre o mesmo head, a mesma base e a mesma contenção.
        InspecaoDeAtualizacaoDto inspecao;
        try
        {
            inspecao = await publicacao.InspecionarAtualizacaoAsync(acesso.Repositorio, atualizacao.Branch, atualizacao.Base,
                atualizacao.Head, atualizacao.Merges, cancellationToken);
        }
        catch (InvalidOperationException ex)
        {
            return Recusada($"A branch local não pôde ser inspecionada ({ex.Message}); nada foi enviado.");
        }
        if (inspecao.Violacao is { } violacao) return Recusada($"Avanço recusado: {violacao}. Nada foi enviado.");
        if (inspecao.Commit != atualizacao.Commit || inspecao.Commits != atualizacao.Commits ||
            inspecao.Arquivos != atualizacao.Arquivos)
            return Recusada($"A branch local mudou depois da aprovação (agora {inspecao.Commit[..12]}); nada foi enviado.");

        ResultadoDoPush resultado;
        try
        {
            // O head esperado vai no próprio push: o remoto só troca a ref se ela ainda estiver nele (removida, recuada a um
            // ancestral ou movida entre a releitura e o push, nada muda). O avanço continua direto, sem --force.
            resultado = await publicacao.EmpurrarAsync(acesso.Repositorio, atualizacao.Branch, atualizacao.Commit, acesso.Token,
                cancellationToken, esperado: atualizacao.Head);
        }
        catch (InvalidOperationException ex)
        {
            return Recusada($"O push não pôde ser iniciado ({ex.Message}); nada foi enviado.");
        }

        // Sem resposta conclusiva do push, o desfecho é o estado relido; o push nunca é repetido. Enviado ou sem resposta, a
        // releitura espera (limitada) enquanto a branch ainda mostra o head antigo: o push pode ter sido aplicado e o GitHub
        // ainda não mostrá-lo.
        string? depois;
        try
        {
            depois = await RelerAsync(() => ShaRemotoAsync(acesso, atualizacao.Branch, cancellationToken),
                lido => lido != atualizacao.Head, PodeTerEfeito(resultado), cancellationToken);
        }
        catch (FalhaNoProvedorDeCodigoException)
        {
            return new DesfechoDaMutacaoDeCodigo.Incerta("O push foi tentado, mas a branch remota não pôde ser relida.",
                $"Push: {resultado.Situacao}.");
        }
        if (depois == atualizacao.Commit)
            return resultado.Situacao == SituacaoDoPush.JaAtualizado
                ? new DesfechoDaMutacaoDeCodigo.JaAplicada($"Branch {atualizacao.Branch} já estava em {atualizacao.Commit[..12]}.")
                : new DesfechoDaMutacaoDeCodigo.Aplicada($"Branch {atualizacao.Branch} avançada de {atualizacao.Head[..12]} para " +
                                                         $"{atualizacao.Commit[..12]}, sem --force.");
        // Só a rejeição confirmada prova que o push não teve efeito. Sem ela, o head antigo depois das releituras ainda pode ser
        // atraso do GitHub: fica Incerta, e EfeitoConfirmadoAsync confere depois, sem outro push.
        if (resultado.Situacao == SituacaoDoPush.Rejeitado)
            return Recusada(depois == atualizacao.Head
                ? $"O push não teve efeito: o GitHub o rejeitou ({resultado.Detalhe})."
                : OutroCommit(atualizacao, depois) + $" O GitHub rejeitou o push ({resultado.Detalhe}).");
        return new DesfechoDaMutacaoDeCodigo.Incerta("A branch da PR não ficou no commit aprovado.",
            $"Branch remota {atualizacao.Branch}: {depois ?? "ausente"}; push: {resultado.Situacao}.");
    }

    // O push aceito ou sem resposta (que pode ter sido aplicado): a releitura espera o efeito aparecer. Rejeitado ou já
    // atualizado, o primeiro estado lido basta.
    private static bool PodeTerEfeito(ResultadoDoPush resultado) =>
        resultado.Situacao is SituacaoDoPush.Enviado or SituacaoDoPush.Inconclusivo;

    // Um commit que o D.A.N.T.E. não publicou na branch da PR: a correção para, e a decisão volta ao dono.
    private static string OutroCommit(AtualizacaoDeBranch atualizacao, string? atual) =>
        $"A PR #{atualizacao.PullRequest} tem commit que o D.A.N.T.E. não publicou (branch {atualizacao.Branch} em " +
        $"{atual?[..12] ?? "ausente"}, esperado {atualizacao.Head[..12]}); nada foi enviado, e a correção fica com o dono.";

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
        }, cancellationToken, lerResposta: true);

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
        // Recusa definitiva do GitHub: a nossa criação não aconteceu, seja qual for a PR da branch (#416). Nada no corpo de
        // uma PR de outra pessoa, nem o marcador copiado, transforma a recusa em prova de abertura.
        if (!criacao.Sucesso && criacao.Definitiva)
            return new DesfechoDaMutacaoDeCodigo.Recusada(criacao.Motivo, criada is null
                ? $"A PR não foi criada, conferido na releitura ({criacao.Mensagem})."
                : $"A PR #{criada.Numero} da branch {pr.Branch} não foi criada por esta aprovação; nada foi criado ({criacao.Mensagem}).");
        if (criada is not { Estado: EstadoDoPullRequestDeCodigo.Aberto } || criada.ShaDoHead != pr.Commit)
            return new DesfechoDaMutacaoDeCodigo.Incerta("A PR da branch não ficou como a aprovada.",
                criada is null ? "Nenhuma PR da branch." : $"PR #{criada.Numero} ({criada.Estado}, head {criada.ShaDoHead[..12]}).");
        // Só a evidência do provedor prova a criação desta aprovação (#416): a resposta da nossa escrita com o número e o ID
        // da PR relida, ou, sem ela, a PR relida declarada criada por esta App e com o marcador desta aprovação. Se essa
        // leitura falha depois de uma escrita aceita ou sem resposta, a incerteza fica: nem prova, nem "nada foi criado".
        bool? nossa;
        if (criacao.Sucesso && criacao.Dados is { } dados && Criada(dados) is { } resposta)
            nossa = resposta == (criada.Numero, criada.IdNoProvedor) ? true : null;
        else
        {
            try
            {
                nossa = await CriadaPorEstaAprovacaoAsync(acesso, criada.Numero, pr.Autorizacao.Marcador, cancellationToken);
            }
            catch (FalhaNoProvedorDeCodigoException)
            {
                nossa = null;
            }
        }
        return nossa switch
        {
            true => new DesfechoDaMutacaoDeCodigo.Aplicada(ProvaDaAbertura.Criada(criada.Numero, pr.Branch, pr.BranchDaBase)),
            // A PR relida é de outra autoria; como o GitHub não abre duas PRs da mesma branch para a mesma base, a nossa
            // escrita sem resposta não criou outra.
            false when !criacao.Sucesso => new DesfechoDaMutacaoDeCodigo.Recusada(criacao.Motivo,
                $"A PR #{criada.Numero} da branch {pr.Branch} não foi criada por esta aprovação; nada foi criado ({criacao.Mensagem})."),
            _ => new DesfechoDaMutacaoDeCodigo.Incerta("A criação da PR não pôde ser provada pelo GitHub.",
                $"PR #{criada.Numero} da branch {pr.Branch}; criação: {criacao.Mensagem}.")
        };
    }

    // Número e ID da PR na resposta da criação; nulo se a resposta não os traz legíveis.
    private static (int Numero, long Id)? Criada(JsonElement dados)
    {
        try
        {
            return MapeamentoDeCodigoDoGitHub.PullRequestCriada(dados);
        }
        catch (FalhaNoProvedorDeCodigoException)
        {
            return null;
        }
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

    // A autoria da PR relida, pela proveniência que o GitHub declara (#416): verdadeiro se foi criada por esta App e traz o
    // marcador desta aprovação; falso só com prova de outra autoria (outra App, ou uma pessoa sem App); nulo quando a prova
    // é insuficiente: proveniência ausente ou inválida, ou esta App sem o marcador (o corpo é editável e o marcador pode ter
    // sido removido). Nulo nunca vira "nada foi criado". Falha de leitura sobe ao chamador.
    private async Task<bool?> CriadaPorEstaAprovacaoAsync(Acesso acesso, int numero, string marcador,
        CancellationToken cancellationToken)
    {
        var dados = await LerAsync(acesso, $"{acesso.Caminho}/issues/{numero.ToString(CultureInfo.InvariantCulture)}",
            cancellationToken) ?? throw MapeamentoDeCodigoDoGitHub.Inconsistente("A PR relida não pôde ser lida como Issue.");
        var (lido, ehPr, corpo, proveniencia, app) = MapeamentoDeCodigoDoGitHub.ProvenienciaDaPullRequest(dados);
        if (lido != numero || !ehPr)
            throw MapeamentoDeCodigoDoGitHub.Inconsistente("O GitHub devolveu outro item no lugar da PR relida.");
        return proveniencia switch
        {
            ProvenienciaDoEvento.ViaGitHubApp when app == acesso.Conexao.AppId =>
                corpo.Contains(marcador, StringComparison.Ordinal) ? true : null,
            ProvenienciaDoEvento.ViaGitHubApp or ProvenienciaDoEvento.Direta => false,
            _ => null
        };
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

    // ---- disparo do CI manual (#417, AD-132) ----

    // O host ainda declara este disparo: o mesmo workflow, e a branch dentro do permitido. Sem rede: sem declaração, a ação não existe.
    private DesfechoDaMutacaoDeCodigo? ConferirDisparo(DisparoDeCiDoPullRequest disparo) =>
        disparos?.Obter(disparo.Repositorio.Alias) is { } declarado && declarado.Workflow == disparo.Workflow &&
        declarado.Permite(disparo.Branch)
            ? null
            : new DesfechoDaMutacaoDeCodigo.Recusada(MotivoDaFalhaDeCodigo.NaoConfigurado,
                "O host não declara este disparo de CI para o repositório; nada foi disparado.");

    // As execuções do workflow no head do pedido, a PR relida (mesmo ID, aberta, do repositório, mesma branch e mesmo head) e, por
    // último, a ponta remota da branch, imediatamente antes de disparar: o disparo resolve a branch, não a PR, então o commit que ele
    // executaria é o da ref, e nenhuma outra leitura fica entre essa conferência e a escrita. A ref em outro commit, ausente ou
    // ilegível recusa sem escrever. Uma execução lá (de um disparo cuja resposta se perdeu, ou de um CI automático) é o efeito, e
    // nada é disparado; uma lista que não se pode interpretar também não dispara. O disparo é uma escrita só; sem resposta, só a
    // releitura imediata (uma, sem espera: #497, AD-163) decide, e o que ela não comprovar (inclusive o head que mudou durante o
    // disparo) fica Incerta, nunca é repetido.
    private async Task<DesfechoDaMutacaoDeCodigo> DispararCiAsync(Acesso acesso, DisparoDeCiDoPullRequest disparo,
        CancellationToken cancellationToken)
    {
        var alvo = $"CI {disparo.Workflow} na branch {disparo.Branch} em {disparo.Head[..12]}";
        try
        {
            if (await ExecucaoNoHeadAsync(acesso, disparo, cancellationToken) is { } existente)
                return new DesfechoDaMutacaoDeCodigo.JaAplicada($"{alvo} já tem a execução {existente}; nada foi disparado.");
            if (await HeadMudouAsync(acesso, disparo, cancellationToken) is { } mudou)
                return Recusada(mudou + " Nada foi disparado.");
            var ponta = await ShaRemotoAsync(acesso, disparo.Branch, cancellationToken);
            if (!string.Equals(ponta, disparo.Head, StringComparison.Ordinal))
                return Recusada($"A branch {disparo.Branch} não está no head do pedido (pedido {disparo.Head[..12]}, agora " +
                                $"{ponta?[..12] ?? "ausente"}); nada foi disparado.");
        }
        catch (FalhaNoProvedorDeCodigoException ex)
        {
            return new DesfechoDaMutacaoDeCodigo.Recusada(ex.Motivo, ex.Message + " Nada foi disparado.");
        }

        var escrita = await EscreverAsync(acesso, RotaDeEscrita.DispararWorkflow(disparo.Workflow),
            new Dictionary<string, object> { ["ref"] = disparo.Branch }, cancellationToken);
        if (escrita.Definitiva && !escrita.Sucesso)
            return new DesfechoDaMutacaoDeCodigo.Recusada(escrita.Motivo,
                $"O GitHub recusou o disparo do CI {disparo.Workflow} ({escrita.Mensagem}); nada foi disparado.");

        string? execucao = null;
        try
        {
            // Uma leitura só, sem espera (#497, AD-163): quem dispara não aguarda o CI aparecer, e a volta da fila segue. A proteção contra
            // um segundo disparo é a conferência antes de escrever e o ledger (o disparo nunca é repetido), não a espera.
            execucao = await ExecucaoNoHeadAsync(acesso, disparo, cancellationToken);
        }
        catch (FalhaNoProvedorDeCodigoException)
        {
            // Sem a lista, decide a PR relida abaixo.
        }
        if (execucao is not null) return new DesfechoDaMutacaoDeCodigo.Aplicada($"{alvo} disparado: execução {execucao}.");

        // Nenhuma execução no head pedido: se a PR ou a branch andou durante o disparo, ele pode ter rodado em outro commit.
        string? head;
        try
        {
            head = await HeadMudouAsync(acesso, disparo, cancellationToken);
            if (head is null && await ShaRemotoAsync(acesso, disparo.Branch, cancellationToken) is var ponta &&
                !string.Equals(ponta, disparo.Head, StringComparison.Ordinal))
                head = $"A branch {disparo.Branch} não está mais no head do pedido (agora {ponta?[..12] ?? "ausente"}).";
        }
        catch (FalhaNoProvedorDeCodigoException ex)
        {
            head = ex.Message;
        }
        if (head is not null)
            return new DesfechoDaMutacaoDeCodigo.Incerta(
                "O disparo do CI foi enviado, mas nenhuma execução apareceu no head pedido e a PR não está mais nele; não é repetido.",
                head);
        return escrita.Sucesso
            ? new DesfechoDaMutacaoDeCodigo.Aplicada($"{alvo} disparado; a execução ainda não aparece.")
            : new DesfechoDaMutacaoDeCodigo.Incerta(
                "O disparo do CI foi enviado sem resposta, e nenhuma execução apareceu no head; não é repetido.",
                $"Nenhuma execução do {alvo}.");
    }

    // A PR relida agora: nulo se ainda é a do pedido (mesmo ID, aberta, do repositório, mesma branch e mesmo head); senão, o motivo.
    private async Task<string?> HeadMudouAsync(Acesso acesso, DisparoDeCiDoPullRequest disparo, CancellationToken cancellationToken)
    {
        var dados = await LerAsync(acesso, $"{acesso.Caminho}/pulls/{disparo.PullRequest}", cancellationToken) ??
            throw new FalhaNoProvedorDeCodigoException(MotivoDaFalhaDeCodigo.NaoEncontrado, "A PR não existe mais neste repositório.");
        var pr = MapeamentoDeCodigoDoGitHub.PullRequest(acesso.Repositorio, disparo.PullRequest, dados);
        if (pr.IdNoProvedor != disparo.IdDoPullRequest) return "A PR relida não é a do pedido (ID).";
        if (pr.Estado != EstadoDoPullRequestDeCodigo.Aberto || pr.DeFork)
            return $"A PR #{disparo.PullRequest} não está aberta neste repositório.";
        if (pr.BranchDoHead != disparo.Branch) return $"A PR #{disparo.PullRequest} não é mais da branch {disparo.Branch}.";
        return pr.ShaDoHead != disparo.Head
            ? $"O head da PR mudou depois do pedido (pedido {disparo.Head[..12]}, agora {pr.ShaDoHead[..12]})."
            : null;
    }

    // A execução do workflow no head do pedido, de qualquer evento, se existe; nula só se a lista comprovadamente não tem nenhuma.
    // Workflow inexistente recusa. A lista é filtrada pelo head: qualquer item que não seja uma execução válida nele (sem ID, outro
    // head, formato inesperado), ou uma contagem que não bate com os itens, torna a leitura inconclusiva, e ela falha.
    private async Task<string?> ExecucaoNoHeadAsync(Acesso acesso, DisparoDeCiDoPullRequest disparo, CancellationToken cancellationToken)
    {
        var dados = await LerAsync(acesso, $"{acesso.Caminho}/actions/workflows/{Uri.EscapeDataString(disparo.Workflow)}/runs?" +
                                           $"head_sha={disparo.Head}&per_page=100", cancellationToken) ??
            throw new FalhaNoProvedorDeCodigoException(MotivoDaFalhaDeCodigo.NaoEncontrado,
                $"O workflow {disparo.Workflow} não existe no repositório.");
        if (dados.ValueKind != JsonValueKind.Object || !dados.TryGetProperty("workflow_runs", out var execucoes) ||
            execucoes.ValueKind != JsonValueKind.Array ||
            !dados.TryGetProperty("total_count", out var total) || total.ValueKind != JsonValueKind.Number ||
            !total.TryGetInt32(out var contagem) || contagem < execucoes.GetArrayLength() ||
            (execucoes.GetArrayLength() == 0 && contagem != 0))
            throw MapeamentoDeCodigoDoGitHub.Inconsistente("Resposta do GitHub sem uma lista de execuções do workflow conclusiva.");
        string? primeira = null;
        foreach (var execucao in execucoes.EnumerateArray())
        {
            if (execucao.ValueKind != JsonValueKind.Object ||
                !execucao.TryGetProperty("head_sha", out var sha) || sha.ValueKind != JsonValueKind.String ||
                !string.Equals(sha.GetString(), disparo.Head, StringComparison.OrdinalIgnoreCase) ||
                !execucao.TryGetProperty("id", out var id) || id.ValueKind != JsonValueKind.Number || !id.TryGetInt64(out var numero) ||
                numero <= 0)
                throw MapeamentoDeCodigoDoGitHub.Inconsistente("O GitHub devolveu uma execução do workflow inconsistente.");
            primeira ??= numero.ToString(CultureInfo.InvariantCulture);
        }
        return primeira;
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
    // Dados: o corpo de uma resposta 2xx, quando pedido (a criação da PR); nulo se ilegível.
    internal sealed record RespostaDaEscrita(bool Sucesso, bool Definitiva, MotivoDaFalhaDeCodigo? Motivo, string Mensagem,
        JsonElement? Dados = null);

    private async Task<RespostaDaEscrita> EscreverAsync(Acesso acesso, RotaDeEscrita rota, object? corpo,
        CancellationToken cancellationToken, bool lerResposta = false)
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
            if (lerResposta && codigo is >= 200 and < 300)
            {
                JsonElement? dados;
                try
                {
                    dados = await LerJsonAsync(resposta, prazo.Token);
                }
                catch (FalhaNoProvedorDeCodigoException)
                {
                    dados = null;
                }
                return new(true, true, null, "aceita", dados);
            }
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
// escape; nome de arquivo de workflow). Não há construtor público com caminho livre.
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

    // Só o nome do arquivo do workflow (#417): nunca um caminho.
    public static RotaDeEscrita DispararWorkflow(string workflow) =>
        System.Text.RegularExpressions.Regex.IsMatch(workflow, "^[A-Za-z0-9][A-Za-z0-9._-]{0,98}\\.ya?ml\\z")
            ? new(HttpMethod.Post, $"actions/workflows/{Uri.EscapeDataString(workflow)}/dispatches")
            : throw new ArgumentException("Workflow fora da forma de arquivo.", nameof(workflow));

    private static string Numero(int numero) =>
        numero > 0 ? numero.ToString(CultureInfo.InvariantCulture) : throw new ArgumentOutOfRangeException(nameof(numero));
}
