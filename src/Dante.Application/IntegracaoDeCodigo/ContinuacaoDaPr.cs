using Dante.Application.Execucoes;
using Dante.Domain.Execucoes;

namespace Dante.Application.IntegracaoDeCodigo;

// A PR que a revisão humana devolve continua numa vez nova da mesma Issue (#240, AD-165): outra execução, a mesma branch e a mesma PR.
// O banco não deixa a vez entregue voltar ao andamento, e cada execução tem um vínculo só; o que liga as vezes é a PR, gravada no vínculo
// da devolução desde que ele nasce. Daqui sai, só do ledger, o que a correção herda: a branch e o último commit que o D.A.N.T.E.
// publicou nela, e as ações de todas as vezes, que provam a publicação e a abertura da PR.
public static class ContinuacaoDaPr
{
    // Todas as vezes da Issue que trabalharam nesta PR, em ordem de criação. Nenhuma lista outro número de PR nem outra Issue.
    public static async Task<IReadOnlyList<IssueDaEsteira>> VezesAsync(IIssueDaEsteiraRepository issues, string alias, int issue, int pullRequest,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(issues);
        return (await issues.ListarDoProjetoAsync(alias, cancellationToken))
            .Where(i => i.Issue == issue && i.PullRequest == pullRequest)
            .OrderBy(i => i.CriadaEm).ThenBy(i => i.Tentativa).ToArray();
    }

    // A vez é a correção de uma PR devolvida: outra vez, criada antes dela, já trabalhou na mesma PR.
    public static bool EhDevolucao(IReadOnlyList<IssueDaEsteira> vezes, IssueDaEsteira issue)
    {
        ArgumentNullException.ThrowIfNull(vezes);
        ArgumentNullException.ThrowIfNull(issue);
        return vezes.Any(v => v.Id != issue.Id && v.CriadaEm <= issue.CriadaEm);
    }

    // As revisões que já devolveram a PR (#240, AD-165): o id que cada vez de correção gravou no ledger ao nascer (revisaoQueDevolveu, no
    // evento de criação da execução, na mesma transação do vínculo). É por ele, e não pelo horário, que um replay da mesma revisão não
    // gera outra correção: o horário da revisão vem do relógio do GitHub e o da vez, do relógio local, e os dois nunca se comparam.
    public static async Task<IReadOnlySet<long>> RevisoesAtendidasAsync(IEventoDeOrquestracaoRepository eventos,
        IEnumerable<IssueDaEsteira> vezes, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(eventos);
        var ids = vezes.Select(v => v.IdExecucao).Distinct().ToArray();
        var atendidas = new HashSet<long>();
        if (ids.Length == 0) return atendidas;
        foreach (var criada in await eventos.ConsultarDoTipoAsync(ids, TipoDeEventoDeOrquestracao.ExecucaoCriada, cancellationToken))
            if (RevisaoQueDevolveu(criada.Dados) is { } id) atendidas.Add(id);
        return atendidas;
    }

    // A revisão que originou a execução, lida no evento de criação dela; nula quando a execução não é uma correção devolvida.
    public static async Task<long?> RevisaoDaExecucaoAsync(IEventoDeOrquestracaoRepository eventos, Guid idExecucao,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(eventos);
        return (await eventos.ConsultarDoTipoAsync([idExecucao], TipoDeEventoDeOrquestracao.ExecucaoCriada, cancellationToken))
            .Select(e => RevisaoQueDevolveu(e.Dados)).FirstOrDefault(id => id is not null);
    }

    public const string ChaveDaRevisaoQueDevolveu = "revisaoQueDevolveu";

    private static long? RevisaoQueDevolveu(string? dados)
    {
        if (string.IsNullOrEmpty(dados)) return null;
        try
        {
            using var json = System.Text.Json.JsonDocument.Parse(dados);
            return json.RootElement.ValueKind == System.Text.Json.JsonValueKind.Object &&
                   json.RootElement.TryGetProperty(ChaveDaRevisaoQueDevolveu, out var valor) &&
                   valor.ValueKind == System.Text.Json.JsonValueKind.String &&
                   long.TryParse(valor.GetString(), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var id)
                ? id : null;
        }
        catch (System.Text.Json.JsonException)
        {
            return null;
        }
    }

