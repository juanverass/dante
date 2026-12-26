using System.Text;
using System.Text.Json;
using Dante.Domain.Execucoes;

namespace Dante.Domain.Artefatos;

// Um tipo aceito de artefato (#425, AD-109): a extensão do nome decide o tipo, e o tipo, o tamanho máximo.
public sealed record TipoDeArtefato(string Extensao, string TipoDeMidia, long TamanhoMaximo);

// Lista fechada de tipos e tamanhos (#425, AD-109). Só texto UTF-8: é o único conteúdo que a inspeção de credenciais
// (AD-145) consegue ler, e o que não se inspeciona não é guardado. Binário (PDF, planilha nativa, imagem) fica de fora até
// existir uma inspeção para ele; planilha entra como CSV ou TSV.
public static class TiposDeArtefato
{
    public const long UmMebibyte = 1024 * 1024;

    public static IReadOnlyList<TipoDeArtefato> Aceitos { get; } =
    [
        new(".md", "text/markdown", UmMebibyte),
        new(".txt", "text/plain", UmMebibyte),
        new(".csv", "text/csv", 4 * UmMebibyte),
        new(".tsv", "text/tab-separated-values", 4 * UmMebibyte),
        new(".json", "application/json", 2 * UmMebibyte),
        new(".html", "text/html", 2 * UmMebibyte)
    ];

    // O maior tamanho da lista: nada maior que isto chega a ser lido.
    public static long TamanhoMaximo { get; } = Aceitos.Max(t => t.TamanhoMaximo);

    // Pela extensão do nome, sem diferenciar maiúsculas; nulo fora da lista.
    public static TipoDeArtefato? DoNome(string? nome)
    {
        if (string.IsNullOrEmpty(nome)) return null;
        var ponto = nome.LastIndexOf('.');
        if (ponto < 0) return null;
        var extensao = nome.AsSpan(ponto);
        foreach (var tipo in Aceitos)
            if (extensao.Equals(tipo.Extensao, StringComparison.OrdinalIgnoreCase)) return tipo;
        return null;
    }

    // Recusa com o motivo exibível, sem trecho do conteúdo nem do nome: nome que não serve (Artefato.RecusaDoNome: forma,
    // tipo fora da lista ou credencial no nome), vazio, acima do tamanho do tipo, UTF-8 inválido, caractere nulo, JSON ou
    // planilha que não se lê, ou credencial reconhecida no texto ou nas células (InspecaoDeCredenciais, AD-145). Nulo quando aceito.
    public static string? Recusa(string nome, ReadOnlySpan<byte> conteudo)
    {
        if (DoNome(nome) is not { } tipo)
            return "tipo não aceito; use " + string.Join(", ", Aceitos.Select(t => t.Extensao)) + ".";
        if (Artefato.RecusaDoNome(nome) is { } recusaDoNome) return recusaDoNome;
        if (conteudo.IsEmpty) return "conteúdo vazio.";
        if (conteudo.Length > tipo.TamanhoMaximo)
            return $"acima do tamanho máximo de {tipo.TamanhoMaximo / UmMebibyte} MiB para {tipo.Extensao}.";
        string texto;
        try { texto = new UTF8Encoding(false, true).GetString(conteudo); }
        catch (DecoderFallbackException) { return "o conteúdo não é texto UTF-8 válido."; }
        if (texto.Contains('\0')) return "o conteúdo não é texto (caractere nulo).";
        const string Credencial = "o conteúdo parece conter uma credencial; use uma referência secret://host/NOME, nunca o valor.";
        if (InspecaoDeCredenciais.EmTexto(texto) is not null) return Credencial;
        return Estrutura(tipo, texto) switch
        {
            null => null,
            SinalDeCredencial.Ilegivel => $"o conteúdo não pôde ser inspecionado como {tipo.Extensao} (formato inválido).",
            _ => Credencial
        };
    }

    // Além do texto corrido, a estrutura do formato, com a mesma política (AD-145): JSON é percorrido decodificado e o que não
    // se lê como JSON é ilegível; planilha vira células, e cada célula passa pela regra de célula do JSON (texto da célula e
    // célula que só nomeia uma credencial, como um cabeçalho "senha"). Assim vírgula, tabulação ou aspas não escondem a
    // declaração da coluna que a regra de texto, que só vê atribuições numa frase, não alcança.
    private static SinalDeCredencial? Estrutura(TipoDeArtefato tipo, string texto) => tipo.Extensao switch
    {
        ".json" => InspecaoDeCredenciais.EmJson(texto),
        // ";" é o separador usual de CSV em português: as duas leituras são inspecionadas. A de ";" é só uma hipótese: se
        // não fecha como planilha, a leitura por vírgula, que é a do tipo, decide.
        ".csv" => Planilha(texto, ',', true) ?? Planilha(texto, ';', false),
        ".tsv" => Planilha(texto, '\t', true),
        _ => null
    };

    private static SinalDeCredencial? Planilha(string texto, char separador, bool obrigatoria)
    {
        if (Celulas(texto, separador) is not { } linhas) return obrigatoria ? SinalDeCredencial.Ilegivel : null;
        return InspecaoDeCredenciais.EmJson(JsonSerializer.Serialize(linhas));
    }

    // RFC 4180: campo entre aspas pode ter o separador, a quebra de linha e "" (aspas); aspas só abrem no início do campo.
    // Aspas sem fechamento ou conteúdo depois do fechamento: nulo (não é planilha que se possa ler).
    private static List<List<string>>? Celulas(string texto, char separador)
    {
        var linhas = new List<List<string>>();
        var linha = new List<string>();
        var campo = new StringBuilder();
        var i = 0;
        while (i < texto.Length)
        {
            if (campo.Length == 0 && texto[i] == '"')
            {
                i++;
                while (true)
                {
                    if (i >= texto.Length) return null;
                    if (texto[i] == '"')
                    {
                        if (i + 1 < texto.Length && texto[i + 1] == '"') { campo.Append('"'); i += 2; continue; }
                        i++;
                        break;
                    }
                    campo.Append(texto[i++]);
                }
                if (i < texto.Length && texto[i] != separador && texto[i] is not ('\r' or '\n')) return null;
                continue;
            }
            var c = texto[i++];
            if (c == separador) { linha.Add(campo.ToString()); campo.Clear(); }
            else if (c is '\r' or '\n')
            {
                if (c == '\r' && i < texto.Length && texto[i] == '\n') i++;
                linha.Add(campo.ToString());
                campo.Clear();
                linhas.Add(linha);
                linha = [];
            }
            else campo.Append(c);
        }
        if (campo.Length > 0 || linha.Count > 0)
        {
            linha.Add(campo.ToString());
            linhas.Add(linha);
        }
        return linhas;
    }
}
