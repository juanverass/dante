using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Dante.Application.Conectores;

// Schema dos argumentos de uma ferramenta de conector (#420), conferido antes de qualquer contato com o servidor, contra o
// schema que o dono do host declarou (nunca o que o servidor anuncia). Subconjunto fechado do JSON Schema, que nega o
// desconhecido em dois níveis:
// * schema: só é verificável o que usa as palavras-chave e anotações de SchemaVerificavel, cada uma com a forma que o
//   meta-schema exige (sem elementos repetidos em "type", "required" e "enum"), até a profundidade máxima. Qualquer
//   outra (pattern, format, anyOf, $ref, prefixItems...) torna o schema não verificável localmente, e a ferramenta não
//   existe para a sessão;
// * valor: toda restrição suportada é aplicada em todos os níveis (objetos e itens aninhados). Objetos são fechados:
//   só entram propriedades declaradas em "properties", salvo "additionalProperties" true ou um schema, declarado pelo
//   dono. Comprimento de texto conta pontos de código Unicode, como o JSON Schema; números são comparados em decimal.
// Nada ambíguo passa, nem no schema nem nos argumentos: objeto com chave repetida (em qualquer nível) é recusado, porque
// quem lê depois pode reter outra ocorrência; e todo número precisa ter representação decimal exata (o valor do texto
// JSON, sem arredondar), senão a comparação seria sobre um número diferente do que o conector recebe.
internal static class ArgumentosDaFerramenta
{
    internal const int TamanhoMaximo = 8_000;
    internal const int ProfundidadeMaxima = 16;
    private const int LimiteDoExpoente = 10_000;

    private static readonly HashSet<string> Tipos = ["string", "number", "integer", "boolean", "object", "array", "null"];

    private static readonly JsonDocumentOptions Estrito = new() { AllowDuplicateProperties = false };

    // O schema da raiz é verificável e descreve um objeto (ou não restringe o tipo).
    internal static bool Verificavel(string schema)
    {
        try
        {
            using var documento = JsonDocument.Parse(schema, Estrito);
            var raiz = documento.RootElement;
            return raiz.ValueKind == JsonValueKind.Object && NumerosExatos(raiz) && SchemaVerificavel(raiz, 0) &&
                   (!raiz.TryGetProperty("type", out var tipo) || NomesDeTipo(tipo).Contains("object"));
        }
        // Qualquer falha ao conferir um schema torna só essa ferramenta não verificável; nunca derruba a listagem inteira.
        catch (Exception falha) when (falha is JsonException or ArgumentException or FormatException or OverflowException or
                                          InvalidOperationException)
        {
            return false;
        }
    }

    // O schema que o agente vê: o declarado, com "type": "object" na raiz, como o MCP exige do inputSchema. Equivalente ao
    // declarado, porque os argumentos são sempre um objeto (Validar). A conferência com o servidor usa o hash do declarado.
    internal static string ParaAnuncio(string schema)
    {
        var raiz = JsonNode.Parse(schema, documentOptions: Estrito)!.AsObject();
        raiz["type"] = "object";
        return raiz.ToJsonString();
    }

    internal static void Validar(string schema, JsonElement argumentos)
    {
        if (argumentos.ValueKind != JsonValueKind.Object || argumentos.GetRawText().Length > TamanhoMaximo || ChaveRepetida(argumentos))
            throw new ArgumentException("Argumentos inválidos.");
        if (!NumerosExatos(argumentos)) throw new ArgumentException("Argumento fora do schema da ferramenta.");
        // Quem chama já filtrou por Verificavel; conferir de novo mantém a recusa se o schema não for verificável.
        if (!Verificavel(schema)) throw new ArgumentException("Schema da ferramenta não verificável.");
        using var documento = JsonDocument.Parse(schema, Estrito);
        var raiz = documento.RootElement;
        // Mensagens mais específicas na raiz, que é o caso comum.
        var propriedades = raiz.TryGetProperty("properties", out var declaradas) ? declaradas : default;
        foreach (var argumento in argumentos.EnumerateObject())
            if (!(propriedades.ValueKind == JsonValueKind.Object && propriedades.TryGetProperty(argumento.Name, out _)) &&
                !AdicionaisPermitidas(raiz))
                throw new ArgumentException("Argumento não permitido.");
        if (raiz.TryGetProperty("required", out var obrigatorios))
            foreach (var obrigatorio in obrigatorios.EnumerateArray())
                if (!argumentos.TryGetProperty(obrigatorio.GetString()!, out _))
                    throw new ArgumentException("Argumento obrigatório ausente.");
        if (!Cumpre(raiz, argumentos, 0)) throw new ArgumentException("Argumento fora do schema da ferramenta.");
    }