    // As ações das vezes dadas, só do repositório do projeto: a cadeia publicada da PR (CadeiaDePublicacao) é lida nelas.
    public static async Task<IReadOnlyList<AprovacaoDeAcao>> LedgerAsync(IAprovacaoDeAcaoRepository aprovacoes,
        IEnumerable<IssueDaEsteira> vezes, string alias, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(aprovacoes);
        var ledger = new List<AprovacaoDeAcao>();
        foreach (var idExecucao in vezes.Select(v => v.IdExecucao).Distinct())
            ledger.AddRange((await aprovacoes.ListarDaExecucaoAsync(idExecucao, cancellationToken)).Where(a => a.Alvo == alias));
        return ledger.DistinctBy(a => a.Id).OrderBy(a => a.CriadaEm).ToArray();
    }

    // O último commit que o D.A.N.T.E. publicou na PR, provado pelo ledger das vezes dela (#416, AD-144), e a mesma prova em todo lugar que
    // a correção depende dele: na seleção da devolvida, na worktree da correção e antes do commit e do avanço. A cadeia do ledger
    // (CadeiaDePublicacao.HeadDaPr) só avança por um avanço incerto quando o provedor confirma o efeito dele (confirmar); o avanço que
    // parte do head provado e que o provedor não confirma fica em Pendente, e quem chama não segue por cima dele. jaConfirmadas: as
    // incertas que quem chama já conferiu nesta leitura. O head lido no provedor, sozinho, nunca prova nada.
    public static async Task<ProvaDoHeadPublicado> ProvarHeadAsync(IReadOnlyList<AprovacaoDeAcao> ledger,
        Func<AprovacaoDeAcao, CancellationToken, Task<bool?>> confirmar, CancellationToken cancellationToken = default,
        IEnumerable<Guid>? jaConfirmadas = null)
    {
        ArgumentNullException.ThrowIfNull(ledger);
        ArgumentNullException.ThrowIfNull(confirmar);
        var confirmadas = new HashSet<Guid>(jaConfirmadas ?? []);
        var conferidas = new HashSet<Guid>();
        while (true)
        {
            var head = CadeiaDePublicacao.HeadDaPr(ledger, confirmadas);
            if (head is null) return new(null, null, confirmadas);
            var seguintes = ledger.Where(a => a.Estado == EstadoDaAprovacaoDeAcao.Incerto && a.Acao == CatalogoDeAcoes.AtualizarBranch.Nome &&
                !confirmadas.Contains(a.Id) &&
                string.Equals(PayloadDaAcao.Parametro(a.Payload, "head"), head, StringComparison.OrdinalIgnoreCase)).ToArray();
            if (seguintes.Length == 0) return new(head, null, confirmadas);
            AprovacaoDeAcao? confirmada = null;
            foreach (var seguinte in seguintes.Where(a => conferidas.Add(a.Id)))
                if (await confirmar(seguinte, cancellationToken) == true)
                {
                    confirmada = seguinte;
                    break;
                }
            if (confirmada is null) return new(head, seguintes[0], confirmadas);
            confirmadas.Add(confirmada.Id);
        }
    }

