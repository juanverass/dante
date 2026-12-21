using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Dante.Domain.Execucoes;

namespace Dante.Domain.Catalogo;

// O que uma versão de skill guarda (AD-115): nome, descrição, instruções em Markdown e arquivos de apoio de texto. Só
// instruções: nenhum campo concede ferramenta, permissão, modelo ou repositório, e nenhum arquivo é executável. Quebras
// de linha viram "\n" e o BOM sai, para o mesmo conteúdo ter o mesmo hash em qualquer máquina. Caminhos são relativos,
// com "/", sem "." ou ".." e só com extensão de texto da lista. Credencial em qualquer texto é recusada pela
// InspecaoDeCredenciais (AD-145), sem expressão própria, inclusive no nome e nos caminhos, que também são gravados e
// entregues. O hash é o SHA-256 do JSON canônico (formato versionado,
// arquivos ordenados pelo caminho), como na AD-69.
public sealed class ConteudoDaSkill
{
    public const int VersaoDoFormato = 1;
    public const int TamanhoMaximoDaDescricao = 1024;
    public const int MaximoDeBytesPorArquivo = 64 * 1024;
    public const int MaximoDeBytesNoTotal = 256 * 1024;
    public const int MaximoDeArquivos = 32;
    public const int TamanhoMaximoDoNomeDeArquivo = 200;
    public const int MaximoDeNiveis = 4;
    public const string NomeDasInstrucoes = "SKILL.md";

    // Só texto: o que não está aqui (script, binário, imagem) é recusado, nunca ignorado.
    public static IReadOnlyList<string> ExtensoesPermitidas { get; } = ["csv", "json", "md", "txt", "yaml", "yml"];

    private static readonly Regex Segmento = new("^[A-Za-z0-9_][A-Za-z0-9._-]{0,63}$", RegexOptions.CultureInvariant);
    private static readonly UTF8Encoding Utf8Estrito = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    public ConteudoDaSkill(string nome, string descricao, string instrucoes, IEnumerable<ArquivoDeApoioDaSkill> arquivos)
    {
        ArgumentNullException.ThrowIfNull(arquivos);
        Skill.ValidarNome(nome);
        Nome = nome;
        Descricao = NormalizarAparado(descricao, "A descrição");
        if (Descricao.Length == 0) throw new ArgumentException("A skill precisa de uma descrição.", nameof(descricao));
        if (Descricao.Length > TamanhoMaximoDaDescricao || Descricao.Contains('\n'))
            throw new ArgumentException(
                $"A descrição da skill tem uma linha só, com até {TamanhoMaximoDaDescricao} caracteres.", nameof(descricao));
        Instrucoes = NormalizarAparado(instrucoes, "As instruções");
        if (Instrucoes.Length == 0) throw new ArgumentException("A skill precisa de instruções.", nameof(instrucoes));

        var lista = new List<ArquivoDeApoioDaSkill>();
        var caminhos = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var arquivo in arquivos)
        {
            ArgumentNullException.ThrowIfNull(arquivo);
            ValidarNomeDeArquivo(arquivo.Nome);
            if (!caminhos.Add(arquivo.Nome))
                throw new ArgumentException($"O arquivo {arquivo.Nome} aparece mais de uma vez.", nameof(arquivos));
            lista.Add(new ArquivoDeApoioDaSkill(arquivo.Nome, Normalizar(arquivo.Conteudo, $"O arquivo {arquivo.Nome}")));
        }
        if (lista.Count > MaximoDeArquivos)
            throw new ArgumentException($"A skill passa de {MaximoDeArquivos} arquivos de apoio.", nameof(arquivos));
        Arquivos = lista.OrderBy(arquivo => arquivo.Nome, StringComparer.Ordinal).ToArray();

