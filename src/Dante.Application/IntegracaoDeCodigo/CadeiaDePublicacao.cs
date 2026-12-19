using Dante.Domain.Execucoes;

namespace Dante.Application.IntegracaoDeCodigo;

// O que o ledger de uma execução prova sobre a branch dante/… que o D.A.N.T.E. publicou (#416, AD-131): a base e o commit
// da publicação executada e, a partir dele, cada avanço executado cujo head é o commit anterior. Commits é a cadeia inteira,
// do publicado ao último (Head). O GitHub nunca entra aqui: o head lido nele aceitaria como "nosso" o commit de qualquer
// pessoa.
public sealed record CadeiaDePublicacao(string Base, string Head, IReadOnlyList<string> Commits)
{
    // executadas: aprovações Executadas da execução, já filtradas pelo repositório (e pela Issue, quando houver). Nula se a
    // branch não foi publicada; InvalidOperationException se o ledger não sustenta um último commit (publicações diferentes,
    // bifurcação ou ciclo).
    public static CadeiaDePublicacao? De(IEnumerable<AprovacaoDeAcao> executadas, string branch)
    {
        ArgumentNullException.ThrowIfNull(executadas);
        var daBranch = executadas.Where(a => a.Estado == EstadoDaAprovacaoDeAcao.Executada &&
                                             PayloadDaAcao.Parametro(a.Payload, "branch") == branch).ToArray();
        // Repetir a publicação no mesmo commit é JaAplicada (também Executada): várias, só se forem a mesma.
        var publicacoes = daBranch.Where(a => a.Acao == CatalogoDeAcoes.PublicarBranch.Nome)
            .Select(a => (Commit: PayloadDaAcao.Parametro(a.Payload, "commit"), Base: PayloadDaAcao.Parametro(a.Payload, "base")))
            .Distinct().ToArray();
        if (publicacoes.Length == 0) return null;
        if (publicacoes.Length > 1)
            throw new InvalidOperationException($"O ledger tem publicações diferentes da branch {branch}; nada foi pedido.");
        var (publicado, baseDoCommit) = publicacoes[0];
        if (publicado is null || baseDoCommit is null)
            throw new InvalidOperationException("Publicação sem commit ou sem base no ledger.");

        var avancos = daBranch.Where(a => a.Acao == CatalogoDeAcoes.AtualizarBranch.Nome).ToArray();
        var commits = new List<string> { publicado };
        var head = publicado;
        for (var passos = 0; passos <= avancos.Length; passos++)
        {
            // O mesmo avanço executado duas vezes (a segunda é JaAplicada) conta uma.
            var seguintes = avancos.Where(a => PayloadDaAcao.Parametro(a.Payload, "head") == head)
                .Select(a => PayloadDaAcao.Parametro(a.Payload, "commit")).Distinct().ToArray();
            if (seguintes.Length == 0) return new CadeiaDePublicacao(baseDoCommit, head, commits);
            if (seguintes.Length > 1)
                throw new InvalidOperationException("O ledger tem dois avanços a partir do mesmo head; nada foi pedido.");
            head = seguintes[0] ?? throw new InvalidOperationException("Avanço sem commit no ledger.");
            if (commits.Contains(head)) break;
            commits.Add(head);
        }
        throw new InvalidOperationException("O ledger tem um ciclo de avanços; nada foi pedido.");
    }
}

// A prova de que o D.A.N.T.E. criou a PR (#416, AD-131): o resultado gravado pela abertura executada quando ela mesma criou a
// PR (Aplicada), com o número da PR. "Já aplicada" (a PR já existia antes) não prova: pode ser de qualquer pessoa. O
// adapter só devolve Aplicada com evidência do provedor (a resposta da criação com o número e o ID da PR, ou a PR criada por
// esta App com o marcador desta aprovação); o marcador no corpo, editável por qualquer um, não basta sozinho.
public static class ProvaDaAbertura
{
    public static string Criada(int numero, string branch, string branchDaBase) =>
        $"PR #{numero.ToString(System.Globalization.CultureInfo.InvariantCulture)} aberta de {branch} para {branchDaBase}, sem merge.";

    public static bool Comprova(AprovacaoDeAcao abertura, int numero, string branch)
    {
        ArgumentNullException.ThrowIfNull(abertura);
        return abertura.Acao == CatalogoDeAcoes.AbrirPullRequest.Nome && abertura.Estado == EstadoDaAprovacaoDeAcao.Executada &&
               PayloadDaAcao.Parametro(abertura.Payload, "branch") == branch &&
               abertura.Resultado is { } resultado &&
               resultado.StartsWith($"PR #{numero.ToString(System.Globalization.CultureInfo.InvariantCulture)} aberta de {branch} para ",
                   StringComparison.Ordinal);
    }
}
