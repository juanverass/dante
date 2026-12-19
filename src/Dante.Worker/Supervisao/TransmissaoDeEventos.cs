using System.Globalization;
using Dante.Application.Execucoes;
using Dante.Application.Supervisao;
using Dante.Worker.Execucoes;
using static Dante.Worker.Supervisao.ArgumentosDaSupervisao;

namespace Dante.Worker.Supervisao;

// Eventos ao vivo pela supervisão local (#410, AD-135): "eventos [cursor]" mantém a conexão e envia quadros a partir do
// cursor. Cada quadro é uma resposta comum do protocolo com { cursor, eventos }; sem novidade, o quadro vazio é o sinal
// de vida. Quem lê é o leitor da Application, numa unidade de trabalho nova a cada volta, só com eventos do dono.
// Acorda pelo sinal da fila (LISTEN dante_fila e sinais deste processo) ou pelo intervalo; nada aqui segura o Worker:
// a conexão é só leitura, e o socket desconecta quem não consome os quadros.
internal sealed class TransmissaoDeEventos(
    IServiceScopeFactory escopos,
    SinalDaFila sinal,
    IdentidadesDoHost? identidades = null,
    ILogger<TransmissaoDeEventos>? logger = null)
{
    internal const string Comando = "eventos";
    internal const string Indisponivel = "Eventos ao vivo indisponíveis. Consulte o estado pelos comandos de leitura.";
    private readonly IdentidadesDoHost identidades = identidades ?? IdentidadesDoHost.Nenhuma;

    internal TimeSpan Intervalo { get; init; } = TimeSpan.FromSeconds(1);
    internal TimeSpan Batimento { get; init; } = TimeSpan.FromSeconds(10);

    // Nulo: encerrada pelo desligamento. Senão, o último quadro (recusa) antes de fechar.
    internal async Task<RespostaDaSupervisao?> TransmitirAsync(uint uid, string[] argumentos,
        Func<RespostaDaSupervisao, CancellationToken, Task> escrever, CancellationToken token)
    {
        long? inicial = null;
        if (argumentos.Length > 1) return Recusar("Use eventos [cursor].", 2);
        if (argumentos is [var texto])
        {
            if (!long.TryParse(texto, NumberStyles.None, CultureInfo.InvariantCulture, out var valor))
                return Recusar("Cursor de eventos inválido.", 2);
            inicial = valor;
        }
        // O mesmo ponto de identidade dos comandos (AD-106): o UID conferido pelo socket vira o dono canônico.
        var dono = identidades.Resolver(CatalogoDaSupervisao.Canal, uid);
        CursorDeEventos cursor;
        try
        {
            cursor = inicial is { } valor ? new(valor) : await LerAsync(s => s.InicioAsync(token));
        }
        catch (Exception erro) when (!token.IsCancellationRequested)
        {
            return Falhou(erro);
        }

        var ultimoQuadro = long.MinValue;
        while (!token.IsCancellationRequested)
        {
            // Pego antes da leitura: um sinal durante ela não se perde.
            var sinalizado = sinal.ProximoSinal;
            LoteDeEventosAoVivoDto lote;
            try
            {
                lote = await LerAsync(s => s.LerAsync(dono, cursor, token));
            }
            catch (Exception erro) when (!token.IsCancellationRequested)
            {
                // Sem banco não há o que transmitir: recusa e fecha, sem alternativa silenciosa; o cliente volta a consultar.
                return Falhou(erro);
            }
            cursor = lote.Cursor;
            if (lote.Eventos.Count > 0 || ultimoQuadro == long.MinValue ||
                Environment.TickCount64 - ultimoQuadro >= Batimento.TotalMilliseconds)
            {
                await escrever(Ok(new { Cursor = cursor.Sequencia, lote.Eventos }), token);
                ultimoQuadro = Environment.TickCount64;
            }
            if (lote.HaMais) continue;
            await Task.WhenAny(sinalizado, Task.Delay(Intervalo, token));
        }
        return null;
    }

    private async Task<T> LerAsync<T>(Func<IEventosAoVivoAppService, Task<T>> leitura)
    {
        await using var escopo = escopos.CreateAsyncScope();
        return await leitura(escopo.ServiceProvider.GetRequiredService<IEventosAoVivoAppService>());
    }

    private RespostaDaSupervisao Falhou(Exception erro)
    {
        // Exceptions do provider podem conter dados de conexão: só o tipo vai para o log.
        logger?.LogWarning("Eventos ao vivo indisponíveis ({Tipo}).", erro.GetType().Name);
        return Recusar(Indisponivel);
    }
}
