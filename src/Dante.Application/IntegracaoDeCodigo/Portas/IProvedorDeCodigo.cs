namespace Dante.Application.IntegracaoDeCodigo;

// Porta neutra do provedor de código (#346): somente leitura de repositório, Issues, histórico de labels e PRs. Não
// existe método que comente, mude label, faça claim, crie branch ou PR, revise ou faça merge; mutação no GitHub é ação
// protegida pelo gateway da AD-72, pela porta separada IMutacoesDeCodigo (#350), nunca método aqui nem chamada de agente.
//
// Cada adapter da Infrastructure confere a conexão, o alias e o cadastro antes de qualquer rede, resolve a credencial
// do host só na hora da chamada (nunca a entrega a um agente), confere toda resposta contra a identidade pedida e
// falha com FalhaNoProvedorDeCodigoException. Nada vem de cache além da credencial de curta duração.
public interface IProvedorDeCodigo
{
    // ID confirmado, branch padrão e o SHA atual dela.
    Task<RepositorioNoProvedorDto> ObterRepositorioAsync(RepositorioDeCodigo repositorio,
        CancellationToken cancellationToken = default);

    // Issues abertas com todas as labels pedidas (o provedor filtra; a Application confere de novo), paginadas até o
    // limite da política. A lista do provedor pode incluir PRs (EhPullRequest).
    Task<ListaDeIssuesDeCodigoDto> ListarIssuesAbertasAsync(RepositorioDeCodigo repositorio, IReadOnlyCollection<string> comLabels,
        CancellationToken cancellationToken = default);

    // Uma Issue (ou PR, pela mesma rota) agora. Transferida ou apagada responde NaoEncontrado.
    Task<IssueDeCodigoDto> ObterIssueAsync(RepositorioDeCodigo repositorio, int numero,
        CancellationToken cancellationToken = default);

    // Quem aplicou e removeu cada label, em ordem cronológica.
    Task<HistoricoDeLabelsDto> ObterHistoricoDeLabelsAsync(RepositorioDeCodigo repositorio, int numero,
        CancellationToken cancellationToken = default);

    // SHA atual de uma branch do repositório, ou nulo se ela não existe (#350: a PR só é pedida para a branch publicada
    // no commit esperado).
    Task<string?> ObterShaDaBranchAsync(RepositorioDeCodigo repositorio, string branch,
        CancellationToken cancellationToken = default);

    // Um PR agora, com head e base SHA completos. PR de outro repositório de destino é Inconsistente.
    Task<PullRequestDeCodigoDto> ObterPullRequestAsync(RepositorioDeCodigo repositorio, int numero,
        CancellationToken cancellationToken = default);

    // As revisões enviadas numa PR, paginadas até o limite da política (#240, AD-165): o sinal de devolução é lido daqui, sem sessão
    // de IA. Só lê.
    Task<ListaDeRevisoesDto> ListarRevisoesAsync(RepositorioDeCodigo repositorio, int pullRequest,
        CancellationToken cancellationToken = default);
}
