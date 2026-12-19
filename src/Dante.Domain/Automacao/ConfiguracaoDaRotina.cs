using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Dante.Domain.Automacao;

// O que uma versão de rotina define (AD-118), já normalizado e validado no que não depende de outros módulos: projeto
// operacional, destinatário (agente ou equipe), modelo da demanda, gatilho, limites e política de atraso. Projeto e
// destinatário são Ids de outro módulo, conferidos por quem dispara (#427). A recusa de credencial no modelo é da
// Application. O hash é o SHA-256 do JSON canônico (chaves em ordem fixa, listas ordenadas, enums pelo nome, instantes
// em UTC, formato versionado), como na AD-69: duas configurações iguais têm o mesmo hash em qualquer máquina.
public sealed class ConfiguracaoDaRotina
{
    public const int VersaoDoFormato = 1;
    public const int TamanhoMaximoDoTitulo = 200;
    public const int TamanhoMaximoDasInstrucoes = 8000;
    public const int MaximoDeExecucoesPorDia = GatilhoDaRotina.MaximoDeHorarios;
    public const int MaximoDeVagas = 10;

    private const string FormatoDoHorario = "HH\\:mm";
    private const string FormatoDoInstante = "yyyy-MM-dd'T'HH:mm:ss'Z'";

    public ConfiguracaoDaRotina(Guid idProjetoOperacional, TipoDeDestinatario tipoDoDestinatario, Guid idDestinatario,
        ModeloDaDemanda modelo, GatilhoDaRotina gatilho, LimitesDaRotina limites, PoliticaDeAtraso politicaDeAtraso)
    {
        ArgumentNullException.ThrowIfNull(modelo);
        ArgumentNullException.ThrowIfNull(gatilho);
        ArgumentNullException.ThrowIfNull(limites);
        if (idProjetoOperacional == Guid.Empty)
            throw new ArgumentException("A rotina precisa de um projeto operacional.", nameof(idProjetoOperacional));
        if (!Enum.IsDefined(tipoDoDestinatario))
            throw new ArgumentOutOfRangeException(nameof(tipoDoDestinatario), "Destinatário inválido.");
        if (idDestinatario == Guid.Empty)
            throw new ArgumentException("A rotina precisa de um destinatário (agente ou equipe).", nameof(idDestinatario));
        if (!Enum.IsDefined(politicaDeAtraso))
            throw new ArgumentOutOfRangeException(nameof(politicaDeAtraso), "Política de atraso inválida.");
        IdProjetoOperacional = idProjetoOperacional;
        TipoDoDestinatario = tipoDoDestinatario;
        IdDestinatario = idDestinatario;
        Modelo = new ModeloDaDemanda(Texto(modelo.Titulo, TamanhoMaximoDoTitulo, "Título da demanda", linhaUnica: true),
            Texto(modelo.Instrucoes, TamanhoMaximoDasInstrucoes, "Instruções da demanda", linhaUnica: false));
        Gatilho = gatilho;
        Limites = NormalizarLimites(limites, gatilho);
        PoliticaDeAtraso = politicaDeAtraso;
    }

    public Guid IdProjetoOperacional { get; }
    public TipoDeDestinatario TipoDoDestinatario { get; }
    public Guid IdDestinatario { get; }
    public ModeloDaDemanda Modelo { get; }
    public GatilhoDaRotina Gatilho { get; }
    public LimitesDaRotina Limites { get; }
    public PoliticaDeAtraso PoliticaDeAtraso { get; }

    public string JsonCanonico()
    {
        using var buffer = new MemoryStream();
        using (var json = new Utf8JsonWriter(buffer))
        {
            json.WriteStartObject();
            json.WriteString("formato", VersaoDoFormato.ToString(CultureInfo.InvariantCulture));
            json.WriteString("atraso", PoliticaDeAtraso.ToString());
            json.WriteStartObject("destinatario");
            json.WriteString("id", IdDestinatario.ToString("D"));
            json.WriteString("tipo", TipoDoDestinatario.ToString());
            json.WriteEndObject();
            json.WriteStartObject("gatilho");
            json.WriteStartArray("dias");
            foreach (var dia in Gatilho.Dias) json.WriteStringValue(dia.ToString());
            json.WriteEndArray();
            if (Gatilho.FimDaJanela is { } fim) json.WriteString("fimDaJanela", fim.ToString(FormatoDoHorario, CultureInfo.InvariantCulture));
            json.WriteString("fuso", Gatilho.Fuso);
            json.WriteStartArray("horarios");
            foreach (var horario in Gatilho.Horarios)
                json.WriteStringValue(horario.ToString(FormatoDoHorario, CultureInfo.InvariantCulture));
            json.WriteEndArray();
            if (Gatilho.InicioDaJanela is { } inicio)
                json.WriteString("inicioDaJanela", inicio.ToString(FormatoDoHorario, CultureInfo.InvariantCulture));
            if (Gatilho.IntervaloEmMinutos is { } intervalo) json.WriteNumber("intervaloEmMinutos", intervalo);
            json.WriteString("tipo", Gatilho.Tipo.ToString());
            json.WriteEndObject();
            json.WriteStartObject("limites");
            json.WriteNumber("custoEmVagas", Limites.CustoEmVagas);
            json.WriteNumber("execucoesPorDia", Limites.ExecucoesPorDia);
            if (Limites.ValidaAte is { } validaAte)
                json.WriteString("validaAte", validaAte.UtcDateTime.ToString(FormatoDoInstante, CultureInfo.InvariantCulture));
            else json.WriteNull("validaAte");
            json.WriteEndObject();
            json.WriteStartObject("modelo");
            json.WriteString("instrucoes", Modelo.Instrucoes);
            json.WriteString("titulo", Modelo.Titulo);
            json.WriteEndObject();
            json.WriteString("projeto", IdProjetoOperacional.ToString("D"));
            json.WriteEndObject();
        }
        return Encoding.UTF8.GetString(buffer.ToArray());
    }

