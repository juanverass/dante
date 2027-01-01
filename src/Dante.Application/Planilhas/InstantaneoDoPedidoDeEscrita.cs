using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Dante.Application.Planilhas;

// O que um pedido de escrita de uma execução automática viu (#430, AD-130): a planilha pelo ID estável do provedor (nunca só o alias),
// o alias e o retângulo pedidos e o estado completo e tipado de cada célula lida no pedido (exibido, tipo e valor bruto, fórmula e
// mesclagem; ausente é nulo) e as mesclagens da leitura que intersectam o retângulo, mesmo quando a âncora delas está vazia ou fora
// dele e nenhuma célula a materializa. O conteúdo é um JSON canônico, e o SHA-256 dele é o valores_anteriores_hash do pedido no gateway: o
// instantâneo guardado só vale se ainda tem esse hash. Na execução, a mesma forma montada com a leitura de agora precisa ser idêntica.
internal sealed class InstantaneoDoPedidoDeEscrita
{
    private const int Formato = 2;

    private InstantaneoDoPedidoDeEscrita(string alias, string idDaPlanilha, IntervaloA1 intervalo, CelulaDaPlanilhaDto?[][] celulas,
        IReadOnlyList<string> mesclagens, string conteudo)
    {
        Mesclagens = mesclagens;
        Alias = alias;
        IdDaPlanilha = idDaPlanilha;
        Intervalo = intervalo;
        Celulas = celulas;
        Conteudo = conteudo;
        Hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(conteudo)));
    }

    public string Alias { get; }
    public string IdDaPlanilha { get; }
    public IntervaloA1 Intervalo { get; }
    public CelulaDaPlanilhaDto?[][] Celulas { get; }
    // As mesclagens que intersectam o retângulo, em A1 sem a aba, ordenadas e distintas.
    public IReadOnlyList<string> Mesclagens { get; }
    public string Conteudo { get; }
    public string Hash { get; }

    // A grade do retângulo a partir de uma leitura: posição a posição, a célula lida ou nula.
    public static CelulaDaPlanilhaDto?[][] Grade(IntervaloA1 alvo, IntervaloDaPlanilhaDto lido)
    {
        var porEndereco = lido.Celulas.ToDictionary(c => (c.Linha, c.Coluna));
        return Enumerable.Range(0, alvo.QuantidadeDeLinhas).Select(i => Enumerable.Range(0, alvo.QuantidadeDeColunas)
            .Select(j => porEndereco.GetValueOrDefault((alvo.Linha + i, alvo.Coluna + j))).ToArray()).ToArray();
    }

    // As mesclagens da leitura que intersectam o retângulo, em A1 sem a aba. Uma que não se interpreta entra como veio: qualquer mudança
    // nela ainda muda o estado.
    public static IReadOnlyList<string> MesclagensDoAlvo(IntervaloA1 alvo, IntervaloDaPlanilhaDto lido) => lido.Mesclagens
        .Select(m => IntervaloA1.TentarInterpretar(m, out var mesclagem) && mesclagem is { AbaInteira: false }
            ? mesclagem.Intersecta(alvo) ? mesclagem.Celulas : null
            : m)
        .OfType<string>().Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();

    // O instantâneo do estado lido agora no retângulo: as células e as mesclagens que o intersectam.
    public static InstantaneoDoPedidoDeEscrita DaLeitura(string alias, string idDaPlanilha, IntervaloA1 intervalo, IntervaloDaPlanilhaDto lido) =>
        Montar(alias, idDaPlanilha, intervalo, Grade(intervalo, lido), MesclagensDoAlvo(intervalo, lido));

    public static InstantaneoDoPedidoDeEscrita Montar(string alias, string idDaPlanilha, IntervaloA1 intervalo, CelulaDaPlanilhaDto?[][] celulas,
        IReadOnlyList<string> mesclagens)
    {
        mesclagens = mesclagens.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        using var buffer = new MemoryStream();
        using (var json = new Utf8JsonWriter(buffer))
        {
            json.WriteStartObject();
            json.WriteString("alias", alias);
            json.WriteStartArray("celulas");
            foreach (var linha in celulas)
            {
                json.WriteStartArray();
                foreach (var celula in linha) Escrever(json, celula);
                json.WriteEndArray();
            }
            json.WriteEndArray();
            json.WriteNumber("formato", Formato);
            json.WriteString("id_da_planilha", idDaPlanilha);
            json.WriteString("intervalo", intervalo.ToString());
            json.WriteStartArray("mesclagens");
            foreach (var mesclagem in mesclagens) json.WriteStringValue(mesclagem);
            json.WriteEndArray();
            json.WriteEndObject();
        }
        return new InstantaneoDoPedidoDeEscrita(alias, idDaPlanilha, intervalo, celulas, mesclagens,
            Encoding.UTF8.GetString(buffer.ToArray()));
    }

    // Lê o conteúdo guardado e confere que é o do hash, na forma canônica. Qualquer diferença, ou forma desconhecida, é nulo.
    public static InstantaneoDoPedidoDeEscrita? Ler(string hash, string? conteudo)
    {
        if (conteudo is null) return null;
        try
        {
            using var documento = JsonDocument.Parse(conteudo);
            var raiz = documento.RootElement;
            if (raiz.GetProperty("formato").GetInt32() != Formato ||
                !IntervaloA1.TentarInterpretar(raiz.GetProperty("intervalo").GetString(), out var intervalo) || intervalo!.Aba is null ||
                intervalo.AbaInteira)
                return null;
            var linhas = raiz.GetProperty("celulas").EnumerateArray().ToArray();
            if (linhas.Length != intervalo.QuantidadeDeLinhas) return null;
            var celulas = linhas.Select((linha, i) =>
            {
                var colunas = linha.EnumerateArray().ToArray();
                if (colunas.Length != intervalo.QuantidadeDeColunas) throw new FormatException();
                return colunas.Select((c, j) => LerCelula(c, intervalo.Linha + i, intervalo.Coluna + j)).ToArray();
            }).ToArray();
            var mesclagens = raiz.GetProperty("mesclagens").EnumerateArray().Select(m => m.GetString() ?? throw new FormatException()).ToArray();
            var lido = Montar(raiz.GetProperty("alias").GetString()!, raiz.GetProperty("id_da_planilha").GetString()!, intervalo, celulas,
                mesclagens);
            return lido.Hash == hash && lido.Conteudo == conteudo ? lido : null;
        }
        catch (Exception erro) when (erro is JsonException or FormatException or InvalidOperationException or KeyNotFoundException
                                         or ArgumentException or OverflowException)
        {
            return null;
        }
    }

    private static void Escrever(Utf8JsonWriter json, CelulaDaPlanilhaDto? celula)
    {
        if (celula is null)
        {
            json.WriteNullValue();
            return;
        }
        json.WriteStartObject();
        var bruto = celula.ValorBruto;
        if (bruto?.Booleano is { } booleano) json.WriteBoolean("booleano", booleano);
        else json.WriteNull("booleano");
        Texto(json, "exibido", celula.ValorExibido);
        Texto(json, "formula", celula.Formula);
        Texto(json, "mesclagem", celula.Mesclagem);
        // O número vai como o texto de ida e volta exato ("R"): 1 e 1.0000001 nunca se confundem.
        Texto(json, "numero", bruto?.Numero?.ToString("R", CultureInfo.InvariantCulture));
        Texto(json, "texto", bruto?.Texto);
        Texto(json, "tipo", bruto is null ? null : bruto.Tipo.ToString());
        json.WriteEndObject();
    }

    private static void Texto(Utf8JsonWriter json, string nome, string? valor)
    {
        if (valor is null) json.WriteNull(nome);
        else json.WriteString(nome, valor);
    }

    private static CelulaDaPlanilhaDto? LerCelula(JsonElement celula, int linha, int coluna)
    {
        if (celula.ValueKind == JsonValueKind.Null) return null;
        string? Opcional(string nome) => celula.GetProperty(nome) is { ValueKind: JsonValueKind.String } v ? v.GetString() : null;
        ValorDeCelula? bruto = null;
        if (Opcional("tipo") is { } tipo)
            bruto = new ValorDeCelula
            {
                Tipo = Enum.Parse<TipoDeValorDaCelula>(tipo, ignoreCase: false),
                Texto = Opcional("texto"),
                Numero = Opcional("numero") is { } numero ? double.Parse(numero, NumberStyles.Float, CultureInfo.InvariantCulture) : null,
                Booleano = celula.GetProperty("booleano").ValueKind switch
                {
                    JsonValueKind.True => true,
                    JsonValueKind.False => false,
                    _ => null
                }
            };
        return new CelulaDaPlanilhaDto
        {
            Endereco = IntervaloA1.Endereco(linha, coluna), Linha = linha, Coluna = coluna, ValorExibido = Opcional("exibido"),
            ValorBruto = bruto, Formula = Opcional("formula"), Mesclagem = Opcional("mesclagem")
        };
    }
}