    // Onde a worktree da correção nasce: a branch da PR que uma vez anterior abriu e o último commit que o D.A.N.T.E. publicou nela, pela
    // mesma prova da seleção (ProvarHeadAsync). Nulo quando a execução não é a correção de uma PR devolvida. Na correção, a recusa diz por
    // que ela não pode começar (ledger sem abertura ou sem cadeia, avanço incerto sem confirmação): nunca cai na base do claim nem numa
    // branch nova. lerPr: a PR relida agora, imediatamente antes da escrita. Entre a escolha e este ponto há o diagnóstico do CI e a espera
    // na fila; a PR que fechou, foi mesclada, recebeu commit de uma pessoa ou não pôde ser lida não é corrigida, e nenhum agente começa.
    // O executor relê do mesmo jeito antes de cada sessão de escrita da correção (semEscrita: o que deixa de acontecer).
    public static async Task<ContinuacaoDaExecucao?> BaseAsync(IIssueDaEsteiraRepository issues, IAprovacaoDeAcaoRepository aprovacoes,
        Guid idExecucao, Func<AprovacaoDeAcao, CancellationToken, Task<bool?>> confirmar, CancellationToken cancellationToken = default,
        Func<IssueDaEsteira, CancellationToken, Task<PullRequestDaEntregaDto?>>? lerPr = null,
        string semEscrita = "nada é preparado e nenhum agente começa")
    {
        ArgumentNullException.ThrowIfNull(issues);
        if (await issues.ObterDaExecucaoAsync(idExecucao, cancellationToken) is not { PullRequest: { } pr } issue) return null;
        var vezes = await VezesAsync(issues, issue.Alias, issue.Issue, pr, cancellationToken);
        if (!EhDevolucao(vezes, issue)) return null;
        var anteriores = vezes.Where(v => v.Id != issue.Id && v.CriadaEm <= issue.CriadaEm).ToArray();
        var ledger = await LedgerAsync(aprovacoes, anteriores, issue.Alias, cancellationToken);
        if (ledger.LastOrDefault(a => a.Acao == CatalogoDeAcoes.AbrirPullRequest.Nome && a.Estado == EstadoDaAprovacaoDeAcao.Executada)
                is not { } abertura || PayloadDaAcao.Parametro(abertura.Payload, "branch") is not { } branch)
            return new(null, $"o ledger das vezes anteriores não tem a abertura da PR #{pr}; nada é preparado");
        var prova = await ProvarHeadAsync(ledger, confirmar, cancellationToken);
        if (prova.Pendente is { } incerto)
            return new(null, $"o avanço da branch {branch} para {PayloadDaAcao.Parametro(incerto.Payload, "commit")?[..12]} ficou incerto e o " +
                "GitHub não o confirma; nada é preparado por cima dele");
        if (prova.Head is not { } head) return new(null, $"o ledger não prova o commit publicado na PR #{pr}; nada é preparado");
        if (lerPr is not null)
        {
            var impedimento = await lerPr(issue, cancellationToken) switch
            {
                null => $"a PR #{pr} não pôde ser lida agora",
                { Estado: EstadoDoPullRequestDeCodigo.Mesclado } => $"a PR #{pr} já foi mesclada",
                { Estado: not EstadoDoPullRequestDeCodigo.Aberto } or { DeFork: true } => $"a PR #{pr} foi fechada sem merge",
                { ShaDoHead: var atual } when !string.Equals(atual, head, StringComparison.OrdinalIgnoreCase) =>
                    $"a PR #{pr} tem commit que não é do D.A.N.T.E. ({atual[..Math.Min(12, atual.Length)]})",
                _ => null
            };
            if (impedimento is not null) return new(null, $"{impedimento}; {semEscrita}");
        }
        return new(new BaseDaCorrecao(pr, branch, head, anteriores.Select(v => v.IdExecucao).Distinct().ToArray()), null);
    }
}

// O head que o ledger prova (nulo sem abertura), o avanço incerto que parte dele e o provedor não confirma, e as incertas confirmadas.
public sealed record ProvaDoHeadPublicado(string? Head, AprovacaoDeAcao? Pendente, IReadOnlySet<Guid> Confirmadas);

// A continuação de uma execução que corrige uma PR devolvida: a base, ou a recusa com o motivo.
public sealed record ContinuacaoDaExecucao(BaseDaCorrecao? Base, string? Recusa);

// A branch da PR devolvida e o último commit que o D.A.N.T.E. publicou nela: a worktree da correção parte exatamente daí. As execuções
// das vezes anteriores são as que podem ter a mesma branch montada numa worktree.
public sealed record BaseDaCorrecao(int PullRequest, string Branch, string Head, IReadOnlyList<Guid> ExecucoesAnteriores);
