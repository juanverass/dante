using Dante.Application.Comum;
using Dante.Domain.Execucoes;

namespace Dante.Application.Execucoes;

// Autorizações prévias por projeto (#369, AD-97).
public interface IAutorizacaoPreviaRepository : IRepository<AutorizacaoPrevia>
{
    // Todas as ativas, para a esteira; a vigência (prazo) é conferida por quem usa.
    Task<IReadOnlyList<AutorizacaoPrevia>> ListarAtivasAsync(CancellationToken cancellationToken = default);

    // Do dono, mais novas primeiro.
    Task<IReadOnlyList<AutorizacaoPrevia>> ListarDoDonoAsync(string canal, long idDoDono, int limite,
        CancellationToken cancellationToken = default);
}
