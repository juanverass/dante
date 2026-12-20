using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Dante.Application.Execucoes;
using Dante.Infrastructure.AcessoWeb;
using Microsoft.Extensions.Primitives;

namespace Dante.WebApi.EventosWeb;

// Filtro de uma conexão (#418, AD-138): só estreita o que o dono já pode ver. O dono vem da sessão e do host, nunca da
// requisição; nenhum parâmetro alarga a leitura.
public sealed partial record FiltroDeEventosWeb(string? Projeto, int? Demanda)
{
    // O projeto do evento é o alias congelado no contexto, no formato do cadastro de repositórios (@ e o nome, gravado em
    // minúsculas); a comparação ainda ignora maiúsculas para tolerar um contexto antigo.
    public bool Aceita(EventoAoVivoDto evento) =>
        (Projeto is null || string.Equals(evento.Projeto, Projeto, StringComparison.OrdinalIgnoreCase)) &&
        (Demanda is null || evento.Demanda == Demanda);

    // Só projeto (alias) e demanda (número da Issue), cada um no máximo uma vez. Qualquer outro parâmetro, repetido ou fora
    // da forma recusa a conexão (400), em vez de ser ignorado. O alias segue o formato do cadastro de repositórios
    // (RepositoryRegistry): @, uma letra e depois letras, números ou _; o @ pode vir omitido e é acrescentado, e o valor é
    // normalizado para minúsculas, como o cadastro grava. A forma vale para o valor inteiro, até o último caractere: o
    // alias é ancorado em \A e \z (o $ do .NET aceitaria uma quebra de linha final) e o número é conferido dígito a dígito
    // antes da conversão (int.TryParse descarta NUL final mesmo com NumberStyles.None).
    public static FiltroDeEventosWeb? Ler(IQueryCollection consulta)
    {
        string? projeto = null;
        int? demanda = null;
        foreach (var (chave, valores) in consulta)
        {
            if (valores.Count != 1 || valores[0] is not { } valor) return null;
            switch (chave)
            {
                case "projeto" when Alias().IsMatch(valor):
                    projeto = (valor.StartsWith('@') ? valor : "@" + valor).ToLowerInvariant();
                    break;
                case "demanda" when FormaDosEventosWeb.TentarLerNumero(valor, out var numero) && numero is > 0 and <= int.MaxValue:
                    demanda = (int)numero;
                    break;
                default:
                    return null;
            }
        }
        return new(projeto, demanda);
    }

    [GeneratedRegex(@"\A@?[A-Za-z][A-Za-z0-9_]{0,99}\z", RegexOptions.CultureInvariant)]
    private static partial Regex Alias();
}

// Forma dos números recebidos pela web (demanda e Last-Event-ID): só dígitos ASCII, de ponta a ponta, sem sinal, espaço,
// separador nem caractere final que a conversão do .NET toleraria (NUL); depois, o valor precisa caber em long.
internal static class FormaDosEventosWeb
{
    public static bool TentarLerNumero(string? valor, out long numero)
    {
        numero = 0;
        if (string.IsNullOrEmpty(valor) || valor.Length > 19) return false;
        foreach (var caractere in valor)
            if (caractere is < '0' or > '9') return false;
        return long.TryParse(valor, NumberStyles.None, CultureInfo.InvariantCulture, out numero);
    }
}

