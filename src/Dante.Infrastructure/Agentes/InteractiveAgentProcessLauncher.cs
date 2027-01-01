using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using Dante.Domain.Agentes;
using Microsoft.Extensions.Logging;

namespace Dante.Infrastructure.Agentes;

// Legado movido do Worker na #167: o nome em inglês fica até a migração explícita (AD-38).
public sealed class AgentProcessStartException(string message, Exception? innerException = null)
    : Exception(message, innerException);

// Starts long-lived agent processes for interactive sessions; one-shot jobs keep using AgentProcessExecutor.
// Com SandboxDeSo (#341), um pedido com Sandbox roda o processo inteiro da CLI em bubblewrap dentro do scope estrito da
// AD-63; sem ele, ou em compatibilidade, o pedido é recusado. O pedido sem Sandbox segue o caminho de sempre.
public sealed class InteractiveAgentProcessLauncher(IAgentExecutableResolver executableResolver, OpcoesContencaoAgentes? opcoes = null,
    ILogger<InteractiveAgentProcessLauncher>? logger = null, Sandbox.SandboxDeSo? sandbox = null)
    : IInteractiveAgentProcessLauncher
{
    public bool SuportaSandboxDeSo(AgentKind agente) => OperatingSystem.IsLinux() && sandbox?.Suporta(agente) == true &&
        (opcoes ?? OpcoesContencaoAgentes.DoAmbiente()).Modo == ModoContencaoAgentes.Estrito;

    public bool SuportaEscritaIsoladaNoSandbox(AgentKind agente) =>
        OperatingSystem.IsLinux() && SuportaSandboxDeSo(agente) && sandbox!.SuportaEscritaIsolada(agente);

    public string? InstrucoesDoProjetoNoSandbox(AgentKind agente, string projeto) =>
        OperatingSystem.IsLinux() && SuportaSandboxDeSo(agente) ? sandbox!.InstrucoesDoProjeto(projeto) : null;

    // The structured protocols are UTF-8 JSONL; no BOM may precede the first line written to stdin.
    private static readonly Encoding Utf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);

    public async Task<InteractiveAgentProcess> StartAsync(
        AgentProcessRequest request,
        Func<string, string>? redactOutput = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(request.Arguments);
        cancellationToken.ThrowIfCancellationRequested();

        if (request.Sandbox is not null) return await IniciarNoSandboxAsync(request, redactOutput, cancellationToken);

        if (!AgentProcessStartInfo.TryCreate(request, executableResolver, out var startInfo, out var error))
        {
            throw new AgentProcessStartException(error);
        }

        startInfo.RedirectStandardInput = true;
        startInfo.StandardInputEncoding = Utf8;
        startInfo.StandardOutputEncoding = Utf8;
        startInfo.StandardErrorEncoding = Utf8;

        var modo = (opcoes ?? OpcoesContencaoAgentes.DoAmbiente()).Modo;
        if (!Enum.IsDefined(modo)) throw new AgentProcessStartException("Modo de contenção inválido.");
        if (modo == ModoContencaoAgentes.Estrito)
        {
            ExigirPlataformaEstrita(OperatingSystem.IsLinux());
            ProcessoContido contido;
            try
            {
                contido = await ContencaoSystemd.IniciarAsync(startInfo, cancellationToken);
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception exception)
            {
                throw new AgentProcessStartException("Contenção estrita indisponível; agente não foi liberado sem contenção.", exception);
            }
            return new InteractiveAgentProcess(contido.Processo, redactOutput, contido: contido);
        }

        logger?.LogWarning("Modo compatibilidade de processos habilitado explicitamente; descendentes entre snapshots podem sobreviver.");
        var process = new Process { StartInfo = startInfo };
        try
        {
            if (!process.Start())
            {
                throw new AgentProcessStartException("Agent process could not be started.");
            }
        }
        catch (Exception exception) when (exception is Win32Exception or IOException or UnauthorizedAccessException)
        {
            process.Dispose();
            throw new AgentProcessStartException($"Agent process could not be started: {exception.Message}", exception);
        }
        catch
        {
            process.Dispose();
            throw;
        }

        return new InteractiveAgentProcess(process, redactOutput);
    }

    private async Task<InteractiveAgentProcess> IniciarNoSandboxAsync(AgentProcessRequest request, Func<string, string>? redactOutput,
        CancellationToken cancellationToken)
    {
        if (sandbox is null)
            throw new AgentProcessStartException("Sandbox de SO pedido, mas não configurado neste lançador; sessão recusada.");
        var modo = (opcoes ?? OpcoesContencaoAgentes.DoAmbiente()).Modo;
        // O sandbox depende do scope exclusivo da AD-63 (prazo, memória, tarefas e parada da árvore): sem fallback.
        if (modo != ModoContencaoAgentes.Estrito)
            throw new AgentProcessStartException("Sandbox de SO exige a contenção estrita; o modo compatibilidade é recusado.");
        if (!OperatingSystem.IsLinux()) throw new AgentProcessStartException("Sandbox de SO disponível apenas em Linux.");
        var modelo = new ProcessStartInfo
        {
            RedirectStandardInput = true, StandardInputEncoding = Utf8, StandardOutputEncoding = Utf8, StandardErrorEncoding = Utf8
        };
        var contido = await sandbox.IniciarAsync(request, modelo, cancellationToken);
        return new InteractiveAgentProcess(contido.Processo, redactOutput, contido: contido);
    }

    internal static void ExigirPlataformaEstrita(bool linux)
    {
        if (!linux)
            throw new AgentProcessStartException("Contenção estrita disponível apenas em Linux. Backend Windows removido desta entrega; nenhum fallback automático será usado.");
    }

}
