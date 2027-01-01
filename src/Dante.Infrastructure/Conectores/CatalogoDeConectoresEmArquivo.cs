using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using Dante.Application.Conectores;
using Dante.Domain.Execucoes;
using Dante.Infrastructure.Agentes;
using Dante.Infrastructure.Agentes.Sandbox;
using Dante.Infrastructure.Contextos;
using Dante.Infrastructure.IntegracaoDeCodigo;
using Microsoft.Win32.SafeHandles;

namespace Dante.Infrastructure.Conectores;

// Catálogo de conectores MCP externos guardado pelo dono do host (#404, AD-117), no mesmo padrão das políticas da esteira
// (AD-80): um arquivo <id>.json por conector num diretório do host (Conectores:Diretorio, padrão ~/.dante/conectores),
// lido a cada consulta, com formato fechado e o SHA-256 dos bytes lidos.
//
//   { "versao": 1, "id": "busca", "transporte": "stdio",
//     "executavel": "/opt/mcp/busca", "argumentos": ["--stdio"],          (stdio)   ou   "url": "https://..."   (http)
//     "leitura": ["/opt/mcp"],                                             (stdio, opcional: visível só leitura no sandbox)
//     "credencial": { "referencia": "secret://host/BUSCA_TOKEN", "variavel": "BUSCA_API_KEY" },   (opcional; http sem variável)
//     "limites": { "prazoSegundos": 20, "tamanhoMaximoDaRespostaKiB": 256, "memoriaMiB": 256, "tarefas": 32 },
//     "ferramentas": [ { "nome": "buscar", "risco": "leitura", "schema": { "type": "object", ... } },
//                      { "nome": "criar", "risco": "efeito_externo", "schema": { ... }, "conferencia": "buscar" } ] }
//                                                         (conferencia, opcional, #426: leitura que informa o estado de um Incerto)
//
// Fail closed por arquivo: link, FIFO ou outro arquivo especial, arquivo grande demais, ilegível, JSON inválido, campo
// desconhecido ou repetido, valor fora da faixa, id diferente do nome do arquivo, ou credencial que aponta para uma
// variável reservada do Worker desabilitam só aquele conector, com o motivo. O diretório em si (link, dentro de um repositório Git, caminho relativo) recusa o catálogo
// inteiro. Diretório ausente: nenhum conector.
internal sealed class CatalogoDeConectoresEmArquivo(string diretorio, RepositoryRegistry cadastro) : ICatalogoDeConectores
{
    internal const string ChaveDoDiretorio = "Conectores:Diretorio";
    internal const int TamanhoMaximo = 64 * 1024;
    internal const int MaximoDeArquivos = 50;

    private static readonly string[] Campos =
        ["versao", "id", "transporte", "executavel", "argumentos", "leitura", "url", "credencial", "limites", "ferramentas"];
    private static readonly string[] CamposDaCredencial = ["referencia", "variavel"];
    private static readonly string[] CamposDosLimites = ["prazoSegundos", "tamanhoMaximoDaRespostaKiB", "memoriaMiB", "tarefas"];
    private static readonly string[] CamposDaFerramenta = ["nome", "risco", "schema", "conferencia"];

    // Variáveis que o cliente sempre define no processo do conector; a credencial não pode substituí-las.
    internal static readonly string[] VariaveisFixas = ["PATH", "HOME", "TMPDIR", "LANG"];