        var total = Bytes(Instrucoes, NomeDasInstrucoes) + Bytes(Descricao, "a descrição") +
            Arquivos.Sum(arquivo => Bytes(arquivo.Conteudo, arquivo.Nome));
        if (total > MaximoDeBytesNoTotal)
            throw new ArgumentException($"A skill passa de {MaximoDeBytesNoTotal / 1024} KiB no total.", nameof(arquivos));

        RecusarCredencial(Descricao, "na descrição", json: false);
        RecusarCredencial(Instrucoes, "nas instruções", json: false);
        foreach (var arquivo in Arquivos)
            RecusarCredencial(arquivo.Conteudo, $"em {arquivo.Nome}",
                json: arquivo.Nome.EndsWith(".json", StringComparison.OrdinalIgnoreCase));
    }

    public string Nome { get; }
    public string Descricao { get; }
    public string Instrucoes { get; }
    // Ordenados pelo caminho (ordinal).
    public IReadOnlyList<ArquivoDeApoioDaSkill> Arquivos { get; }

    // Caminho relativo de arquivo de apoio: segmentos sem "." inicial (nem "..", nem oculto), "/" como separador e
    // extensão de texto permitida. O SKILL.md da raiz são as instruções, não um arquivo de apoio.
    public static void ValidarNomeDeArquivo(string? caminho)
    {
        if (string.IsNullOrEmpty(caminho) || caminho.Length > TamanhoMaximoDoNomeDeArquivo)
            throw new ArgumentException("Caminho de arquivo da skill vazio ou longo demais.", nameof(caminho));
        // Antes das outras regras, cujas mensagens repetem o caminho.
        RecusarCredencialNoCaminho(caminho);
        var segmentos = caminho.Split('/');
        if (segmentos.Length > MaximoDeNiveis || !segmentos.All(segmento => Segmento.IsMatch(segmento)) ||
            segmentos[^1].EndsWith('.'))
            throw new ArgumentException(
                $"Caminho {caminho} recusado: use um caminho relativo dentro da pasta da skill, com até {MaximoDeNiveis} " +
                "níveis, sem \"..\", sem arquivo oculto e só com letras, números, \".\", \"-\" e \"_\".", nameof(caminho));
        if (!ExtensaoPermitida(caminho))
            throw new ArgumentException(
                $"O arquivo {caminho} não é de texto permitido ({string.Join(", ", ExtensoesPermitidas)}). Scripts e binários " +
                "não entram em skills.", nameof(caminho));
        if (string.Equals(caminho, NomeDasInstrucoes, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("O SKILL.md da raiz são as instruções, não um arquivo de apoio.", nameof(caminho));
    }

    // O caminho é gravado e entregue à sessão como o conteúdo: credencial nele é recusada pela InspecaoDeCredenciais,
    // sem repetir o caminho na mensagem.
    public static void RecusarCredencialNoCaminho(string caminho)
    {
        if (InspecaoDeCredenciais.EmTexto(caminho) is not null)
            throw new ArgumentException(
                "Possível credencial no caminho de um arquivo da skill. Credenciais nunca entram em skills; renomeie o arquivo.");
    }

    public static bool ExtensaoPermitida(string caminho)
    {
        var nome = caminho[(caminho.LastIndexOf('/') + 1)..];
        var ponto = nome.LastIndexOf('.');
        return ponto > 0 && ExtensoesPermitidas.Contains(nome[(ponto + 1)..], StringComparer.Ordinal);
    }

    public string JsonCanonico()
    {
        using var buffer = new MemoryStream();
        using (var json = new Utf8JsonWriter(buffer))
        {
            json.WriteStartObject();
            json.WriteString("formato", VersaoDoFormato.ToString(CultureInfo.InvariantCulture));
            json.WriteString("nome", Nome);
            json.WriteString("descricao", Descricao);
            json.WriteString("instrucoes", Instrucoes);
            json.WriteStartArray("arquivos");
            foreach (var arquivo in Arquivos)
            {
                json.WriteStartObject();
                json.WriteString("nome", arquivo.Nome);
                json.WriteString("conteudo", arquivo.Conteudo);
                json.WriteEndObject();
            }
            json.WriteEndArray();
            json.WriteEndObject();
        }
        return Encoding.UTF8.GetString(buffer.ToArray());
    }

    public string Hash() => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(JsonCanonico())));

    // Reconstrói o conteúdo do JSON gravado, pelas mesmas validações (credencial inclusive). Formato desconhecido, campo
    // ausente ou valor inválido falham (ArgumentException, JsonException, FormatException, KeyNotFoundException ou
    // InvalidOperationException).
    public static ConteudoDaSkill Ler(string json)
    {
        ArgumentNullException.ThrowIfNull(json);
        using var documento = JsonDocument.Parse(json);
        var raiz = documento.RootElement;
        if (raiz.GetProperty("formato").GetString() != VersaoDoFormato.ToString(CultureInfo.InvariantCulture))
            throw new FormatException("Formato de skill desconhecido.");
        var arquivos = raiz.GetProperty("arquivos").EnumerateArray()
            .Select(arquivo => new ArquivoDeApoioDaSkill(Obrigatorio(arquivo, "nome"), Obrigatorio(arquivo, "conteudo")))
            .ToArray();
        return new ConteudoDaSkill(Obrigatorio(raiz, "nome"), Obrigatorio(raiz, "descricao"), Obrigatorio(raiz, "instrucoes"),
            arquivos);
    }

    private static string Obrigatorio(JsonElement elemento, string nome) =>
        elemento.GetProperty(nome).GetString() ?? throw new FormatException($"Campo {nome} ausente.");

    // Quebra de linha única, sem BOM e sem caractere de controle além de tabulação e quebra de linha. O resultado é ponto
    // fixo: normalizar de novo não muda nada, para a releitura do JSON gravado (VersaoDaSkill.LerIntegro) reproduzir o
    // mesmo texto e o mesmo hash.
    private static string Normalizar(string? texto, string oQue) => PontoFixo(texto, oQue, aparar: false);

    // Como Normalizar, também sem espaço nas pontas. Aparar pode expor um BOM que estava depois de espaço ou quebra de
    // linha ("\n\uFEFFtexto"), e tirar o BOM pode expor espaço: repete até nada mudar.
    private static string NormalizarAparado(string? texto, string oQue) => PontoFixo(texto, oQue, aparar: true);

    private static string PontoFixo(string? texto, string oQue, bool aparar)
    {
        ArgumentNullException.ThrowIfNull(texto);
        if (texto.Any(caractere => char.IsControl(caractere) && caractere is not ('\n' or '\t' or '\r')))
            throw new ArgumentException($"{oQue} tem caractere de controle: skills são só texto.");
        var atual = texto;
        while (true)
        {
            // Cada passo só encurta o texto ou troca "\r" por "\n": termina.
            var proximo = atual.TrimStart('\uFEFF').Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
            if (aparar) proximo = proximo.Trim();
            if (proximo == atual) return atual;
            atual = proximo;
        }
    }

    private static int Bytes(string texto, string onde)
    {
        int bytes;
        try
        {
            bytes = Utf8Estrito.GetByteCount(texto);
        }
        catch (ArgumentException)
        {
            throw new ArgumentException($"{onde} não é texto Unicode válido.");
        }
        if (bytes > MaximoDeBytesPorArquivo)
            throw new ArgumentException($"{onde} passa de {MaximoDeBytesPorArquivo / 1024} KiB.");
        return bytes;
    }

    private static void RecusarCredencial(string texto, string onde, bool json)
    {
        if (InspecaoDeCredenciais.EmTexto(texto) is not null || (json && InspecaoDeCredenciais.EmJson(texto) is not null))
            throw new ArgumentException(
                $"Possível credencial {onde}. Credenciais nunca entram em skills; reescreva sem o valor ou use uma referência " +
                "secret://.");
    }
}
