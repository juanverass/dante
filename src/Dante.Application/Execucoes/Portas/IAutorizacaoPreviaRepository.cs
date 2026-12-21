using Dante.Application.Comum;
using Dante.Domain.Execucoes;

namespace Dante.Application.Execucoes;

// Autorizações prévias por projeto (#369, AD-97).
public interface IAutorizacaoPreviaRepository : IRepository<AutorizacaoPrevia>
{
    // Todas as ativas, para a esteira; a vigência (prazo) é conferida por quem usa.
    Task<IReadOnlyList<AutorizacaoPrevia>> ListarAtivasAsync(CancellationToken cancellationToken = default);

    // Ativas e pausadas: a pausa para a esteira, não a leitura do que já está em revisão (#497, AD-163).
    Task<IReadOnlyList<AutorizacaoPrevia>> ListarEmVigorAsync(CancellationToken cancellationToken = default);

    // Relida com a linha travada até o fim da transação, que é obrigatória.
    Task<AutorizacaoPrevia?> ObterParaAtualizarAsync(Guid id, CancellationToken cancellationToken = default);

    // Ativa ou pausada; no máximo uma por projeto.
    Task<AutorizacaoPrevia?> ObterEmVigorAsync(string alias, CancellationToken cancellationToken = default);

    // Do dono (de qualquer identidade ligada a ele, #402), mais novas primeiro.
    Task<IReadOnlyList<AutorizacaoPrevia>> ListarDoDonoAsync(IReadOnlyCollection<IdentidadeDeCanal> identidades, int limite,
        CancellationToken cancellationToken = default);
}
