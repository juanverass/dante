using Dante.Application.Contextos;

namespace Dante.Application.Execucoes;

// Git de worktrees (AD-71): conjunto fechado de comandos (worktree add/remove/list, consultas somente leitura e o recuo da #240), com
// ArgumentList, sem shell, core.fsmonitor=false, prazo e nunca --force. Nenhum método escreve no checkout principal:
// worktree add grava só o diretório novo e os metadados da worktree no diretório Git comum. Toda recusa é
// WorktreeInvalidaException com motivo exibível (sem segredo); falha transitória do processo git também vira recusa,
// porque nada é iniciado sem validação (fail-closed).
public interface IGerenciadorDeWorktrees
{
    // Caminho canônico da worktree, branch e SHA base (HEAD do checkout principal agora) para um repositório cadastrado.
    // Valida raiz autorizada (diretório real, sem link em nenhum componente, fora de qualquer checkout cadastrado),
    // alias, nome da branch e o repositório (raiz Git igual ao checkout). Não cria nada. shaBase: a base que o claim congelou
    // (#369, AD-97), no lugar do HEAD do checkout; precisa já existir no repositório.
    Task<WorktreePlanejada> PlanejarAsync(RepositorioCadastrado repositorio, long numeroDaExecucao, string handle,
        CancellationToken cancellationToken = default, string? shaBase = null);

    // Cria a worktree da reserva (worktree add -b <branch> <caminho> <sha>) ou adota a que já existe exatamente como
    // planejada (mesma raiz Git, diretório Git comum do repositório, branch e caminho real). Diretório ocupado por outra
    // coisa, branch existente fora da base, link no caminho: recusa, sem apagar nada. Valida antes de devolver.
    Task CriarOuAdotarAsync(WorktreePlanejada worktree, CancellationToken cancellationToken = default);

    // Validação completa, sem criar: o que precisa valer imediatamente antes de entregar o diretório ao agente.
    Task ValidarAsync(WorktreePlanejada worktree, CancellationToken cancellationToken = default);

    // Remove só worktree limpa e sem commits além da base (worktree remove, sem --force; a recusa do Git é a última
    // barreira). Com alterações, commits, ou estado ilegível: preserva e devolve o motivo. Diretório já ausente e não
    // registrado: removida. A branch nunca é apagada.
    Task<DesfechoDaLimpeza> RemoverSePossivelAsync(WorktreePlanejada worktree, CancellationToken cancellationToken = default);

    // A mesma remoção, para a worktree cuja PR está aberta em commitPublicado (#469, AD-148): os commits além da base não a preservam,
    // porque ficam na branch. Exige o HEAD exatamente nesse commit e nada fora dele, rastreado ou não; arquivo ignorado sai junto.
    Task<DesfechoDaLimpeza> RemoverEntregueAsync(WorktreePlanejada worktree, string commitPublicado,
        CancellationToken cancellationToken = default);

    // Alterações da worktree em relação à base (#308), só com comandos de leitura do Git, depois de validá-la: o diff
    // rastreado (cortado em limiteDoDiff caracteres para exibição; o hash cobre o diff inteiro) e os arquivos novos não
    // ignorados, com hash canônico. Link simbólico novo entra pelo destino declarado, nunca seguido.
    Task<AlteracoesDaWorktreeDto> ResumirAlteracoesAsync(WorktreePlanejada worktree, int limiteDoDiff,
        CancellationToken cancellationToken = default);

    // O commit em que a worktree está (HEAD), só com leitura do Git, depois de validá-la (mesma raiz, branch e caminho). Nulo quando ela
    // não existe, não valida ou não pôde ser lida: quem chama não adota nem remove nada por ela (#240, AD-165).
    Task<string?> LerHeadAsync(WorktreePlanejada worktree, CancellationToken cancellationToken = default) =>
        Task.FromResult<string?>(null);

    // A worktree preservada de uma correção devolvida (#240, AD-165) cuja entrega gravou commitLocal sobre commitPublicado, sem publicá-lo
    // (o avanço da branch da PR foi recusado): o commit local fica guardado numa ref própria (refs/dante/preservados/<branch>/<sha>, criada
    // só se não existe) e a branch volta, por compare-and-swap, para commitPublicado, o head da PR; o index acompanha (read-tree, sem -u).
    // Nenhum arquivo da worktree é lido, escrito ou apagado: o conteúdo entregue fica nela como alteração não commitada, e a correção
    // seguinte continua dali. Exige a worktree válida, HEAD em commitLocal (ou já recuada, com a ref no commit local) e commitLocal com um
    // único pai, commitPublicado, e o index igual a commitLocal, sem conflitos: uma versão preparada diferente só existe no index e o
    // read-tree a descartaria. Nada é publicado. Recusa: o motivo, e nada foi movido.
    Task<DesfechoDoRecuo> RecuarAoPublicadoAsync(WorktreePlanejada worktree, string commitLocal, string commitPublicado,
        CancellationToken cancellationToken = default) =>
        Task.FromResult(new DesfechoDoRecuo(null, "este host não recua a branch de uma worktree"));

    // Diretórios sob a raiz que não estão entre os conhecidos: relatados, nunca removidos.
    IReadOnlyList<string> ListarDiretoriosDesconhecidos(IReadOnlyCollection<string> conhecidos);
}
