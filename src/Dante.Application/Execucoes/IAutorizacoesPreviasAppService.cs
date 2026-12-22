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

    // Autorização por projeto operacional (#419, AD-112): equipes e agentes participantes do projeto, na versão ativa agora. Vale depois de
    // ConfirmarAsync; pausar ou revogar uma delas cancela o que ela aprovou e ainda não começou.
    Task<AutorizacaoPreviaDto> ProporNoProjetoAsync(ProprietarioDaExecucao dono, NovaAutorizacaoDoProjetoDto nova,
        CancellationToken cancellationToken = default);

    // Pausa ou revoga, numa transação, a autorização em vigor do projeto operacional (pela chave) ou todas as do dono, de qualquer
    // formato. Nas por projeto, o que foi aprovado e ainda não começou é cancelado; nas da esteira, deixa de executar como sempre.
    Task<IReadOnlyList<AutorizacaoPreviaDto>> PausarDoProjetoAsync(ProprietarioDaExecucao dono, string projeto, string? motivo,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<AutorizacaoPreviaDto>> RevogarDoProjetoAsync(ProprietarioDaExecucao dono, string projeto, string? motivo,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<AutorizacaoPreviaDto>> PausarTodasAsync(ProprietarioDaExecucao dono, string? motivo,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<AutorizacaoPreviaDto>> RevogarTodasAsync(ProprietarioDaExecucao dono, string? motivo,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<AutorizacaoPreviaDto>> ListarAsync(ProprietarioDaExecucao dono, CancellationToken cancellationToken = default);
}