    private static bool ChaveRepetida(JsonElement argumentos)
    {
        try
        {
            using var _ = JsonDocument.Parse(argumentos.GetRawText(), Estrito);
            return false;
        }
        catch (JsonException)
        {
            return true;
        }
    }

    // Todo número, em qualquer nível, tem valor decimal exato: o decimal lido, escrito de volta, é o mesmo número do texto.
    private static bool NumerosExatos(JsonElement elemento) => elemento.ValueKind switch
    {
        JsonValueKind.Object => elemento.EnumerateObject().All(p => NumerosExatos(p.Value)),
        JsonValueKind.Array => elemento.EnumerateArray().All(NumerosExatos),
        JsonValueKind.Number => elemento.TryGetDecimal(out var numero) &&
                                Normal(elemento.GetRawText()) is { } texto &&
                                texto == Normal(numero.ToString(CultureInfo.InvariantCulture)),
        _ => true
    };

    // Forma normal de um número JSON (ou de um decimal escrito sem expoente): sinal, dígitos significativos e expoente.
    // Dois textos com a mesma forma normal são o mesmo número. Expoente fora de ±10.000 nunca é exato em decimal.
    private static string? Normal(string numero)
    {
        var negativo = numero.StartsWith('-');
        if (negativo) numero = numero[1..];
        var e = numero.IndexOfAny(['e', 'E']);
        var expoente = 0;
        if (e >= 0)
        {
            // Comparação direta com os dois limites: |int.MinValue| não cabe em int.
            if (!int.TryParse(numero[(e + 1)..], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out expoente) ||
                expoente < -LimiteDoExpoente || expoente > LimiteDoExpoente)
                return null;
            numero = numero[..e];
        }
        var ponto = numero.IndexOf('.');
        var digitos = new StringBuilder(numero.Length);
        if (ponto >= 0)
        {
            expoente -= numero.Length - ponto - 1;
            digitos.Append(numero, 0, ponto).Append(numero, ponto + 1, numero.Length - ponto - 1);
        }
        else digitos.Append(numero);
        var significativos = digitos.ToString().TrimStart('0');
        if (significativos.Length == 0) return "0";
        var semZeros = significativos.TrimEnd('0');
        expoente += significativos.Length - semZeros.Length;
        return (negativo ? "-" : "") + semZeros + "e" + expoente.ToString(CultureInfo.InvariantCulture);
    }

    private static bool AdicionaisPermitidas(JsonElement regra) =>
        regra.TryGetProperty("additionalProperties", out var adicionais) && adicionais.ValueKind != JsonValueKind.False;

    // ---- forma do schema

