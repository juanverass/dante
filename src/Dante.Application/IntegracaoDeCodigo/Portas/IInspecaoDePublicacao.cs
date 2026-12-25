namespace Dante.Application.IntegracaoDeCodigo;

// Inspeção local, pelo Git fechado do host e sem rede, de uma branch do D.A.N.T.E. a publicar (#350): o commit dela no
// repositório cadastrado, que a base é ancestral, histórico linear, contagens e contenção de caminhos. Nada é escrito no
// repositório nem no checkout. Branch ausente, commit ilegível ou Git que falha: InvalidOperationException com o motivo.
public interface IInspecaoDePublicacao
{
    Task<InspecaoDePublicacaoDto> InspecionarAsync(RepositorioDeCodigo repositorio, string branch, string baseDoCommit,
        CancellationToken cancellationToken = default);

    // O avanço direto da branch de uma PR (#416): a mesma inspeção da publicação sobre base..commit e, além dela, o head
    // esperado é commit local, descende da base e é ancestral do commit da branch local (nenhum histórico reescrito ou
    // divergente), com ao menos um commit novo.
    //
    // merges (#423, AD-134): os merges que o ledger prova, pelo commit, com os pais registrados. Só eles podem aparecer no
    // histórico, na cadeia de primeiros pais, e a contenção vale para o que cada um muda em relação aos dois pais.
    Task<InspecaoDeAtualizacaoDto> InspecionarAtualizacaoAsync(RepositorioDeCodigo repositorio, string branch,
        string baseDoCommit, string headEsperado, IReadOnlyDictionary<string, MergeAutorizadoDto>? merges = null,
        CancellationToken cancellationToken = default);
}
