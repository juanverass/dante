using Microsoft.Extensions.Logging;

namespace Dante.Infrastructure.Uso;

// Os valores fazem parte do esquema consumido pelo coletor D2.
internal enum MetodoRpcDeCota { Nenhum = 0, Initialize = 1, Initialized = 2, AccountRead = 3, RateLimitsRead = 4 }
internal enum ResultadoRpcDeCota
{
    Emitido = 1, RespostaAceita = 2, RespostaDeErro = 3, RespostaInvalida = 4,
    FalhaDeEmissao = 5, Timeout = 6, Cancelado = 7, Falhou = 8, Concluido = 9
}

internal static partial class EvidenciaRpcDeCota
{
    [LoggerMessage(EventId = 383, Level = LogLevel.Information,
        Message = "DANTE_COTA_RPC_V1 {Leitura:N} {Emissor} {Pid} {Inicio} {Monotonico} {Ordem} {Metodo} {Resultado}")]
    private static partial void Evento(ILogger logger, Guid leitura, int emissor, int pid, long inicio,
        long monotonico, int ordem, int metodo, int resultado);

    public static void Registrar(ILogger? logger, Guid leitura, int emissor, int pid, long inicio,
        long monotonico, int ordem, int metodo, int resultado)
    {
        if (logger is not null) Evento(logger, leitura, emissor, pid, inicio, monotonico, ordem, metodo, resultado);
    }
}
