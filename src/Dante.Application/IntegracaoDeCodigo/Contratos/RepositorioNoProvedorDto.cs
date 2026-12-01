namespace Dante.Application.IntegracaoDeCodigo;

// O repositório como o provedor o vê agora (#346): ID confirmado, branch padrão e o SHA completo dela no momento da
// leitura. É a base de origem de uma execução futura, nunca o HEAD do checkout local.
public sealed record RepositorioNoProvedorDto
{
    public RepositorioNoProvedorDto(RepositorioDeCodigo repositorio, string branchPadrao, string shaDaBranchPadrao,
        DateTimeOffset obtidoEm)
    {
        Repositorio = repositorio ?? throw new ArgumentNullException(nameof(repositorio));
        if (repositorio.IdNoProvedor is null)
            throw new ArgumentException("Repositório lido no provedor precisa do ID.", nameof(repositorio));
        BranchPadrao = CodigoValidator.ExigirBranch(branchPadrao, nameof(branchPadrao));
        ShaDaBranchPadrao = CodigoValidator.ExigirSha(shaDaBranchPadrao);
        ObtidoEm = obtidoEm;
    }

    // Para o adapter conferir a branch antes de usá-la num endereço da API.
    public static string ExigirBranch(string branch) => CodigoValidator.ExigirBranch(branch, nameof(branch));

    public RepositorioDeCodigo Repositorio { get; }
    public string BranchPadrao { get; }
    public string ShaDaBranchPadrao { get; }
    public DateTimeOffset ObtidoEm { get; }
}
