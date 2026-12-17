using Dante.Application.IntegracaoDeCodigo;

namespace Dante.Infrastructure.IntegracaoDeCodigo;

// Base da esteira pelo GitHub (#369, AD-97): mesma conexão, cadastro e token só de leitura do provedor de código, e o Git
// fechado da publicação.
internal sealed class BaseDoRepositorioGitHub(ConexoesDeCodigoAutorizadas conexoes, IRepositoriosDeCodigo repositorios,
    TokensDeInstalacaoDoGitHubApp tokens, PublicacaoDeBranchesGit git) : IBaseDoRepositorio
{
    public async Task GarantirAsync(string alias, string sha, CancellationToken cancellationToken = default)
    {
        var repositorio = repositorios.Resolver(alias);
        if (await git.TemCommitAsync(repositorio, sha, cancellationToken)) return;
        var conexao = conexoes.ExigirAutorizada(repositorio);
        var token = await tokens.ObterAsync(conexao, () => conexoes.LerChavePrivada(conexao), repositorio, cancellationToken);
        await git.BuscarBaseAsync(repositorio, sha, token, cancellationToken);
    }
}
