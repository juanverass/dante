namespace Dante.Application.IntegracaoDeCi;

// O disparo de CI que o dono do host declara para um repositório (#417, AD-132): o arquivo do workflow (só nome .yml ou .yaml, sem
// diretório) e o começo obrigatório da branch da PR (sempre dante/…). Sem declaração, o D.A.N.T.E. não dispara CI nenhum ali.
public sealed record DisparoDeCi
{
    public DisparoDeCi(string alias, string workflow, string prefixoDaBranch)
    {
        Alias = CiValidator.ExigirAlias(alias);
        Workflow = CiValidator.ExigirArquivoDeWorkflow(workflow);
        PrefixoDaBranch = CiValidator.ExigirPrefixoDeBranch(prefixoDaBranch);
    }

    public string Alias { get; }
    public string Workflow { get; }
    public string PrefixoDaBranch { get; }

    // A branch da PR é uma das permitidas: começa pelo prefixo declarado.
    public bool Permite(string? branch) => branch is not null && branch.StartsWith(PrefixoDaBranch, StringComparison.Ordinal);
}
