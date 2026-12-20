using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Dante.Domain.Execucoes;

// Por que um conteúdo foi recusado (#459, AD-145). Nunca leva o conteúdo.
public enum SinalDeCredencial
{
    // Nome de credencial seguido de uma atribuição e de algum conteúdo.
    ValorAtribuido,
    // Coluna, célula ou campo que declara uma credencial: o valor estaria ao lado.
    CampoDeclarado,
    // Bearer ou Basic seguido de um token.
    EsquemaDeAutorizacao,
    // Forma conhecida de chave, token ou URL com senha.
    FormatoConhecido,
    // Não dá para inspecionar, e o que não se inspeciona não sai.
    Ilegivel
}

// Credencial no conteúdo livre de uma ação protegida (#459, AD-145). A regra nunca descreve como é uma senha: depois de um nome de
// credencial e de uma atribuição, qualquer conteúdo é recusado, seja qual for o tamanho, o primeiro caractere ou o literal. Só passam
// nada depois da atribuição, a referência exata secret://host/NOME e o null, true ou false que o parser de JSON entregou com esse tipo.
// Na dúvida, recusa: quem pede reescreve a frase. É defesa contra engano, não contra quem esconde de propósito; o que fica de fora está
// na AD-145.
public static class InspecaoDeCredenciais
{
    public const int ProfundidadeMaxima = 16;
    private const int Decodificacoes = 3;
    // Entra no lugar de uma referência válida. O uso privado do Unicode sai do texto antes, então só daqui ele vem.
    private const char Referencia = '\uE000';

    // Depois da referência, só o fechamento dela e o fim do texto ou um separador de itens: o que viesse em seguida poderia ser o valor.
    private static readonly Regex ReferenciaExata = new("secret://host/[A-Za-z][A-Za-z0-9_]*(?=[\"')\\]}]{0,3}\\s*(?:$|[;,]))",
        RegexOptions.CultureInvariant);