    // Cada palavra-chave do subconjunto e cada anotação com a forma que o meta-schema do JSON Schema exige, e mais estrita
    // onde ele é ambíguo: listas de "type", "required" e "enum" não vazias (salvo "required") e sem elementos repetidos.
    private static bool SchemaVerificavel(JsonElement regra, int profundidade)
    {
        if (regra.ValueKind is JsonValueKind.True or JsonValueKind.False) return true;
        if (regra.ValueKind != JsonValueKind.Object || profundidade > ProfundidadeMaxima) return false;
        foreach (var palavra in regra.EnumerateObject())
        {
            var valor = palavra.Value;
            var bemFormada = palavra.Name switch
            {
                // Anotações: só o tipo que o meta-schema define; "$schema" só na raiz.
                "$schema" => profundidade == 0 && valor.ValueKind == JsonValueKind.String,
                "$comment" or "title" or "description" => valor.ValueKind == JsonValueKind.String,
                "default" => true,
                "examples" => valor.ValueKind == JsonValueKind.Array,
                "deprecated" or "readOnly" or "writeOnly" => Booleano(valor),
                // Validações.
                "type" => valor.ValueKind == JsonValueKind.String
                    ? Tipos.Contains(valor.GetString()!)
                    : valor.ValueKind == JsonValueKind.Array && valor.GetArrayLength() > 0 &&
                      valor.EnumerateArray().All(t => t.ValueKind == JsonValueKind.String && Tipos.Contains(t.GetString()!)) &&
                      SemRepetidos(valor),
                "enum" => valor.ValueKind == JsonValueKind.Array && valor.GetArrayLength() > 0 && SemRepetidos(valor),
                "const" => true,
                "properties" => valor.ValueKind == JsonValueKind.Object &&
                                valor.EnumerateObject().All(p => SchemaVerificavel(p.Value, profundidade + 1)),
                "required" => valor.ValueKind == JsonValueKind.Array &&
                              valor.EnumerateArray().All(r => r.ValueKind == JsonValueKind.String) && SemRepetidos(valor),
                "additionalProperties" or "items" => SchemaVerificavel(valor, profundidade + 1),
                "uniqueItems" => Booleano(valor),
                "minProperties" or "maxProperties" or "minItems" or "maxItems" or "minLength" or "maxLength" =>
                    valor.ValueKind == JsonValueKind.Number && valor.TryGetInt32(out var inteiro) && inteiro >= 0,
                // Números já conferidos como exatos em decimal (NumerosExatos).
                "multipleOf" => valor.ValueKind == JsonValueKind.Number && valor.GetDecimal() > 0,
                "minimum" or "maximum" or "exclusiveMinimum" or "exclusiveMaximum" => valor.ValueKind == JsonValueKind.Number,
                _ => false // fora do subconjunto: não verificável
            };
            if (!bemFormada) return false;
        }
        return true;
    }

    private static bool Booleano(JsonElement valor) => valor.ValueKind is JsonValueKind.True or JsonValueKind.False;

    // Sem dois elementos iguais pela igualdade do JSON Schema (a mesma de "uniqueItems").
    private static bool SemRepetidos(JsonElement lista)
    {
        var itens = lista.EnumerateArray().ToArray();
        for (var i = 0; i < itens.Length; i++)
            for (var j = i + 1; j < itens.Length; j++)
                if (Iguais(itens[i], itens[j])) return false;
        return true;
    }

    private static IReadOnlyList<string> NomesDeTipo(JsonElement tipo) => tipo.ValueKind switch
    {
        JsonValueKind.String => [tipo.GetString()!],
        JsonValueKind.Array when tipo.EnumerateArray().All(t => t.ValueKind == JsonValueKind.String) =>
            tipo.EnumerateArray().Select(t => t.GetString()!).ToArray(),
        _ => []
    };

    // ---- valor contra o schema (já verificável)

    private static bool Cumpre(JsonElement regra, JsonElement valor, int profundidade)
    {
        if (regra.ValueKind is JsonValueKind.True or JsonValueKind.False) return regra.ValueKind == JsonValueKind.True;
        if (profundidade > ProfundidadeMaxima) return false;
        if (regra.TryGetProperty("type", out var tipo) && !NomesDeTipo(tipo).Any(t => DoTipo(t, valor))) return false;
        if (regra.TryGetProperty("enum", out var valores) && !valores.EnumerateArray().Any(v => Iguais(v, valor))) return false;
        if (regra.TryGetProperty("const", out var constante) && !Iguais(constante, valor)) return false;
        return valor.ValueKind switch
        {
            JsonValueKind.String => CumpreTexto(regra, valor.GetString()!),
            JsonValueKind.Number => CumpreNumero(regra, valor),
            JsonValueKind.Object => CumpreObjeto(regra, valor, profundidade),
            JsonValueKind.Array => CumpreLista(regra, valor, profundidade),
            _ => true
        };
    }

    private static bool CumpreTexto(JsonElement regra, string texto)
    {
        var tamanho = texto.EnumerateRunes().Count();
        return !(Inteiro(regra, "minLength") is { } min && tamanho < min) && !(Inteiro(regra, "maxLength") is { } max && tamanho > max);
    }

    private static bool CumpreNumero(JsonElement regra, JsonElement valor)
    {
        // Validar já recusou número sem valor decimal exato; a comparação é sobre o mesmo número que o conector recebe.
        if (!valor.TryGetDecimal(out var numero)) return false;
        if (Decimal(regra, "minimum") is { } minimo && numero < minimo) return false;
        if (Decimal(regra, "maximum") is { } maximo && numero > maximo) return false;
        if (Decimal(regra, "exclusiveMinimum") is { } piso && numero <= piso) return false;
        if (Decimal(regra, "exclusiveMaximum") is { } teto && numero >= teto) return false;
        if (Decimal(regra, "multipleOf") is { } passo)
        {
            try { if (numero % passo != 0) return false; }
            catch (OverflowException) { return false; }
        }
        return true;
    }

