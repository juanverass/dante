using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Dante.Infrastructure.Agentes;

internal enum FimDaObservacaoDaRaiz { PrincipalEncerrado, IdentidadeDivergente }

internal sealed class ObservacaoDaRaizEncerradaException(FimDaObservacaoDaRaiz motivo)
    : InvalidOperationException(motivo == FimDaObservacaoDaRaiz.PrincipalEncerrado
        ? "Processo principal não existe mais; observação da raiz encerrada."
        : "Identidade do processo principal divergiu; árvore do PID reutilizado não será percorrida.")
{
    public FimDaObservacaoDaRaiz Motivo { get; } = motivo;
}

// Legado movido do Worker na #167: o nome em inglês fica até a migração explícita (AD-38).
// Descendant discovery that .NET does not expose: once the root exits, its children are no longer reachable through
// Process.Kill(entireProcessTree), so InteractiveAgentProcess records them while the root is alive. Each process is
// identified by PID and start time, so a reused PID is never mistaken for a tracked process.
internal static class ProcessTree
{
    public static bool IsSupported => OperatingSystem.IsLinux() || OperatingSystem.IsWindows();

    public static DateTime? TryGetStartTime(int processId)
    {
        try
        {
            using var process = Process.GetProcessById(processId);
            return process.StartTime;
        }
        catch (Exception exception) when (exception is ArgumentException or InvalidOperationException
                                              or Win32Exception or NotSupportedException)
        {
            return null;
        }
    }

    public static List<(int Id, DateTime StartTime)> GetDescendants(int rootId, DateTime rootStartTime, bool exigirPrincipal = false,
        Func<int, DateTime?>? obterIdentidadeRaiz = null,
        Func<IReadOnlyList<(int Id, int ParentId)>>? obterSnapshot = null)
    {
        var descendants = new List<(int Id, DateTime StartTime)>();
        if (!IsSupported) throw new PlatformNotSupportedException("Observação da árvore de processos não suportada.");
        var lerIdentidadeRaiz = obterIdentidadeRaiz ?? ObterIdentidadeDoDescendente;
        // A presença do PID não basta. Confirma a identidade antes e depois de coletar cada snapshot.
        ValidarIdentidadeRaiz(rootId, rootStartTime, lerIdentidadeRaiz);
        var parents = (obterSnapshot is null ? SnapshotParents() : obterSnapshot()).ToArray();
        ValidarIdentidadeRaiz(rootId, rootStartTime, lerIdentidadeRaiz);
        if (exigirPrincipal && !parents.Any(x => x.Id == rootId))
            throw new InvalidOperationException("Processo principal saiu antes da observação inicial da árvore.");
        var childrenByParent = parents
            .GroupBy(entry => entry.ParentId)
            .ToDictionary(group => group.Key, group => group.Select(entry => entry.Id).ToList());
        var pending = new Queue<(int Id, DateTime StartTime)>([(rootId, rootStartTime)]);
        var visited = new HashSet<int> { rootId };
        while (pending.TryDequeue(out var parent))
        {
            foreach (var childId in childrenByParent.GetValueOrDefault(parent.Id) ?? [])
            {
                // A process started before its "parent" belongs to an earlier owner of that PID (Windows keeps the
                // parent PID of orphans), so it is not a descendant.
                if (visited.Add(childId) && ObterIdentidadeDoDescendente(childId) is { } startTime && startTime >= parent.StartTime)
                {
                    descendants.Add((childId, startTime));
                    pending.Enqueue((childId, startTime));
                }
            }
        }

        return descendants;
    }

    private static void ValidarIdentidadeRaiz(int id, DateTime inicioEsperado, Func<int, DateTime?> lerIdentidade)
    {
        var inicio = lerIdentidade(id);
        if (inicio is null) throw new ObservacaoDaRaizEncerradaException(FimDaObservacaoDaRaiz.PrincipalEncerrado);
        if (inicio != inicioEsperado) throw new ObservacaoDaRaizEncerradaException(FimDaObservacaoDaRaiz.IdentidadeDivergente);
    }

    private static DateTime? ObterIdentidadeDoDescendente(int id)
    {
        try
        {
            using var process = Process.GetProcessById(id);
            return InicioOuEncerrado(() => process.StartTime, () => process.HasExited);
        }
        catch (ArgumentException) { return null; } // Saiu durante a descoberta, não falha de acesso.
    }

