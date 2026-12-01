using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;

namespace Dante.Infrastructure.Agentes;

// Legado movido do Worker na #167: o nome em inglês fica até a migração explícita (AD-38).
// Shared by the one-shot executor and interactive processes: fixed executable, ArgumentList, no shell,
// and the same environment policy (PoliticaDeAmbienteDosAgentes, #348) for every mode.
internal static class AgentProcessStartInfo
{
    public static bool TryCreate(
        AgentProcessRequest request,
        IAgentExecutableResolver executableResolver,
        [NotNullWhen(true)] out ProcessStartInfo? startInfo,
        [NotNullWhen(false)] out string? error)
    {
        startInfo = null;
        // Quem pede sandbox de SO não pode cair no lançamento comum, nem no executor one-shot (#341).
        if (request.Sandbox is not null)
        {
            error = "Sessão com sandbox de SO só pode ser iniciada pelo lançador com sandbox configurado; recusada.";
            return false;
        }
        if (!Path.IsPathFullyQualified(request.WorkingDirectory) ||
            !Directory.Exists(request.WorkingDirectory))
        {
            error = "Working directory does not exist or is not absolute.";
            return false;
        }

        var executable = executableResolver.Resolve(request.Agent);
        if (executable is null)
        {
            error = $"{request.Agent} executable is unavailable. Install it and add its native binary to PATH.";
            return false;
        }

        startInfo = new ProcessStartInfo
        {
            FileName = executable,
            WorkingDirectory = request.WorkingDirectory,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };

        // Política única de ambiente (#348): em todo modo — General, Repository com ou sem bindings, one-shot ou
        // interativo — o agente recebe só a allowlist do host, a chave do próprio provedor e os bindings permitidos.
        // Nada mais do Worker é herdado; binding de nome reservado é descartado e binding cujo valor carrega uma
        // credencial reservada do host recusa o lançamento.
        var host = startInfo.Environment.ToDictionary(par => par.Key, par => par.Value,
            OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        if (!PoliticaDeAmbienteDosAgentes.TryMontar(request.Agent, host, request.EnvironmentVariables, out var ambiente,
                out var recusa))
        {
            startInfo = null;
            error = recusa!;
            return false;
        }
        startInfo.Environment.Clear();
        foreach (var (name, value) in ambiente) startInfo.Environment[name] = value;

        foreach (var argument in request.Arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        error = null;
        return true;
    }
}
