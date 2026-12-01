namespace Dante.Application.IntegracaoDeCodigo;

// Inspeção local, pelo Git fechado do host e sem rede, de uma branch do D.A.N.T.E. a publicar (#350): o commit dela no
// repositório cadastrado, que a base é ancestral, histórico linear, contagens e contenção de caminhos. Nada é escrito no
// repositório nem no checkout. Branch ausente, commit ilegível ou Git que falha: InvalidOperationException com o motivo.
public interface IInspecaoDePublicacao
{
    Task<InspecaoDePublicacaoDto> InspecionarAsync(RepositorioDeCodigo repositorio, string branch, string baseDoCommit,
        CancellationToken cancellationToken = default);
}