    private static readonly Regex Formatos = new(
        "-----BEGIN [A-Z0-9 ]*PRIVATE KEY" +
        "|gh[pousr]_[a-z0-9]{20}|github_pat_[a-z0-9_]{20}|glpat-[a-z0-9_-]{20}|sk-[a-z0-9_-]{20}|xox[a-z]-[a-z0-9-]{10}" +
        "|(?:AKIA|ASIA)[a-z0-9]{16}|AIza[a-z0-9_-]{35}|[0-9]{8,10}:[a-z0-9_-]{35}" +
        "|eyJ[a-z0-9_-]+\\.[a-z0-9_-]+\\.[a-z0-9_-]" +
        "|://[^/\\s]*:[^\\s]*@",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    private static readonly Regex Bearer = new("\\bbearer\\s+\\S",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    // "Basic" é palavra comum: só conta quando o que vem depois é de fato usuário:senha em Base64.
    private static readonly Regex Basic = new("\\bbasic\\s+([a-z0-9+/]+={0,2})", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    // Texto livre: corpo de mensagem, célula ou argumento. Nulo quando nada foi reconhecido.
    public static SinalDeCredencial? EmTexto(string? texto) => EmTexto(texto, 0);

    // JSON de argumentos ou de células, percorrido já decodificado.
    public static SinalDeCredencial? EmJson(string json)
    {
        ArgumentNullException.ThrowIfNull(json);
        return EmJson(json, 0);
    }

    private static SinalDeCredencial? EmJson(string json, int nivel)
    {
        try
        {
            using var documento = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = ProfundidadeMaxima });
            return Percorrer(documento.RootElement, false, false, nivel);
        }
        catch (Exception falha) when (falha is JsonException or InvalidOperationException)
        {
            return SinalDeCredencial.Ilegivel;
        }
    }

    // sobNome: algum nível acima tem nome de credencial, e tudo abaixo dele é o valor.
    private static SinalDeCredencial? Percorrer(JsonElement elemento, bool sobNome, bool celula, int nivel)
    {
        switch (elemento.ValueKind)
        {
            case JsonValueKind.Object:
                var declara = false;
                var preenchidos = 0;
                foreach (var propriedade in elemento.EnumerateObject())
                {
                    if (EmTexto(propriedade.Name, nivel) is { } noNome) return noNome;
                    if (Percorrer(propriedade.Value, sobNome || NomesDeCredencial.Em(Dobrar(propriedade.Name)), false, nivel) is { } sinal)
                        return sinal;
                    if (propriedade.Value.ValueKind != JsonValueKind.Null) preenchidos++;
                    // {"nome": "Authorization", "valor": "…"}: o nome da credencial está num valor.
                    declara |= propriedade.Value.ValueKind == JsonValueKind.String && NomesDeCredencial.CampoDeNome(Dobrar(propriedade.Name)) &&
                        NomesDeCredencial.Em(Dobrar(propriedade.Value.GetString()!));
                }
                return declara && preenchidos > 1 ? SinalDeCredencial.CampoDeclarado : null;
            case JsonValueKind.Array:
                foreach (var item in elemento.EnumerateArray())
                    if (Percorrer(item, sobNome, true, nivel) is { } sinal) return sinal;
                return null;
            case JsonValueKind.String:
                var texto = elemento.GetString()!;
                if (string.IsNullOrWhiteSpace(texto)) return null;
                if (sobNome) return ReferenciaExata.Match(texto) is { Success: true } r && r.Length == texto.Length ? null : SinalDeCredencial.ValorAtribuido;
                if (EmTexto(texto, nivel) is { } noTexto) return noTexto;
                return celula && NomesDeCredencial.ApenasNome(Dobrar(texto)) ? SinalDeCredencial.CampoDeclarado : null;
            case JsonValueKind.Number:
                return sobNome ? SinalDeCredencial.ValorAtribuido : null;
            default:
                return null;
        }
    }

    private static SinalDeCredencial? EmTexto(string? texto, int nivel)
    {
        if (string.IsNullOrWhiteSpace(texto)) return null;
        // Percent-encoding e entidades HTML escondem o separador. Cada forma é inspecionada, e a que não acaba é recusada.
        var atual = texto;
        for (var i = 0; ; i++)
        {
            if (EmTextoDecodificado(atual, nivel) is { } sinal) return sinal;
            var seguinte = WebUtility.HtmlDecode(Uri.UnescapeDataString(atual));
            if (seguinte == atual) return null;
            if (i == Decodificacoes) return SinalDeCredencial.Ilegivel;
            atual = seguinte;
        }
    }

    private static SinalDeCredencial? EmTextoDecodificado(string texto, int nivel)
    {
        string dobrado;
        try
        {
            // A referência é conferida no texto como veio: com um caractere invisível no meio, não é uma referência.
            dobrado = Dobrar(ReferenciaExata.Replace(SemUsoPrivado(texto), Referencia.ToString()));
        }
        catch (ArgumentException)
        {
            // Unicode inválido.
            return SinalDeCredencial.Ilegivel;
        }
        if (Formatos.IsMatch(dobrado)) return SinalDeCredencial.FormatoConhecido;
        if (Bearer.IsMatch(dobrado) || TemBasic(dobrado)) return SinalDeCredencial.EsquemaDeAutorizacao;
        if (TemValorAtribuido(dobrado)) return SinalDeCredencial.ValorAtribuido;
        // JSON dentro de um texto: além da regra de texto, que já passou, a do JSON, porque os escapes só aparecem ao decodificar.
        if (texto.AsSpan().TrimStart() is not ['{' or '[' or '"', ..] || !EhJson(texto)) return null;
        return nivel == ProfundidadeMaxima ? SinalDeCredencial.Ilegivel : EmJson(texto, nivel + 1);
    }

    // Uma passagem. Dentro de uma mesma frase, um nome de credencial vale para a próxima atribuição, com o que houver no meio: "Senha do
    // banco (nova): x". A frase acaba na quebra de linha, no ; ou na pontuação final seguida de espaço.
    private static bool TemValorAtribuido(string texto)
    {
        var nomes = new NomesDeCredencial.Leitura();
        var opcao = false;
        for (var i = 0; i < texto.Length; i++)
        {
            var c = texto[i];
            if (char.IsLetter(c))
            {
                var inicio = i;
                while (i + 1 < texto.Length && char.IsLetter(texto[i + 1])) i++;
                nomes.Ler(texto.AsSpan(inicio, i + 1 - inicio));
            }
            // --password x: na linha de comando, o espaço é a atribuição. A opção só acrescenta: o nome já lido na frase continua valendo
            // até o fim dela, e as palavras da opção são lidas em seguida ("senha --force: x", "token --verbose x").
            else if (c == '-' && i + 2 < texto.Length && texto[i + 1] == '-' && char.IsLetter(texto[i + 2])) opcao = true;
            else if (Atribui(c) || (opcao && char.IsWhiteSpace(c)))
            {
                opcao &= !char.IsWhiteSpace(c);
                if (!nomes.Reconhecido) continue;
                var resto = texto.AsSpan(i + 1).Trim();
                if (resto is "" or "\"\"" or "''") return false;
                if (resto.TrimStart("\"'") is not [Referencia, ..]) return true;
                nomes = new();
            }
            else if (FimDeFrase(texto, i)) (nomes, opcao) = (new(), false);
        }
        return false;
    }

    private static bool Atribui(char c) => c is ':' or '=' or '>' or '|' or '\t';

    private static bool FimDeFrase(string texto, int i) => texto[i] switch
    {
        ';' => true,
        // "senha\n: x" e "senha\n\": x" ainda são uma atribuição.
        '\n' => texto.AsSpan(i).TrimStart(" \t\n\r\"'") is not [var c, ..] || !Atribui(c),
        '.' or '!' or '?' => i + 1 < texto.Length && char.IsWhiteSpace(texto[i + 1]) && texto.AsSpan(i + 1).TrimStart() is [var c, ..] && !Atribui(c),
        _ => false
    };

    private static bool TemBasic(string texto)
    {
        foreach (Match m in Basic.Matches(texto))
        {
            var token = m.Groups[1].Value.TrimEnd('=');
            var bytes = new byte[token.Length];
            if (Convert.TryFromBase64String(token.PadRight((token.Length + 3) / 4 * 4, '='), bytes, out var lidos) &&
                bytes.AsSpan(0, lidos).Contains((byte)':')) return true;
        }
        return false;
    }

    private static bool EhJson(string texto)
    {
        try
        {
            using var _ = JsonDocument.Parse(texto, new JsonDocumentOptions { MaxDepth = PayloadDaAcao.MaximoDoJson });
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static string SemUsoPrivado(string texto) =>
        string.Concat(texto.Where(c => char.GetUnicodeCategory(c) != UnicodeCategory.PrivateUse));

    // Só para comparar: compatibilidade Unicode (： vira :), sem acento e sem caractere invisível. O payload não muda.
    private static string Dobrar(string texto)
    {
        var dobrado = new StringBuilder(texto.Length);
        foreach (var c in texto.Normalize(NormalizationForm.FormKD))
            if (char.GetUnicodeCategory(c) is not (UnicodeCategory.NonSpacingMark or UnicodeCategory.Format)) dobrado.Append(c);
        return dobrado.ToString();
    }
}
