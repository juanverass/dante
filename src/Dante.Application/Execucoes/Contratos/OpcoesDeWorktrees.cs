namespace Dante.Application.Execucoes;

// Worktrees de execução de escrita (AD-71, #307), configuráveis em Orquestracao:Worktrees. Os limites contam execuções
// que estão escrevendo (reserva ativa), não processos: global por host e por repositório (checkout principal).
// Acima de 1, o host recusa na composição sem duas condições (#369, AD-96): Orquestracao:Worktrees:ParalelismoAutorizado e a
// contenção estrita da AD-63 em vigor no processo.
public sealed record OpcoesDeWorktrees
{
    public const int LimiteOperacional = 1;

    public string Raiz { get; init; } = System.IO.Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".dante", "worktrees");

    public int LimiteGlobal { get; init; } = 1;
    public int LimitePorRepositorio { get; init; } = 1;

    // Espaço livre mínimo, em MiB, para começar ou julgar qualquer trabalho (#469, AD-148); 0 não confere.
    public const int EspacoMinimoDaEsteiraMiB = 10 * 1024;
    public int EspacoMinimoMiB { get; init; }

    // Espera antes de reavaliar um trabalho que encontrou a capacidade ocupada; não conta tentativa.
    public TimeSpan EsperaPorCapacidade { get; init; } = TimeSpan.FromSeconds(30);

    public void Validar(bool paralelismoAutorizado = false)
    {
        if (string.IsNullOrWhiteSpace(Raiz) || !System.IO.Path.IsPathFullyQualified(Raiz))
            throw new ArgumentException("A raiz das worktrees precisa ser um caminho absoluto.");
        if (LimiteGlobal < 1 || LimitePorRepositorio < 1)
            throw new ArgumentException("Os limites de worktrees precisam ser positivos.");
        if (LimitePorRepositorio > LimiteGlobal)
            throw new ArgumentException("O limite por repositório não pode passar do limite global.");
        if (!paralelismoAutorizado && LimiteGlobal > LimiteOperacional)
            throw new ArgumentException(
                "Limite global de worktrees acima de 1 exige ParalelismoAutorizado=true e a contenção estrita em vigor (AD-63).");
        if (EspacoMinimoMiB < 0) throw new ArgumentException("O espaço mínimo em disco não pode ser negativo.");
        if (EsperaPorCapacidade <= TimeSpan.Zero) throw new ArgumentException("Espera por capacidade inválida.");
    }
}
