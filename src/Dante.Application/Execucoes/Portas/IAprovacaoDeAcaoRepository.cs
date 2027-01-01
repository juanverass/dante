using Dante.Application.Comum;
using Dante.Domain.Execucoes;

namespace Dante.Application.Execucoes;

// Aprovações de ação protegida do gateway (AD-72, #311). A execução única é a gravação da transição para EmExecucao sob
// o xmin da linha (CAS).
public interface IAprovacaoDeAcaoRepository : IRepository<AprovacaoDeAcao>
{
    Task<IReadOnlyList<AprovacaoDeAcao>> ListarDaExecucaoAsync(Guid idExecucao, CancellationToken cancellationToken = default);

    // Aprovadas por uma autorização prévia e ainda não iniciadas (#419, AD-112): o que pausar ou revogar cancela.
    Task<IReadOnlyList<AprovacaoDeAcao>> ListarAprovadasPelaAutorizacaoAsync(Guid idAutorizacao, CancellationToken cancellationToken = default);

    // Pedidos pendentes ou aprovados e ainda não executados do dono, mais antigos primeiro. Com identidades ligadas
    // (#402), os de qualquer uma delas.
    Task<IReadOnlyList<AprovacaoDeAcao>> ListarEmAbertoDoDonoAsync(IReadOnlyCollection<IdentidadeDeCanal> identidades,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<AprovacaoDeAcao>> ListarEmAbertoDoDonoAsync(string canal, long idDoDono,
        CancellationToken cancellationToken = default) =>
        ListarEmAbertoDoDonoAsync([new IdentidadeDeCanal(canal, idDoDono)], cancellationToken);

    // Os pedidos mais recentes do dono em qualquer estado, mais novos primeiro (#352: consulta do desfecho, inclusive
    // Incerto, pelo id curto).
    Task<IReadOnlyList<AprovacaoDeAcao>> ListarRecentesDoDonoAsync(IReadOnlyCollection<IdentidadeDeCanal> identidades,
        int limite, CancellationToken cancellationToken = default);

    // Em aberto com o prazo vencido em `agora` (para expirar).
    Task<IReadOnlyList<AprovacaoDeAcao>> ListarVencidasAsync(DateTimeOffset agora, int limite,
        CancellationToken cancellationToken = default);

    // Em execução (para a recuperação depois de um reinício: nenhuma delas tem mais quem a execute).
    Task<IReadOnlyList<AprovacaoDeAcao>> ListarEmExecucaoAsync(int limite, CancellationToken cancellationToken = default);

    // A linha atual do ledger, sem rastrear (#429, AD-127): a conferência antes da rede vê o encerramento gravado por outro escopo, mesmo
    // quando este já rastreia o pedido em execução.
    Task<AprovacaoDeAcao?> ObterEstadoGravadoAsync(Guid id, CancellationToken cancellationToken = default);

    // O pedido vigente do mesmo payload (o índice único só admite um): um pedido repetido devolve o existente.
    Task<AprovacaoDeAcao?> ObterVigentePorHashAsync(string hash, CancellationToken cancellationToken = default);
}
