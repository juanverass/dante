using Dante.Domain.Execucoes;

namespace Dante.Application.IntegracaoDeCodigo;

// O que o ledger de uma execução prova sobre a branch dante/… que o D.A.N.T.E. publicou (#416, AD-131): a base e o commit
// da publicação executada e, a partir dele, cada avanço executado cujo head é o commit anterior. Commits é a cadeia inteira,
// do publicado ao último (Head). O GitHub nunca entra aqui: o head lido nele aceitaria como "nosso" o commit de qualquer
// pessoa.
public sealed record CadeiaDePublicacao(string Base, string Head, IReadOnlyList<string> Commits)
{
    // ledger: aprovações da execução, já filtradas pelo repositório (e pela Issue, quando houver). Contam as Executadas e as
    // Incertas com o efeito provado: as de confirmadas, que o provedor mostra no commit aprovado (AD-144), e as que outra ação
    // provada já pressupõe (o avanço que partiu daquele commit, a PR aberta sobre ele). O registro Incerto não muda.
    // Nula se a branch não foi publicada; InvalidOperationException se o ledger não sustenta um último commit (publicações
    // diferentes, bifurcação ou ciclo).
    public static CadeiaDePublicacao? De(IEnumerable<AprovacaoDeAcao> ledger, string branch, IReadOnlySet<Guid>? confirmadas = null)
    {
        ArgumentNullException.ThrowIfNull(ledger);
        var daBranch = Provadas(ledger.Where(a => PayloadDaAcao.Parametro(a.Payload, "branch") == branch).ToArray(), confirmadas);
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

    // O último commit que a execução levou à PR que ela abriu (#497, AD-163): o da abertura executada mais recente, seguido pelos avanços
    // da cadeia publicada na branch dela. ledger: aprovações da execução, já filtradas pelo repositório. Nulo sem abertura executada;
    // ledger que não sustenta a cadeia fica no commit da abertura. Nenhum head lido no provedor (nem o gravado num encaminhamento)
    // entra aqui: só o que esta execução publicou.
    public static string? HeadDaPr(IReadOnlyList<AprovacaoDeAcao> ledger, IReadOnlySet<Guid>? confirmadas = null)
    {
        ArgumentNullException.ThrowIfNull(ledger);
        if (ledger.LastOrDefault(a => a.Acao == CatalogoDeAcoes.AbrirPullRequest.Nome && a.Estado == EstadoDaAprovacaoDeAcao.Executada)
            is not { } aberta) return null;
        var daAbertura = PayloadDaAcao.Parametro(aberta.Payload, "commit");
        if (daAbertura is null || PayloadDaAcao.Parametro(aberta.Payload, "branch") is not { } branch) return daAbertura;
        try
        {
            return De(ledger, branch, confirmadas) is { } cadeia && cadeia.Commits.Contains(daAbertura) ? cadeia.Head : daAbertura;
        }
        catch (InvalidOperationException)
        {
            return daAbertura;
        }
    }

    // Publicações e avanços da branch que ficaram Incertos: o que pode precisar da leitura do provedor.
    public static IReadOnlyList<AprovacaoDeAcao> Incertas(IEnumerable<AprovacaoDeAcao> ledger, string branch) =>
        ledger.Where(a => Incerta(a) && PayloadDaAcao.Parametro(a.Payload, "branch") == branch).ToArray();

    private static bool Incerta(AprovacaoDeAcao a) => a.Estado == EstadoDaAprovacaoDeAcao.Incerto &&
        (a.Acao == CatalogoDeAcoes.PublicarBranch.Nome || a.Acao == CatalogoDeAcoes.AtualizarBranch.Nome);

    private static IReadOnlyList<AprovacaoDeAcao> Provadas(IReadOnlyList<AprovacaoDeAcao> daBranch, IReadOnlySet<Guid>? confirmadas)
    {
        var provadas = daBranch.Where(a => a.Estado == EstadoDaAprovacaoDeAcao.Executada ||
                                           Incerta(a) && confirmadas?.Contains(a.Id) == true).ToList();
        while (true)
        {
            // O commit em que a branch remota estava quando a ação provada foi executada.
            var pressupostos = provadas.Select(a => a.Acao == CatalogoDeAcoes.AtualizarBranch.Nome ? PayloadDaAcao.Parametro(a.Payload, "head")
                : a.Acao == CatalogoDeAcoes.AbrirPullRequest.Nome ? PayloadDaAcao.Parametro(a.Payload, "commit") : null).ToHashSet();
            var novas = daBranch.Where(a => Incerta(a) && !provadas.Contains(a) &&
                                            PayloadDaAcao.Parametro(a.Payload, "commit") is { } commit && pressupostos.Contains(commit)).ToArray();
            if (novas.Length == 0) return provadas;
            provadas.AddRange(novas);
        }
    }
}

// A prova de que o D.A.N.T.E. criou a PR (#416, AD-131; #417, AD-132): o resultado gravado pela abertura executada quando ela mesma
// criou a PR (Aplicada), com o número, a branch e a base. "Já aplicada" (a PR já existia antes) não prova: pode ser de qualquer pessoa.
// O adapter só devolve Aplicada com evidência do provedor (a resposta da criação com o número e o ID da PR, ou a PR criada por esta
// App com o marcador desta aprovação); o marcador no corpo, editável por qualquer um, não basta sozinho.
public static class ProvaDaAbertura
{
    // Distinto do que a abertura gravava antes de exigir essa evidência ("PR #n aberta de … para …, sem merge."): o registro antigo
    // continua legível (começa por "PR #n"), mas não libera o avanço da branch nem o disparo do CI.
    public static string Criada(int numero, string branch, string branchDaBase) =>
        $"PR #{CodigoValidator.ExigirNumero(numero, nameof(numero))} criada por esta aprovação (criação comprovada pelo GitHub), " +
        $"de {branch} para {branchDaBase}, sem merge.";

    // branchDaBase: exigida quando informada; a abertura já a leva no payload.
    public static bool Comprova(AprovacaoDeAcao abertura, int numero, string branch, string? branchDaBase = null)
    {
        ArgumentNullException.ThrowIfNull(abertura);
        return abertura.Acao == CatalogoDeAcoes.AbrirPullRequest.Nome && abertura.Estado == EstadoDaAprovacaoDeAcao.Executada &&
               PayloadDaAcao.Parametro(abertura.Payload, "branch") == branch &&
               PayloadDaAcao.Parametro(abertura.Payload, "base_branch") is { } baseDaAbertura &&
               (branchDaBase is null || branchDaBase == baseDaAbertura) &&
               string.Equals(abertura.Resultado, Criada(numero, branch, baseDaAbertura), StringComparison.Ordinal);
    }

    // Só para encaminhar a Issue: aceita também o registro anterior da abertura, para a execução que abriu a PR num build anterior
    // terminar sem chamar o dono. Mudar o status não escreve na branch nem roda nada.
    public static bool ComprovaParaEncaminhar(AprovacaoDeAcao abertura, int numero, string branch) =>
        Comprova(abertura, numero, branch) ||
        abertura.Acao == CatalogoDeAcoes.AbrirPullRequest.Nome && abertura.Estado == EstadoDaAprovacaoDeAcao.Executada &&
        PayloadDaAcao.Parametro(abertura.Payload, "branch") == branch &&
        abertura.Resultado == $"PR #{numero.ToString(System.Globalization.CultureInfo.InvariantCulture)} aberta de {branch} para " +
            $"{PayloadDaAcao.Parametro(abertura.Payload, "base_branch")}, sem merge.";
}