    private static bool CumpreObjeto(JsonElement regra, JsonElement objeto, int profundidade)
    {
        var propriedades = regra.TryGetProperty("properties", out var declaradas) ? declaradas : default;
        var adicionais = regra.TryGetProperty("additionalProperties", out var a) ? a : default;
        var quantidade = 0;
        foreach (var propriedade in objeto.EnumerateObject())
        {
            quantidade++;
            if (propriedades.ValueKind == JsonValueKind.Object && propriedades.TryGetProperty(propriedade.Name, out var sub))
            {
                if (!Cumpre(sub, propriedade.Value, profundidade + 1)) return false;
            }
            // Fechado por padrão: sem additionalProperties declarado, propriedade não declarada é recusada.
            else if (adicionais.ValueKind == JsonValueKind.Undefined || !Cumpre(adicionais, propriedade.Value, profundidade + 1))
                return false;
        }
        if (regra.TryGetProperty("required", out var obrigatorios) &&
            obrigatorios.EnumerateArray().Any(o => !objeto.TryGetProperty(o.GetString()!, out _)))
            return false;
        return !(Inteiro(regra, "minProperties") is { } min && quantidade < min) &&
               !(Inteiro(regra, "maxProperties") is { } max && quantidade > max);
    }

    private static bool CumpreLista(JsonElement regra, JsonElement lista, int profundidade)
    {
        var itens = lista.EnumerateArray().ToArray();
        if (Inteiro(regra, "minItems") is { } min && itens.Length < min) return false;
        if (Inteiro(regra, "maxItems") is { } max && itens.Length > max) return false;
        if (regra.TryGetProperty("items", out var esquema) && !itens.All(i => Cumpre(esquema, i, profundidade + 1))) return false;
        return !(regra.TryGetProperty("uniqueItems", out var unicos) && unicos.ValueKind == JsonValueKind.True &&
                 !SemRepetidos(lista));
    }

    private static int? Inteiro(JsonElement regra, string nome) =>
        regra.TryGetProperty(nome, out var valor) ? valor.GetInt32() : null;

    private static decimal? Decimal(JsonElement regra, string nome) =>
        regra.TryGetProperty(nome, out var valor) ? valor.GetDecimal() : null;

    // Igualdade do JSON Schema: números pelo valor (1 e 1.0 são iguais), o resto pela estrutura.
    private static bool Iguais(JsonElement a, JsonElement b)
    {
        if (a.ValueKind == JsonValueKind.Number && b.ValueKind == JsonValueKind.Number)
            return a.TryGetDecimal(out var x) && b.TryGetDecimal(out var y) ? x == y : a.GetRawText() == b.GetRawText();
        if (a.ValueKind != b.ValueKind) return false;
        return a.ValueKind switch
        {
            JsonValueKind.Object => a.EnumerateObject().Count() == b.EnumerateObject().Count() &&
                                    a.EnumerateObject().All(p => b.TryGetProperty(p.Name, out var outro) && Iguais(p.Value, outro)),
            JsonValueKind.Array => a.GetArrayLength() == b.GetArrayLength() &&
                                   a.EnumerateArray().Zip(b.EnumerateArray()).All(par => Iguais(par.First, par.Second)),
            JsonValueKind.String => a.GetString() == b.GetString(),
            _ => true
        };
    }

    private static bool DoTipo(string tipo, JsonElement valor) => tipo switch
    {
        "string" => valor.ValueKind == JsonValueKind.String,
        "number" => valor.ValueKind == JsonValueKind.Number,
        "integer" => valor.ValueKind == JsonValueKind.Number && valor.TryGetDecimal(out var numero) && decimal.Truncate(numero) == numero,
        "boolean" => valor.ValueKind is JsonValueKind.True or JsonValueKind.False,
        "object" => valor.ValueKind == JsonValueKind.Object,
        "array" => valor.ValueKind == JsonValueKind.Array,
        "null" => valor.ValueKind == JsonValueKind.Null,
        _ => false
    };
}
