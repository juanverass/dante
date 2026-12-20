namespace Dante.Application.Execucoes;

// Autorizações prévias por projeto (#369, AD-97), neutras de interface: propor (lê política e grupos de agora), confirmar pelo
// hash, pausar, retomar e revogar. Tudo é ato do dono; de outro dono é indistinguível de inexistente (nulo).
// Recusas de entrada: ArgumentException; de estado: InvalidOperationException.
public interface IAutorizacoesPreviasAppService
{
    Task<AutorizacaoPreviaDto> ProporAsync(ProprietarioDaExecucao dono, NovaAutorizacaoPreviaDto nova,
        CancellationToken cancellationToken = default);

    // Operação permanente do projeto (#480, AD-154), no lugar da autorização em vigor, se houver. Vale depois de ConfirmarAsync.
    Task<AutorizacaoPreviaDto> ProporOperacaoAsync(ProprietarioDaExecucao dono, NovaOperacaoDto nova,
        CancellationToken cancellationToken = default);

    // Demandas em andamento e sessões simultâneas de uma operação em vigor, para os próximos despachos. Reduzir nunca cancela nada.
    Task<AutorizacaoPreviaDto?> AlterarCapacidadeAsync(ProprietarioDaExecucao dono, Guid id, int demandas, int sessoes,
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
