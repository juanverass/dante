using System.Text.Json;
using Dante.Application.Supervisao;

namespace Dante.Cli.Painel;

// Conexão de eventos ao vivo do painel (#410, AD-135). Roda em segundo plano e só levanta sinais: houve evento novo, a conexão
// está viva ou caiu. Quem consulta e desenha continua sendo o painel. Ao cair, reconecta com o último cursor recebido, então
// nenhum evento se perde nem se repete entre uma conexão e outra.
public sealed class EventosDoPainel(
    Func<string[], Func<JsonElement, CancellationToken, Task>, CancellationToken, Task<RespostaDaSupervisao>> acompanhar,
    TimeSpan? esperaParaReconectar = null)
{
    private readonly TimeSpan espera = esperaParaReconectar ?? TimeSpan.FromSeconds(3);
    private long cursor = -1;
    private int vivo;
    private int novidade;

    // Ligada desde o primeiro quadro de uma conexão até ela cair. Só aqui o painel deixa de consultar a cada poucos segundos.
    public bool AoVivo => Volatile.Read(ref vivo) == 1;

    // Último cursor recebido; nulo antes do primeiro quadro.
    public long? Cursor => Interlocked.Read(ref cursor) is var c and >= 0 ? c : null;

    // Verdadeiro uma vez depois de cada evento recebido (ou de cada reconexão): o painel consulta de novo.
    public bool ConsumirNovidade() => Interlocked.Exchange(ref novidade, 0) == 1;

    public async Task ExecutarAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                await acompanhar(Cursor is { } c ? [c.ToString(System.Globalization.CultureInfo.InvariantCulture)] : [],
                    ReceberAsync, cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                Cair();
                return;
            }
            catch (Exception) when (!cancellationToken.IsCancellationRequested)
            {
                // Caída, recusa ou quadro inválido: o painel volta à consulta periódica até a próxima conexão. Nada daqui
                // derruba o painel.
            }
            Cair();
            try
            {
                await Task.Delay(espera, cancellationToken);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    internal void Cair()
    {
        Volatile.Write(ref vivo, 0);
    }

    internal Task ReceberAsync(JsonElement quadro, CancellationToken cancellationToken)
    {
        if (quadro.ValueKind != JsonValueKind.Object || !quadro.TryGetProperty("cursor", out var valor) ||
            !valor.TryGetInt64(out var recebido) || recebido < 0)
            throw new InvalidDataException("Quadro de eventos sem cursor.");
        var eventos = quadro.TryGetProperty("eventos", out var lista) && lista.ValueKind == JsonValueKind.Array
            ? lista.GetArrayLength() : 0;
        // O primeiro quadro de cada conexão também é novidade: o que mudou enquanto ela estava fora não veio por evento.
        if (Interlocked.Exchange(ref vivo, 1) == 0 || eventos > 0) Volatile.Write(ref novidade, 1);
        Interlocked.Exchange(ref cursor, recebido);
        return Task.CompletedTask;
    }
}
