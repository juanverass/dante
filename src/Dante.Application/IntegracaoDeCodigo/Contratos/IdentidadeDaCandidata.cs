namespace Dante.Application.IntegracaoDeCodigo;

// Identidade imutável de uma candidata (#346): repositório confirmado (alias, conexão, nome e ID no provedor), número e
// ID da Issue, a versão lida (AtualizadaEm) e a base de origem lida no provedor (branch padrão e SHA completo), mais a
// política (versão e hash) sob a qual foi selecionada. Nunca o HEAD do checkout local. Qualquer passo futuro (claim,
// worktree) confere de novo no provedor que nada disso mudou antes de agir.
public sealed record IdentidadeDaCandidata
{
    public IdentidadeDaCandidata(RepositorioDeCodigo repositorio, int numero, long idDaIssue, DateTimeOffset atualizadaEm,
        string branchDaBase, string shaDaBase, int versaoDaPolitica, string hashDaPolitica)
    {
        Repositorio = repositorio ?? throw new ArgumentNullException(nameof(repositorio));
        if (repositorio.IdNoProvedor is null)
            throw new ArgumentException("Candidata precisa do repositório confirmado no provedor.", nameof(repositorio));
        Numero = CodigoValidator.ExigirNumero(numero, nameof(numero));
        IdDaIssue = CodigoValidator.ExigirPositivo(idDaIssue, nameof(idDaIssue));
        AtualizadaEm = atualizadaEm;
        BranchDaBase = CodigoValidator.ExigirBranch(branchDaBase, nameof(branchDaBase));
        ShaDaBase = CodigoValidator.ExigirSha(shaDaBase);
        VersaoDaPolitica = versaoDaPolitica >= 1 ? versaoDaPolitica : throw new ArgumentOutOfRangeException(nameof(versaoDaPolitica));
        HashDaPolitica = CodigoValidator.ExigirHash(hashDaPolitica);
    }

    public RepositorioDeCodigo Repositorio { get; }
    public int Numero { get; }
    public long IdDaIssue { get; }
    public DateTimeOffset AtualizadaEm { get; }
    public string BranchDaBase { get; }
    public string ShaDaBase { get; }
    public int VersaoDaPolitica { get; }
    public string HashDaPolitica { get; }
}
