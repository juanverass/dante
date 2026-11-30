using Dante.Infrastructure.Agentes.Sandbox;

namespace Dante.Worker.Sessions;

// Reconciliação do sandbox de SO na inicialização (#343), só quando o Worker compôs o sandbox. Sem --die-with-parent
// (AD-78), o scope de uma sessão pode sobreviver à queda do Worker até o prazo do perfil: aqui, antes de a fila
// reivindicar qualquer trabalho, os scopes cujo estado ficou sem dono são parados e os estados removidos
// (SandboxDeSo.RecuperarAsync). A mesma reconciliação roda antes de cada lançamento. Falha não impede a inicialização:
// fica no log e a próxima passada tenta de novo; o scope continua limitado pelo RuntimeMaxSec do perfil.
[System.Runtime.Versioning.SupportedOSPlatform("linux")]
public sealed class RecuperacaoDoSandboxDeSo(SandboxDeSo sandbox, ILogger<RecuperacaoDoSandboxDeSo> logger) : IHostedService
{
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        try
        {
            var relatorio = await sandbox.RecuperarAsync(cancellationToken);
            logger.LogInformation(
                "Sandbox de SO na inicialização: {Parados} scope(s) sem dono parado(s), {Falhas} não parado(s), " +
                "{Removidos} estado(s) removido(s){Adiada}.", relatorio.ScopesParados.Count, relatorio.ScopesNaoParados.Count,
                relatorio.EstadosRemovidos.Count, relatorio.ListagemIndisponivel ? " (listagem do systemd indisponível: adiada)" : "");
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(exception, "Reconciliação do sandbox de SO adiada.");
        }
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
