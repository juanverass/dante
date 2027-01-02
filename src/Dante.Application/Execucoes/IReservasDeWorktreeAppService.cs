namespace Dante.Application.Execucoes;

// Worktrees de execução de escrita (AD-71, #307). Reservar, marcar pronta e falhar acontecem sob posse do trabalho
// (GravarComPosseAsync, AD-67): posse perdida não grava nada. A limpeza física trata só reservas liberadas (execução
// encerrada) deste host e nunca usa --force.
public interface IReservasDeWorktreeAppService
{
    // Reserva atômica de todas as worktrees da execução (principal primeiro, depois vinculados): todas ou nenhuma.
    // Dentro de uma trava transacional que serializa processos e Workers, confere os limites global (por host) e por
    // repositório; excedidos, CapacidadeDeWorktreesIndisponivelException sem gravar. Execução que já tem reservas ativas
    // (nova tentativa, mesma ou outra geração) recebe as mesmas, nunca duplicadas; divergência ou caminho de reserva
    // encerrada: WorktreeInvalidaException.
    Task<IReadOnlyList<WorktreeDaExecucaoDto>> ReservarAsync(PosseDoTrabalho posse, Guid idEtapa,
        IReadOnlyList<WorktreePlanejada> planejadas, string maquina, CancellationToken cancellationToken = default);

    // Reaquisição do slot por uma etapa de escrita posterior da mesma execução (correção de um Roteiro, #308, decisão
    // C): as reservas que continuaram ativas durante o gate, sem replanejar a worktree. Sob a mesma trava e os mesmos
    // limites de ReservarAsync: sem capacidade, CapacidadeDeWorktreesIndisponivelException sem gravar (o processador
    // espera sem contar tentativa). Sem reserva ativa, de outro host ou nenhuma principal: WorktreeInvalidaException.
    Task<IReadOnlyList<WorktreeDaExecucaoDto>> ReadquirirAsync(PosseDoTrabalho posse, Guid idEtapa, string maquina,
        CancellationToken cancellationToken = default);

    // Todas criadas e validadas: Reservada → Pronta, sob posse.
    Task<IReadOnlyList<WorktreeDaExecucaoDto>> MarcarProntasAsync(PosseDoTrabalho posse, Guid idExecucao,
        CancellationToken cancellationToken = default);

    // Criação ou validação recusada: a do alias vira Falhou (diretório nunca reutilizado nem apagado) e as demais são
    // liberadas para a limpeza. Nenhum agente começa.
    Task FalharAsync(PosseDoTrabalho posse, Guid idExecucao, string alias, string motivo,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<WorktreeDaExecucaoDto>> ListarDaExecucaoAsync(Guid idExecucao,
        CancellationToken cancellationToken = default);

    // Reservas ativas de execuções já encerradas são liberadas; liberadas deste host são removidas se limpas ou
    // preservadas com motivo; diretórios desconhecidos sob a raiz são só relatados.
    Task<RelatorioDeWorktreesDto> LimparAsync(string maquina, CancellationToken cancellationToken = default);

    // A correção de uma PR devolvida (#240, AD-165) monta a branch da PR, que uma vez anterior da Issue pode ainda ter montada numa worktree
    // deste host, e o Git não monta a mesma branch em duas. Cada worktree das execuções anteriores com essa branch, de execução encerrada,
    // é removida só com a prova de que nada nela se perde (limpa e exatamente no commit que o D.A.N.T.E. publicou na PR); a que está
    // nesse commit com trabalho não publicado (a tentativa anterior interrompida) é adotada pela correção, que continua nela. A que está no
    // commit que a entrega dela gravou sobre o publicado e nunca chegou à PR (o avanço recusado), provado pelo ledger, também é adotada:
    // esse commit fica guardado numa ref (Preservado), a branch volta ao publicado e o conteúdo entregue continua na worktree. Recusa: o
    // motivo, e nada foi removido à força nem sobrescrito (execução em curso, commit que não é o publicado nem o entregue, worktree ilegível).
    Task<BranchDaPrPreparada> PrepararBranchDaPrAsync(IReadOnlyList<Guid> execucoesAnteriores, string alias, string branch,
        string commitPublicado, string maquina, CancellationToken cancellationToken = default);
}

// A branch da PR livre para a worktree da correção (#240, AD-165): Adotada é o caminho da worktree anterior que a correção continua (nulo:
// uma worktree nova); Recusa, por que a correção não pode começar; Preservado, a ref que guarda o commit entregue e não publicado que a
// worktree adotada tinha antes de a branch voltar ao commit publicado.
public sealed record BranchDaPrPreparada(string? Recusa, string? Adotada = null)
{
    public string? Preservado { get; init; }
}