    internal static string DiretorioPadrao =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".dante", "conectores");

    public CatalogoDeConectoresLido Ler()
    {
        if (!Path.IsPathFullyQualified(diretorio))
            return new([], "O diretório dos conectores precisa ser um caminho absoluto do host; nenhum conector foi lido.");
        FileInfo[] arquivos;
        try
        {
            var pasta = new DirectoryInfo(Path.GetFullPath(diretorio));
            if (!pasta.Exists) return new([]);
            // Link em qualquer componente, não só no último: um ancestral simbólico faria DentroDeRepositorio percorrer os
            // ancestrais aparentes e não achar o .git real do destino.
            if (PassaPorLink(pasta.FullName))
                return new([], "O diretório dos conectores passa por link; nenhum conector foi lido.");
            if (ArquivosDaEsteira.DentroDeRepositorio(pasta, cadastro))
                return new([], "O diretório dos conectores está dentro de um repositório Git; mova-o para fora.");
            arquivos = pasta.EnumerateFiles("*.json").OrderBy(a => a.Name, StringComparer.Ordinal).ToArray();
        }
        catch (Exception falha) when (falha is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            return new([], "O diretório dos conectores não pôde ser lido; nenhum conector foi lido.");
        }
        if (arquivos.Length > MaximoDeArquivos)
            return new([], $"O diretório dos conectores tem mais de {MaximoDeArquivos} arquivos; nenhum conector foi lido.");
        return new(arquivos.Select(LerArquivo).ToArray());
    }

    private static bool PassaPorLink(string caminho)
    {
        try { CaminhosDoSandbox.SemLinks(caminho, "Diretório dos conectores"); return false; }
        catch (AgentProcessStartException) { return true; }
    }

    internal static ArquivoDeConector LerArquivo(FileInfo arquivo)
    {
        var id = Path.GetFileNameWithoutExtension(arquivo.Name);
        if (arquivo.LinkTarget is not null) return ArquivoDeConector.Invalido(id, null, "O arquivo do conector é um link.");
        byte[] bytes;
        try
        {
            using var handle = AbrirArquivoComum(arquivo.FullName);
            if (handle is null) return ArquivoDeConector.Invalido(id, null, "O arquivo do conector não é um arquivo comum.");
            var buffer = new byte[TamanhoMaximo + 1];
            int total = 0, lidos;
            while (total < buffer.Length && (lidos = RandomAccess.Read(handle, buffer.AsSpan(total), total)) > 0) total += lidos;
            if (total > TamanhoMaximo)
                return ArquivoDeConector.Invalido(id, null, $"O arquivo do conector passa de {TamanhoMaximo / 1024} KiB.");
            bytes = buffer[..total];
        }
        catch (Exception falha) when (falha is IOException or UnauthorizedAccessException)
        {
            return ArquivoDeConector.Invalido(id, null, "O arquivo do conector não pôde ser lido.");
        }
        return Interpretar(id, bytes);
    }

    // Abre só arquivo comum, sem bloquear. Um FIFO (ou dispositivo) com nome .json travaria a abertura síncrona até
    // aparecer um escritor, antes de qualquer prazo. No Linux, a abertura é O_NONBLOCK | O_NOFOLLOW e o tipo é conferido
    // pelo próprio handle (statx); não sendo arquivo comum, devolve null. No Windows não há FIFO no sistema de arquivos.
    // Em outro sistema, a leitura é recusada (IOException), sem alternativa.
    private static SafeFileHandle? AbrirArquivoComum(string caminho)
    {
        if (OperatingSystem.IsWindows()) return File.OpenHandle(caminho, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (!OperatingSystem.IsLinux() || RuntimeInformation.ProcessArchitecture is not (Architecture.X64 or Architecture.Arm64))
            throw new IOException("Leitura sem bloqueio indisponível neste sistema.");
        var noFollow = RuntimeInformation.ProcessArchitecture == Architecture.Arm64 ? 0x8000 : 0x20000;
        var fd = open(caminho, ONonBlock | OCloExec | noFollow);
        if (fd < 0)
            return Marshal.GetLastPInvokeError() == Eloop ? null : throw new IOException("O arquivo não pôde ser aberto.");
        var handle = new SafeFileHandle(fd, ownsHandle: true);
        var estado = new byte[256];
        if (statx(handle, "", AtEmptyPath, StatxTipo, estado) == 0 &&
            (BinaryPrimitives.ReadUInt16LittleEndian(estado.AsSpan(28)) & TipoDoArquivo) == ArquivoComum)
            return handle;
        handle.Dispose();
        return null;
    }

    private const int ONonBlock = 0x800, OCloExec = 0x80000, Eloop = 40;
    private const int AtEmptyPath = 0x1000, StatxTipo = 0x1, TipoDoArquivo = 0xF000, ArquivoComum = 0x8000;

    [DllImport("libc", SetLastError = true)]
    private static extern int open([MarshalAs(UnmanagedType.LPUTF8Str)] string caminho, int flags);

    [DllImport("libc", SetLastError = true)]
    private static extern int statx(SafeFileHandle fd, [MarshalAs(UnmanagedType.LPUTF8Str)] string caminho, int flags,
        int mascara, byte[] estado);

    internal static ArquivoDeConector Interpretar(string id, byte[] bytes)
    {
        var hash = Convert.ToHexStringLower(SHA256.HashData(bytes));
        try
        {
            using var documento = JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = 32 });
            var raiz = Objeto(documento.RootElement, Campos, "conector");
            var idDoArquivo = Texto(raiz, "id");
            if (!string.Equals(idDoArquivo, id, StringComparison.Ordinal))
                throw new ArquivoInvalido("O id do conector difere do nome do arquivo.");
            var transporte = Texto(raiz, "transporte") switch
            {
                "stdio" => TransporteDoConector.Stdio,
                "http" => TransporteDoConector.Http,
                _ => throw new ArquivoInvalido("O transporte do conector é stdio ou http.")
            };
            string? referencia = null, variavel = null;
            if (raiz.TryGetProperty("credencial", out var credencial))
            {
                Objeto(credencial, CamposDaCredencial, "credencial");
                referencia = Texto(credencial, "referencia");
                variavel = credencial.TryGetProperty("variavel", out _) ? Texto(credencial, "variavel") : null;
            }
            var limites = Objeto(Exigir(raiz, "limites"), CamposDosLimites, "limites");
            var ferramentas = Exigir(raiz, "ferramentas");
            if (ferramentas.ValueKind != JsonValueKind.Array || ferramentas.GetArrayLength() > DefinicaoDeConector.MaximoDeFerramentas)
                throw new ArquivoInvalido($"As ferramentas são uma lista de até {DefinicaoDeConector.MaximoDeFerramentas} itens.");
            var argumentos = raiz.TryGetProperty("argumentos", out var lista)
                ? lista.ValueKind == JsonValueKind.Array && lista.GetArrayLength() <= DefinicaoDeConector.MaximoDeArgumentos
                    ? lista.EnumerateArray().Select(a => a.ValueKind == JsonValueKind.String ? a.GetString()!
                        : throw new ArquivoInvalido("Os argumentos do conector são textos.")).ToArray()
                    : throw new ArquivoInvalido($"Os argumentos são uma lista de até {DefinicaoDeConector.MaximoDeArgumentos} textos.")
                : null;
            var leitura = raiz.TryGetProperty("leitura", out var diretorios)
                ? diretorios.ValueKind == JsonValueKind.Array &&
                  diretorios.GetArrayLength() <= DefinicaoDeConector.MaximoDeDiretoriosDeLeitura
                    ? diretorios.EnumerateArray().Select(d => d.ValueKind == JsonValueKind.String ? d.GetString()!
                        : throw new ArquivoInvalido("Os diretórios de leitura do conector são textos.")).ToArray()
                    : throw new ArquivoInvalido(
                        $"A leitura é uma lista de até {DefinicaoDeConector.MaximoDeDiretoriosDeLeitura} diretórios.")
                : null;
            Uri? url = null;
            if (raiz.TryGetProperty("url", out _) && !Uri.TryCreate(Texto(raiz, "url"), UriKind.Absolute, out url))
                throw new ArquivoInvalido("A URL do conector é inválida.");

            var definicao = new DefinicaoDeConector(idDoArquivo, Inteiro(raiz, "versao"), transporte,
                raiz.TryGetProperty("executavel", out _) ? Texto(raiz, "executavel") : null, argumentos, url, referencia, variavel,
                new LimitesDoConector(Inteiro(limites, "prazoSegundos"), Inteiro(limites, "tamanhoMaximoDaRespostaKiB"),
                    Inteiro(limites, "memoriaMiB"), Inteiro(limites, "tarefas")),
                ferramentas.EnumerateArray().Select(Ferramenta).ToArray(), hash, leitura);

            // A credencial do conector nunca é uma credencial do Worker (Telegram, GitHub App, CI, banco, Brain...), e não
            // substitui o ambiente fixo do processo.
            if (definicao.VariavelDoHost is { } doHost && PoliticaDeAmbienteDosAgentes.Reservada(doHost))
                throw new ArquivoInvalido("A credencial do conector aponta para uma variável reservada do Worker.");
            if (definicao.VariavelDaCredencial is { } noConector &&
                (VariaveisFixas.Contains(noConector, StringComparer.OrdinalIgnoreCase) || PoliticaDeAmbienteDosAgentes.Reservada(noConector)))
                throw new ArquivoInvalido("A variável que recebe a credencial no conector é reservada.");
            return ArquivoDeConector.Valido(definicao);
        }
        catch (ArquivoInvalido falha)
        {
            return ArquivoDeConector.Invalido(id, hash, falha.Message);
        }
        catch (ArgumentException falha)
        {
            var motivo = falha.ParamName is { } parametro ? falha.Message.Replace($" (Parameter '{parametro}')", "") : falha.Message;
            return ArquivoDeConector.Invalido(id, hash, motivo);
        }
        catch (Exception falha) when (falha is JsonException or FormatException or InvalidOperationException)
        {
            return ArquivoDeConector.Invalido(id, hash, "O arquivo do conector não é um JSON válido no formato do catálogo.");
        }
    }

    private static FerramentaDeclarada Ferramenta(JsonElement elemento)
    {
        Objeto(elemento, CamposDaFerramenta, "ferramenta");
        var risco = Texto(elemento, "risco") switch
        {
            "leitura" => ClasseDeRisco.Leitura,
            "efeito_externo" => ClasseDeRisco.EfeitoExterno,
            _ => throw new ArquivoInvalido("O risco de uma ferramenta é leitura ou efeito_externo.")
        };
        string hash, forma;
        try
        {
            var schema = Exigir(elemento, "schema");
            (hash, forma) = (SchemaCanonico.Hash(schema), SchemaCanonico.Forma(schema));
        }
        catch (FormatException) { throw new ArquivoInvalido("O schema de uma ferramenta precisa ser um objeto JSON sem chave repetida."); }
        return new FerramentaDeclarada(Texto(elemento, "nome"), risco, hash, forma,
            elemento.TryGetProperty("conferencia", out _) ? Texto(elemento, "conferencia") : null);
    }

    private static JsonElement Objeto(JsonElement elemento, string[] campos, string nome)
    {
        if (elemento.ValueKind != JsonValueKind.Object) throw new ArquivoInvalido($"O campo {nome} precisa ser um objeto.");
        var nomes = elemento.EnumerateObject().Select(p => p.Name).ToArray();
        if (nomes.Distinct(StringComparer.Ordinal).Count() != nomes.Length)
            throw new ArquivoInvalido($"Campo repetido em {nome}.");
        if (nomes.FirstOrDefault(n => !campos.Contains(n, StringComparer.Ordinal)) is { } desconhecido)
            throw new ArquivoInvalido($"Campo desconhecido em {nome}: {Curto(desconhecido)}.");
        return elemento;
    }

    private static JsonElement Exigir(JsonElement objeto, string campo) =>
        objeto.TryGetProperty(campo, out var valor) ? valor : throw new ArquivoInvalido($"Campo obrigatório ausente: {campo}.");

    private static string Texto(JsonElement objeto, string campo) =>
        Exigir(objeto, campo) is { ValueKind: JsonValueKind.String } valor ? valor.GetString()!
            : throw new ArquivoInvalido($"O campo {campo} precisa ser texto.");

    private static int Inteiro(JsonElement objeto, string campo) =>
        Exigir(objeto, campo) is { ValueKind: JsonValueKind.Number } valor && valor.TryGetInt32(out var numero) ? numero
            : throw new ArquivoInvalido($"O campo {campo} precisa ser um inteiro.");

    // Um nome de campo vem do arquivo: entra no motivo só curto e sem controle.
    private static string Curto(string texto) =>
        new(texto.Take(40).Select(c => char.IsControl(c) ? '?' : c).ToArray());

    private sealed class ArquivoInvalido(string motivo) : Exception(motivo);
}
