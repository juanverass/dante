using System.Diagnostics;

namespace Dante.ProcessProbe;

public static class ProbeMarker { }

internal static class Program
{
    private static async Task<int> Main(string[] args)
    {
        switch (args[0])
        {
            case "marcar-inicio":
                File.WriteAllText(args[1], Environment.ProcessId.ToString());
                Console.WriteLine("ready");
                while (Console.In.ReadLine() is not null) { }
                return 0;
            case "fake-claude":
                return FakeClaude.Run(args);
            case "sandbox-orfao" when OperatingSystem.IsLinux():
                return await SandboxOrfaoDoProbe.RunAsync(args);
            case "fake-mcp-aprovacao":
                return FakeMcpComAprovacao.Run(args);
            case "mcp-conector":
                return await FakeMcpConector.RunAsync(args);
            case "echo":
                Console.WriteLine(args[1]);
                Console.Error.WriteLine("probe stderr");
                return 0;
            case "fail":
                Console.Error.WriteLine("probe failed");
                return 7;
            case "cwd":
                Console.WriteLine(Environment.CurrentDirectory);
                return 0;
            case "env":
                Console.WriteLine(Environment.GetEnvironmentVariable(args[1]) ?? "<unset>");
                return 0;
            case "env-until-eof":
                Console.WriteLine(Environment.GetEnvironmentVariable(args[1]) ?? "<unset>");
                while (Console.In.ReadLine() is not null) { }
                return 0;
            // Ambiente inteiro do filho (#348), uma variável por linha, ordenado; "-until-eof" mantém o processo vivo
            // para os testes de sessão interativa.
            case "env-all":
            case "env-all-until-eof":
                foreach (var entrada in Environment.GetEnvironmentVariables().Cast<System.Collections.DictionaryEntry>()
                             .OrderBy(entrada => (string)entrada.Key, StringComparer.Ordinal))
                    Console.WriteLine($"{entrada.Key}={entrada.Value}");
                Console.WriteLine("<fim-do-ambiente>");
                if (args[0] == "env-all-until-eof") while (Console.In.ReadLine() is not null) { }
                return 0;
            case "wait":
                Console.WriteLine("ready");
                await Task.Delay(args.Length > 1 ? int.Parse(args[1]) : Timeout.Infinite);
                return 0;
            // Fecha a própria entrada e continua vivo: a próxima escrita de quem o iniciou encontra o pipe quebrado.
            case "fechar-entrada" when OperatingSystem.IsLinux():
                // O .NET guarda uma cópia do descritor: fecha todos os que apontam para o mesmo pipe.
                var pipe = new FileInfo("/proc/self/fd/0").LinkTarget;
                foreach (var descritor in Directory.GetFiles("/proc/self/fd").Where(f => new FileInfo(f).LinkTarget == pipe).ToArray())
                    new Microsoft.Win32.SafeHandles.SafeFileHandle(int.Parse(Path.GetFileName(descritor)), ownsHandle: true).Dispose();
                Console.WriteLine("ready");
                await Task.Delay(Timeout.Infinite);
                return 0;
            case "interactive":
                // Echoes each stdin line until "exit"/"fail" or EOF; proves streaming and repeated input.
                Console.WriteLine("ready");
                while (Console.In.ReadLine() is { } line)
                {
                    switch (line)
                    {
                        case "exit":
                            return 0;
                        case "fail":
                            Console.Error.WriteLine("probe failed");
                            return 3;
                        default:
                            Console.WriteLine("echo:" + line);
                            break;
                    }
                }

                Console.WriteLine("stdin closed");
                return 0;
            case "burst-until-eof":
            case "burst":
                for (var index = 0; index < int.Parse(args[1]); index++)
                {
                    Console.WriteLine($"line {index}");
                }
                if (args[0] == "burst-until-eof") while (Console.In.ReadLine() is not null) { }
                return 0;
            case "spawn":
                // Starts a grandchild that never exits and reports its PID; args[1] is the runtimeconfig path.
                using (var child = Process.Start(new ProcessStartInfo(Environment.ProcessPath!)
                       {
                           ArgumentList = { "exec", "--runtimeconfig", args[1], typeof(Program).Assembly.Location, "wait" },
                           UseShellExecute = false
                       }))
                {
                    Console.WriteLine(child!.Id);
                }

                await Task.Delay(Timeout.InfiniteTimeSpan);
                return 0;
            case "tree-until-eof":
            case "tree-node":
                if (args[0] == "tree-node") Console.WriteLine(Environment.ProcessId);
                var niveis = int.Parse(args[2]);
                if (niveis > 0)
                {
                    using var node = Process.Start(new ProcessStartInfo(Environment.ProcessPath!)
                    {
                        UseShellExecute = false,
                        ArgumentList = { "exec", "--runtimeconfig", args[1], typeof(Program).Assembly.Location,
                            "tree-node", args[1], (niveis - 1).ToString() }
                    });
                }
                if (args[0] == "tree-node") await Task.Delay(Timeout.Infinite);
                while (Console.In.ReadLine() is not null) { }
                return 0;
            case "spawn-on-eof":
            case "spawn-on-command":
            case "spawn-and-exit":
            case "spawn-until-eof":
                if (args[0] == "spawn-on-eof")
                {
                    Console.WriteLine("ready");
                    while (Console.In.ReadLine() is not null) { }
                }
                if (args[0] == "spawn-on-command")
                {
                    Console.WriteLine("ready");
                    if (Console.In.ReadLine() != "spawn") return 2;
                }
                // Múltiplos descendentes e saída natural opcional para os testes de limpeza.
                var count = args.Length > 2 ? int.Parse(args[2]) : 1;
                for (var index = 0; index < count; index++)
                {
                    var start = new ProcessStartInfo(Environment.ProcessPath!)
                    {
                        ArgumentList = { "exec", "--runtimeconfig", args[1], typeof(Program).Assembly.Location, "wait" },
                        UseShellExecute = false
                    };
                    if (args.Length > 3) start.ArgumentList.Add(args[3]);
                    using var child = Process.Start(start);
                    Console.WriteLine(child!.Id);
                }

                if (args[0] is "spawn-and-exit" or "spawn-on-eof") return 0;
                while (Console.In.ReadLine() is not null)
                {
                }

                return 0;
            case "fake-codex":
                return FakeCodex.Run(args);
            case "aguardar-bootstrap-contido" when OperatingSystem.IsLinux():
                return await LeituraDeCotaContidaDoProbe.AguardarBootstrapAsync(args[1]);
            case "ler-cota-contida" when OperatingSystem.IsLinux():
                return await LeituraDeCotaContidaDoProbe.RunAsync(args);
            case "processador-da-fila":
                return await ProcessadorDaFilaDoProbe.RunAsync(args);
            default:
                return 2;
        }
    }
}