// Eventos em tempo real da web (#418, AD-138): GET /api/web/v1/eventos em text/event-stream, atrás da mesma conferência da
// sessão da AD-136 (limite por origem, HTTPS ou loopback, sessão pelo cookie). Quadros:
//   retry: <ms>                                      uma vez, no início
//   id: <seq>   event: evento        data: {...}     evento do dono que passa no filtro
//   id: <seq>   event: vivo          data: {cursor}  sinal de vida; o id avança o Last-Event-ID mesmo sem evento
//   event: recarregar | indisponivel | sessao-encerrada   último quadro antes de fechar
// O id é a sequência global do ledger. Reconectar com Last-Event-ID retoma do histórico do leitor único sem perder nem
// repetir; um id antigo demais (ou que não é deste ledger) recebe "recarregar". O cliente recarrega o estado e abre uma
// conexão nova sem Last-Event-ID, que começa no ponto atual.
public static class TransmissaoDeEventosWeb
{
    public const string Caminho = "/eventos";
    public const string CabecalhoDoUltimo = "Last-Event-ID";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() }
    };

    // Recusas antes de abrir o fluxo; depois de aberto, o fim vem como quadro.
    public static async Task TransmitirAsync(HttpContext contexto, string sessao, DistribuidorDeEventosWeb distribuidor,
        CofreDoAcessoWeb cofre, OpcoesDosEventosWeb opcoes, ILogger auditoria, CancellationToken parada)
    {
        var filtro = FiltroDeEventosWeb.Ler(contexto.Request.Query);
        if (filtro is null || !TentarLerUltimo(contexto.Request.Headers[CabecalhoDoUltimo], out var ultimo))
        {
            await Results.Problem(statusCode: StatusCodes.Status400BadRequest).ExecuteAsync(contexto);
            return;
        }
        if (!distribuidor.Reservar(sessao))
        {
            auditoria.LogWarning("Acesso web: sessão {Sessao} acima do limite de conexões de eventos.", sessao);
            await Results.Problem(statusCode: StatusCodes.Status429TooManyRequests).ExecuteAsync(contexto);
            return;
        }
        using var ligado = CancellationTokenSource.CreateLinkedTokenSource(contexto.RequestAborted, parada);
        var fora = ligado.Token;
        // A sessão é conferida no arquivo do host por um vigia próprio, desde antes da partida do leitor e independente do
        // laço: nem a espera inicial, nem uma escrita lenta, nem uma sequência de lotes cheios adiam a conferência.
        // Revogada (pela web ou pela CLI), expirada ou sem como conferir, ele cancela o fluxo.
        using var encerrada = CancellationTokenSource.CreateLinkedTokenSource(fora);
        var vigia = VigiarAsync(cofre, sessao, opcoes.ConferenciaDaSessao, encerrada, fora);
        var token = encerrada.Token;
        var aberto = false;
        var escrita = new EstadoDaEscrita();
        try
        {
            PartidaDoLeitorWeb partida;
            try
            {
                partida = await distribuidor.IniciarAsync(token);
            }
            catch (EventosWebIndisponiveisException)
            {
                auditoria.LogWarning("Acesso web: eventos indisponíveis (sem dono web configurado ou sem banco); conexão recusada.");
                await Results.Problem(statusCode: StatusCodes.Status503ServiceUnavailable).ExecuteAsync(contexto);
                return;
            }

            contexto.Response.StatusCode = StatusCodes.Status200OK;
            contexto.Response.ContentType = "text/event-stream; charset=utf-8";
            contexto.Response.Headers.CacheControl = "no-store";
            contexto.Response.Headers["X-Accel-Buffering"] = "no";
            aberto = true;
            await LacoAsync(contexto, partida, filtro, ultimo ?? distribuidor.Cursor, distribuidor, opcoes, auditoria,
                escrita, token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            if (!fora.IsCancellationRequested)
                await SessaoEncerradaAsync(contexto, sessao, aberto, escrita, opcoes, auditoria, fora);
            // Senão, o cliente saiu ou o host está parando.
        }
        catch (PrazoDeEscritaEsgotadoException)
        {
            auditoria.LogWarning("Acesso web: conexão de eventos da sessão {Sessao} encerrada por não consumir os quadros.",
                sessao);
            contexto.Abort();
        }
        finally
        {
            await encerrada.CancelAsync();
            await vigia;
            distribuidor.Liberar(sessao);
        }
    }

    // A sessão acabou com o fluxo em andamento. Antes de abrir: 401. Aberto e entre quadros: "sessao-encerrada" com o
    // prazo da conferência e fecha. No meio de uma escrita: o quadro ficou pela metade, então a conexão é abortada.
    private static async Task SessaoEncerradaAsync(HttpContext contexto, string sessao, bool aberto, EstadoDaEscrita escrita,
        OpcoesDosEventosWeb opcoes, ILogger auditoria, CancellationToken fora)
    {
        auditoria.LogInformation("Acesso web: sessão {Sessao} encerrada; fluxo de eventos fechado.", sessao);
        if (!aberto)
        {
            await Results.Problem(statusCode: StatusCodes.Status401Unauthorized).ExecuteAsync(contexto);
            return;
        }
        if (escrita.Interrompida)
        {
            contexto.Abort();
            return;
        }
        var quadros = new StringBuilder();
        Quadro(quadros, null, "sessao-encerrada", "{}");
        try
        {
            await EscreverAsync(contexto, quadros, opcoes.ConferenciaDaSessao, escrita, fora);
        }
        catch (Exception erro) when (erro is PrazoDeEscritaEsgotadoException or OperationCanceledException)
        {
            contexto.Abort();
        }
    }

    private static async Task VigiarAsync(CofreDoAcessoWeb cofre, string sessao, TimeSpan intervalo,
        CancellationTokenSource encerrada, CancellationToken fora)
    {
        var token = encerrada.Token;
        try
        {
            while (true)
            {
                await Task.Delay(intervalo, token);
                if (fora.IsCancellationRequested) return;
                // O arquivo do host é lido fora da thread do pedido.
                if (!await Task.Run(() => SessaoAtiva(cofre, sessao), CancellationToken.None))
                {
                    await encerrada.CancelAsync();
                    return;
                }
            }
        }
        catch (OperationCanceledException)
        {
            // O fluxo acabou.
        }
    }

    private static async Task LacoAsync(HttpContext contexto, PartidaDoLeitorWeb partida, FiltroDeEventosWeb filtro,
        long posicao, DistribuidorDeEventosWeb distribuidor, OpcoesDosEventosWeb opcoes, ILogger auditoria,
        EstadoDaEscrita escrita, CancellationToken token)
    {
        var quadros = new StringBuilder();
        quadros.Append("retry: ").Append(((long)opcoes.Reconexao.TotalMilliseconds).ToString(CultureInfo.InvariantCulture))
            .Append("\n\n");
        var ultimoQuadro = long.MinValue;
        while (true)
        {
            token.ThrowIfCancellationRequested();
            var leitura = distribuidor.Ler(partida, posicao, opcoes.TamanhoDoLote);
            if (leitura.Situacao != SituacaoDaLeituraWeb.Ok)
            {
                var recarregar = leitura.Situacao == SituacaoDaLeituraWeb.Recarregar;
                if (recarregar)
                    auditoria.LogInformation("Acesso web: cursor {Cursor} fora do histórico; cliente instruído a recarregar.",
                        posicao);
                Quadro(quadros, null, recarregar ? "recarregar" : "indisponivel", "{}");
                await EscreverAsync(contexto, quadros, opcoes.PrazoDeEscrita, escrita, token);
                return;
            }

            var enviou = false;
            foreach (var evento in leitura.Eventos.Where(filtro.Aceita))
            {
                Quadro(quadros, evento.Sequencia, "evento", JsonSerializer.Serialize(evento, Json));
                enviou = true;
            }
            var agora = Environment.TickCount64;
            if (!enviou && (ultimoQuadro == long.MinValue || agora - ultimoQuadro >= (long)opcoes.Batimento.TotalMilliseconds))
                Quadro(quadros, leitura.Cursor, "vivo",
                    "{\"cursor\":" + leitura.Cursor.ToString(CultureInfo.InvariantCulture) + "}");
            if (quadros.Length > 0)
            {
                await EscreverAsync(contexto, quadros, opcoes.PrazoDeEscrita, escrita, token);
                ultimoQuadro = Environment.TickCount64;
            }
            posicao = leitura.Cursor;
            if (leitura.Eventos.Count == opcoes.TamanhoDoLote) continue;

            var ate = ultimoQuadro + (long)opcoes.Batimento.TotalMilliseconds;
            var espera = TimeSpan.FromMilliseconds(Math.Max(1, ate - Environment.TickCount64));
            await Task.WhenAny(leitura.Avanco, Task.Delay(espera, token));
        }
    }

    private static bool SessaoAtiva(CofreDoAcessoWeb cofre, string sessao)
    {
        try
        {
            return cofre.Listar().Any(s => string.Equals(s.Id, sessao, StringComparison.Ordinal));
        }
        catch (AcessoWebIndisponivelException)
        {
            // Sem como conferir a sessão, o fluxo não continua.
            return false;
        }
    }

    private static void Quadro(StringBuilder quadros, long? id, string tipo, string dados)
    {
        if (id is { } valor) quadros.Append("id: ").Append(valor.ToString(CultureInfo.InvariantCulture)).Append('\n');
        quadros.Append("event: ").Append(tipo).Append('\n').Append("data: ").Append(dados).Append("\n\n");
    }

    // Cada quadro tem o prazo dado; cancelado no meio (sessão encerrada), a escrita fica marcada como interrompida.
    private static async Task EscreverAsync(HttpContext contexto, StringBuilder quadros, TimeSpan prazoDeEscrita,
        EstadoDaEscrita escrita, CancellationToken token)
    {
        var bytes = Encoding.UTF8.GetBytes(quadros.ToString());
        quadros.Clear();
        using var prazo = CancellationTokenSource.CreateLinkedTokenSource(token);
        prazo.CancelAfter(prazoDeEscrita);
        escrita.Interrompida = true;
        try
        {
            await contexto.Response.Body.WriteAsync(bytes, prazo.Token);
            await contexto.Response.Body.FlushAsync(prazo.Token);
            escrita.Interrompida = false;
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new PrazoDeEscritaEsgotadoException();
        }
    }

    // Ausente ou vazio: começa no ponto atual. Presente: um único número inteiro não negativo.
    private static bool TentarLerUltimo(StringValues valores, out long? ultimo)
    {
        ultimo = null;
        if (valores.Count == 0 || (valores.Count == 1 && string.IsNullOrEmpty(valores[0]))) return true;
        if (valores.Count != 1 ||
            !FormaDosEventosWeb.TentarLerNumero(valores[0], out var valor))
            return false;
        ultimo = valor;
        return true;
    }

    private sealed class EstadoDaEscrita
    {
        public bool Interrompida;
    }

    private sealed class PrazoDeEscritaEsgotadoException() : Exception("Prazo de escrita esgotado.");
}
