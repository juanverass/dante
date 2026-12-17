namespace Dante.Application.Execucoes;

// Autorizações prévias por projeto (#369, AD-97), neutras de interface: propor (lê política e grupos de agora), confirmar pelo
// hash, pausar, retomar e revogar. Tudo é ato do dono; de outro dono é indistinguível de inexistente (nulo).
// Recusas de entrada: ArgumentException; de estado: InvalidOperationException.
public interface IAutorizacoesPreviasAppService
{
    Task<AutorizacaoPreviaDto> ProporAsync(ProprietarioDaExecucao dono, NovaAutorizacaoPreviaDto nova,
        CancellationToken cancellationToken = default);

    Task<AutorizacaoPreviaDto?> ConfirmarAsync(ProprietarioDaExecucao dono, Guid id, string? hash,
        CancellationToken cancellationToken = default);

    Task<AutorizacaoPreviaDto?> PausarAsync(ProprietarioDaExecucao dono, Guid id, string? motivo,
        CancellationToken cancellationToken = default);

    Task<AutorizacaoPreviaDto?> RetomarAsync(ProprietarioDaExecucao dono, Guid id, CancellationToken cancellationToken = default);

    Task<AutorizacaoPreviaDto?> RevogarAsync(ProprietarioDaExecucao dono, Guid id, string? motivo,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<AutorizacaoPreviaDto>> ListarAsync(ProprietarioDaExecucao dono, CancellationToken cancellationToken = default);
}