    public string Hash() => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(JsonCanonico())));

    // Reconstrói a configuração do JSON gravado, pelas mesmas validações. Formato desconhecido, campo ausente ou valor
    // inválido falham (ArgumentException, JsonException, FormatException, KeyNotFoundException ou InvalidOperationException).
    public static ConfiguracaoDaRotina Ler(string json)
    {
        ArgumentNullException.ThrowIfNull(json);
        using var documento = JsonDocument.Parse(json);
        var raiz = documento.RootElement;
        if (raiz.GetProperty("formato").GetString() != VersaoDoFormato.ToString(CultureInfo.InvariantCulture))
            throw new FormatException("Formato de configuração de rotina desconhecido.");
        var gatilho = raiz.GetProperty("gatilho");
        var tipo = Enum.Parse<TipoDeGatilho>(gatilho.GetProperty("tipo").GetString()!);
        var dias = new List<DayOfWeek>();
        foreach (var dia in gatilho.GetProperty("dias").EnumerateArray()) dias.Add(Enum.Parse<DayOfWeek>(dia.GetString()!));
        var horarios = new List<TimeOnly>();
        foreach (var horario in gatilho.GetProperty("horarios").EnumerateArray()) horarios.Add(Horario(horario.GetString()));
        var lido = new GatilhoDaRotina(tipo, gatilho.GetProperty("fuso").GetString()!, dias,
            tipo == TipoDeGatilho.Agenda ? horarios : horarios.Count == 0 ? null : horarios,
            gatilho.TryGetProperty("intervaloEmMinutos", out var intervalo) ? intervalo.GetInt32() : null,
            gatilho.TryGetProperty("inicioDaJanela", out var inicio) ? Horario(inicio.GetString()) : null,
            gatilho.TryGetProperty("fimDaJanela", out var fim) ? Horario(fim.GetString()) : null);
        var limites = raiz.GetProperty("limites");
        var validaAte = limites.GetProperty("validaAte");
        var destinatario = raiz.GetProperty("destinatario");
        var modelo = raiz.GetProperty("modelo");
        return new ConfiguracaoDaRotina(Guid.ParseExact(raiz.GetProperty("projeto").GetString()!, "D"),
            Enum.Parse<TipoDeDestinatario>(destinatario.GetProperty("tipo").GetString()!),
            Guid.ParseExact(destinatario.GetProperty("id").GetString()!, "D"),
            new ModeloDaDemanda(modelo.GetProperty("titulo").GetString()!, modelo.GetProperty("instrucoes").GetString()!),
            lido,
            new LimitesDaRotina(limites.GetProperty("execucoesPorDia").GetInt32(), limites.GetProperty("custoEmVagas").GetInt32(),
                validaAte.ValueKind == JsonValueKind.Null ? null
                    : DateTimeOffset.ParseExact(validaAte.GetString()!, FormatoDoInstante, CultureInfo.InvariantCulture,
                        DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal)),
            Enum.Parse<PoliticaDeAtraso>(raiz.GetProperty("atraso").GetString()!));
    }

    private static TimeOnly Horario(string? texto) =>
        TimeOnly.ParseExact(texto ?? "", FormatoDoHorario, CultureInfo.InvariantCulture);

    // Instante em UTC, truncado ao segundo (o JSON canônico não guarda fração). Na agenda, o limite diário cobre ao menos
    // os horários de um dia: um limite menor seria uma contradição silenciosa.
    private static LimitesDaRotina NormalizarLimites(LimitesDaRotina limites, GatilhoDaRotina gatilho)
    {
        if (limites.ExecucoesPorDia is < 1 or > MaximoDeExecucoesPorDia)
            throw new ArgumentException($"Execuções por dia: de 1 a {MaximoDeExecucoesPorDia}.", nameof(limites));
        if (limites.CustoEmVagas is < 1 or > MaximoDeVagas)
            throw new ArgumentException($"Custo em vagas: de 1 a {MaximoDeVagas}.", nameof(limites));
        if (gatilho.Tipo == TipoDeGatilho.Agenda && gatilho.Horarios.Count > limites.ExecucoesPorDia)
            throw new ArgumentException(
                $"A agenda tem {gatilho.Horarios.Count} horários por dia e o limite é {limites.ExecucoesPorDia} execuções.",
                nameof(limites));
        DateTimeOffset? validaAte = null;
        if (limites.ValidaAte is { } fim)
        {
            var utc = fim.ToUniversalTime();
            validaAte = new DateTimeOffset(utc.Ticks - utc.Ticks % TimeSpan.TicksPerSecond, TimeSpan.Zero);
        }
        return limites with { ValidaAte = validaAte };
    }

    private static string Texto(string? valor, int maximo, string campo, bool linhaUnica)
    {
        var texto = valor?.Replace("\r\n", "\n").Replace('\r', '\n').Trim() ?? "";
        if (texto.Length == 0) throw new ArgumentException($"{campo} é obrigatório.", nameof(valor));
        if (linhaUnica && texto.Contains('\n')) throw new ArgumentException($"{campo} tem uma linha só.", nameof(valor));
        if (texto.Length > maximo) throw new ArgumentException($"{campo} passa de {maximo} caracteres.", nameof(valor));
        return texto;
    }
}