    // Saiu entre abrir e ler: o .NET lança InvalidOperationException ou, se o /proc/<pid>/stat já sumiu, Win32Exception. Com o
    // processo vivo, as duas são falha de acesso e seguem.
    internal static DateTime? InicioOuEncerrado(Func<DateTime> lerInicio, Func<bool> encerrou)
    {
        try { return lerInicio(); }
        catch (Exception exception) when (exception is InvalidOperationException or Win32Exception && encerrou()) { return null; }
    }

    // Kills the process and whatever it started, unless the PID now belongs to another process.
    public static void Kill(int processId, DateTime startTime)
    {
        try
        {
            using var process = Process.GetProcessById(processId);
            if (process.StartTime == startTime)
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch (Exception exception) when (exception is ArgumentException or InvalidOperationException
                                              or Win32Exception or NotSupportedException or AggregateException)
        {
            // Already gone, or not ours to kill.
        }
    }

    // Espera pelo processo identificado, não por um PID que possa ter sido reutilizado.
    // Falhas de acesso/encerramento são propagadas: não equivalem a limpeza concluída.
    public static async Task EncerrarEAguardarAsync(int processId, DateTime startTime, CancellationToken cancellationToken)
    {
        Process process;
        try { process = Process.GetProcessById(processId); }
        catch (ArgumentException) { return; } // Já saiu.
        using (process)
        {
            try
            {
                if (process.HasExited || process.StartTime != startTime) return;
                process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync(cancellationToken);
            }
            catch (InvalidOperationException) when (process.HasExited)
            {
                // Saiu entre a verificação de identidade e a solicitação de encerramento.
            }
        }
    }

    private static IEnumerable<(int Id, int ParentId)> SnapshotParents() =>
        OperatingSystem.IsWindows() ? SnapshotWindows() : SnapshotLinux();

    private static List<(int Id, int ParentId)> SnapshotLinux()
    {
        var entries = new List<(int Id, int ParentId)>();
        foreach (var directory in Directory.EnumerateDirectories("/proc"))
        {
            if (!int.TryParse(Path.GetFileName(directory), out var id))
            {
                continue;
            }

            try
            {
                // "pid (comm) state ppid ...": comm may contain spaces and parentheses, so parse after the last ')'.
                var stat = File.ReadAllText(Path.Combine(directory, "stat"));
                var fields = stat[(stat.LastIndexOf(')') + 2)..].Split(' ');
                entries.Add((id, int.Parse(fields[1])));
            }
            catch (IOException) when (!Directory.Exists(directory))
            {
                // Apenas o desaparecimento comprovado é ausência; acesso negado/erro de leitura propagam.
            }
        }

        return entries;
    }

    private static List<(int Id, int ParentId)> SnapshotWindows()
    {
        var entries = new List<(int Id, int ParentId)>();
        using var snapshot = CreateToolhelp32Snapshot(SnapshotProcesses, 0);
        if (snapshot.IsInvalid) throw new Win32Exception(Marshal.GetLastWin32Error());

        var entry = new ProcessEntry32 { Size = (uint)Marshal.SizeOf<ProcessEntry32>() };
        var found = Process32First(snapshot, ref entry);
        while (found)
        {
            entries.Add(((int)entry.ProcessId, (int)entry.ParentProcessId));
            found = Process32Next(snapshot, ref entry);
        }
        const int semMaisProcessos = 18; // ERROR_NO_MORE_FILES: término normal da enumeração.
        var erro = Marshal.GetLastWin32Error();
        if (erro != semMaisProcessos) throw new Win32Exception(erro);
        return entries;
    }

    private const uint SnapshotProcesses = 0x00000002;

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern SafeFileHandle CreateToolhelp32Snapshot(uint flags, uint processId);

    [DllImport("kernel32.dll", EntryPoint = "Process32FirstW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool Process32First(SafeFileHandle snapshot, ref ProcessEntry32 entry);

    [DllImport("kernel32.dll", EntryPoint = "Process32NextW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool Process32Next(SafeFileHandle snapshot, ref ProcessEntry32 entry);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ProcessEntry32
    {
        public uint Size;
        public uint Usage;
        public uint ProcessId;
        public IntPtr DefaultHeapId;
        public uint ModuleId;
        public uint Threads;
        public uint ParentProcessId;
        public int BasePriority;
        public uint Flags;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
        public string ExeFile;
    }
}
