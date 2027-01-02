using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Win32.SafeHandles;

namespace Dante.Infrastructure.Agentes.Sandbox;

// Token de longa duração do Claude lido da referência do host (#512, AD-169). O texto nunca sai por ToString: o objeto pode
// cair num log ou numa mensagem de teste sem levar o token. Só a sessão de escrita o recebe, por descritor (#513, AD-170).
internal sealed class TokenDeLongaDuracao(string token, DateTimeOffset venceEm)
{
    internal string Token { get; } = token;
    internal DateTimeOffset VenceEm { get; } = venceEm;

    public override string ToString() => $"token de longa duração (vence em {VenceEm:u})";
}

// Leitura segura da referência do token de longa duração (#512, AD-169), configurada no host por caminho. Regras, na ordem:
// * caminho percorrido componente a componente sem seguir link (O_PATH | O_NOFOLLOW): um link em qualquer diretório do caminho recusa;
// * arquivo regular, conferido antes de abrir (sem seguir link) e de novo no descritor aberto: link simbólico, FIFO, socket,
//   dispositivo e diretório são recusados sem nunca bloquear (a abertura usa O_NOFOLLOW e O_NONBLOCK);
// * do usuário do Worker, com permissão exatamente 0600, e no máximo TamanhoMaximo bytes;
// * JSON estrito: objeto com exatamente token (texto sem espaço nem controle) e venceEm (data, hora com segundos e fuso, como
//   2027-12-21T00:00:00Z), sem chave repetida em nenhum nível, sem comentário nem campo a mais, só UTF-8 e escapes válidos.
// Nunca lança: a recusa é um motivo seguro (qual regra falhou), sem o token nem trecho do arquivo.
[System.Runtime.Versioning.SupportedOSPlatform("linux")]
internal static partial class ReferenciaDoTokenDeLongaDuracao
{
    internal const int TamanhoMaximo = 4096;

    // Nulo quando a referência serve; senão o motivo da recusa.
    internal static string? Ler(string caminho, out TokenDeLongaDuracao? token)
    {
        token = null;
        try
        {
            if (NoFollow() is not { } noFollow) return "arquitetura do host sem suporte à abertura segura";
            if (Componentes(caminho, out var componentes) is { } recusaDoCaminho) return recusaDoCaminho;

            // Cada diretório do caminho é aberto a partir do anterior com O_PATH | O_NOFOLLOW e conferido no descritor: um link
            // simbólico em qualquer componente, não só no último, recusa a referência, e o arquivo é aberto relativo ao diretório já
            // conferido, que um rename posterior do caminho não troca.
            var diretorio = open("/", OPath | OCloExec);
            if (diretorio < 0) return "arquivo ilegível";
            try
            {
                var metadados = new byte[TamanhoDoStatx];
                foreach (var componente in componentes[..^1])
                {
                    var proximo = openat(diretorio, componente, OPath | noFollow | OCloExec);
                    if (proximo < 0) return Marshal.GetLastPInvokeError() == Enoent ? "arquivo ausente" : "arquivo ilegível";
                    close(diretorio);
                    diretorio = proximo;
                    if (statx(diretorio, "", AtEmptyPath | AtSymlinkNoFollow, StatxBasico, metadados) != 0) return "arquivo ilegível";
                    var tipo = BitConverter.ToUInt16(metadados, 28) & SIfMt;
                    if (tipo == SIfLnk) return "o caminho atravessa um link simbólico";
                    if (tipo != SIfDir) return "componente do caminho não é diretório";
                }
                var nome = componentes[^1];
                if (statx(diretorio, nome, AtSymlinkNoFollow, StatxBasico, metadados) != 0)
                    return Marshal.GetLastPInvokeError() == Enoent ? "arquivo ausente" : "arquivo ilegível";
                if (Conferir(metadados) is { } recusaAntes) return recusaAntes;

                var fd = openat(diretorio, nome, ORdOnly | noFollow | ONonBlock | OCloExec | ONoCtty);
                if (fd < 0)
                    return Marshal.GetLastPInvokeError() switch
                    {
                        Eloop => "é um link simbólico",
                        Enxio => "não é arquivo regular",
                        Enoent => "arquivo ausente",
                        _ => "arquivo ilegível"
                    };
                using var handle = new SafeFileHandle(fd, ownsHandle: true);
                // O nome pode ter trocado entre a conferência e a abertura: vale o que foi aberto.
                if (statx(fd, "", AtEmptyPath, StatxBasico, metadados) != 0) return "arquivo ilegível";
                if (Conferir(metadados) is { } recusaAberto) return recusaAberto;

                var buffer = new byte[TamanhoMaximo + 1];
                var lidos = 0;
                while (lidos < buffer.Length)
                {
                    var n = RandomAccess.Read(handle, buffer.AsSpan(lidos), lidos);
                    if (n == 0) break;
                    lidos += n;
                }
                if (lidos > TamanhoMaximo) return $"arquivo maior que {TamanhoMaximo} bytes";
                return Interpretar(buffer.AsSpan(0, lidos), out token);
            }
            finally
            {
                close(diretorio);
            }
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            // Só o tipo: a mensagem de uma exceção poderia citar o conteúdo.
            return "leitura falhou (" + exception.GetType().Name + ")";
        }
    }

    // A única interpretação do caminho configurado (#513, AD-170): a leitura percorre estes componentes, e a conferência das montagens
    // identifica a referência pelo mesmo caminho canônico. Barras repetidas ou finais somem aqui ("/w//ref.json/" é "/w/ref.json"),
    // então o arquivo que a leitura abre é exatamente o que a conferência protege. Nulo quando o caminho serve; senão o motivo.
    internal static string? Componentes(string caminho, out string[] componentes)
    {
        componentes = [];
        if (!caminho.StartsWith('/')) return "caminho não é absoluto";
        // A libc recebe o caminho como UTF-8 terminado em NUL: um NUL no meio truncaria o componente depois das conferências
        // feitas sobre a string .NET (/base/..\0x vira "..", ref.json\0x vira "ref.json"), e um UTF-16 malformado seria
        // trocado por U+FFFD. O caminho inteiro precisa chegar ao kernel exatamente como foi conferido.
        if (caminho.Contains('\0')) return "caminho com caractere nulo";
        if (!TextoBemFormado(caminho)) return "caminho com texto inválido";
        componentes = caminho.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (componentes.Length == 0) return "é um diretório";
        if (componentes.Any(c => c is "." or "..")) return "caminho com . ou ..";
        return null;
    }

    // Caminho canônico que a leitura usaria, ou nulo quando ela recusaria o caminho antes de abrir qualquer coisa.
    internal static string? Canonico(string caminho) =>
        Componentes(caminho, out var componentes) is null ? "/" + string.Join('/', componentes) : null;

    // Tipo, dono, permissão e tamanho do statx (layout fixo do kernel, igual em toda arquitetura).
    private static string? Conferir(byte[] statx) => Conferir(BitConverter.ToUInt32(statx, 20), BitConverter.ToUInt16(statx, 28),
        BitConverter.ToUInt64(statx, 40), geteuid());

    // Separada dos metadados do kernel para a regra (inclusive a do dono, que exigiria outro usuário) ser testada sem privilégio.
    internal static string? Conferir(uint uid, int modo, ulong tamanho, uint usuarioDoWorker)
    {
        var tipo = modo & SIfMt;
        if (tipo != SIfReg)
            return tipo switch
            {
                SIfLnk => "é um link simbólico",
                SIfIfo => "é um FIFO",
                SIfSock => "é um socket",
                SIfChr or SIfBlk => "é um dispositivo",
                SIfDir => "é um diretório",
                _ => "não é arquivo regular"
            };
        if (uid != usuarioDoWorker) return "não pertence ao usuário do Worker";
        if ((modo & 0xFFF) != 0x180) return "permissão diferente de 0600";
        if (tamanho > TamanhoMaximo) return $"arquivo maior que {TamanhoMaximo} bytes";
        return null;
    }

    internal static string? Interpretar(ReadOnlySpan<byte> conteudo, out TokenDeLongaDuracao? token)
    {
        token = null;
        if (conteudo.StartsWith("\xEF\xBB\xBF"u8)) conteudo = conteudo[3..];
        var opcoes = new JsonReaderOptions { CommentHandling = JsonCommentHandling.Disallow, AllowTrailingCommas = false, MaxDepth = 16 };
        // Bytes que não são UTF-8 e escapes de substituto isolado (\uD800) não viram texto: GetString lançaria
        // InvalidOperationException, que não é JsonException. Conferidos antes, em todo nome e valor, com motivo próprio.
        if (!System.Text.Unicode.Utf8.IsValid(conteudo)) return TextoInvalido;
        try
        {
            if (Percorrer(conteudo, opcoes) is { } recusa) return recusa;
            using var documento = JsonDocument.Parse(conteudo.ToArray(), new JsonDocumentOptions
            {
                CommentHandling = JsonCommentHandling.Disallow, AllowTrailingCommas = false, MaxDepth = 16
            });
            if (documento.RootElement.ValueKind != JsonValueKind.Object) return "JSON não é um objeto";
            JsonElement? texto = null, vence = null;
            foreach (var propriedade in documento.RootElement.EnumerateObject())
                switch (propriedade.Name)
                {
                    case "token": texto = propriedade.Value; break;
                    case "venceEm": vence = propriedade.Value; break;
                    default: return "JSON com campo desconhecido";
                }
            if (texto is not { } t) return "campo token ausente";
            if (vence is not { } v) return "campo venceEm ausente";
            if (t.ValueKind != JsonValueKind.String) return "campo token não é texto";
            if (v.ValueKind != JsonValueKind.String) return "campo venceEm não é texto";
            var valor = t.GetString()!;
            if (valor.Length == 0 || valor.Any(c => char.IsWhiteSpace(c) || char.IsControl(c)))
                return "campo token vazio ou com espaço";
            var data = v.GetString()!;
            if (!DataCompleta().IsMatch(data)) return "campo venceEm sem data, hora e fuso completos (ex.: 2027-12-21T00:00:00Z)";
            if (!DateTimeOffset.TryParse(data, CultureInfo.InvariantCulture, DateTimeStyles.None, out var venceEm))
                return "campo venceEm fora do intervalo de datas válidas";
            token = new TokenDeLongaDuracao(valor, venceEm);
            return null;
        }
        catch (JsonException)
        {
            return "JSON inválido";
        }
        catch (InvalidOperationException)
        {
            return TextoInvalido;
        }
    }

    private const string TextoInvalido = "JSON com texto inválido (UTF-8 ou escape Unicode)";

    // Percorre o documento inteiro: uma chave repetida em qualquer objeto, em qualquer nível, recusa. Escapes contam como o texto
    // que representam ("tok\u0065n" repete "token"). Todo nome e todo valor de texto é decodificado aqui, então um escape inválido
    // em qualquer lugar recusa com motivo, antes da leitura dos campos.
    private static string? Percorrer(ReadOnlySpan<byte> conteudo, JsonReaderOptions opcoes)
    {
        var leitor = new Utf8JsonReader(conteudo, opcoes);
        var objetos = new Stack<HashSet<string>?>();
        try
        {
            while (leitor.Read())
                switch (leitor.TokenType)
                {
                    case JsonTokenType.StartObject: objetos.Push(new HashSet<string>(StringComparer.Ordinal)); break;
                    case JsonTokenType.StartArray: objetos.Push(null); break;
                    case JsonTokenType.EndObject or JsonTokenType.EndArray: objetos.Pop(); break;
                    case JsonTokenType.PropertyName:
                        if (!objetos.Peek()!.Add(leitor.GetString()!)) return "JSON com chave repetida";
                        break;
                    case JsonTokenType.String: _ = leitor.GetString(); break;
                }
        }
        catch (InvalidOperationException)
        {
            return TextoInvalido;
        }
        return null;
    }

    // RFC 3339: data, hora com segundos (fração opcional) e fuso. Sem data ou sem fuso, a leitura completaria com o dia ou o fuso
    // correntes.
    private static bool TextoBemFormado(string texto)
    {
        try
        {
            _ = new System.Text.UTF8Encoding(false, throwOnInvalidBytes: true).GetByteCount(texto);
            return true;
        }
        catch (System.Text.EncoderFallbackException)
        {
            return false;
        }
    }

    // RFC 3339 estrito: \z é o fim absoluto (o $ aceitaria um LF final, que o TryParse toleraria como espaço) e [0-9], não \d,
    // que em .NET aceita dígitos de outros sistemas de numeração.
    [GeneratedRegex(@"\A[0-9]{4}-[0-9]{2}-[0-9]{2}T[0-9]{2}:[0-9]{2}:[0-9]{2}(\.[0-9]{1,7})?(Z|[+-][0-9]{2}:[0-9]{2})\z", RegexOptions.CultureInvariant)]
    private static partial Regex DataCompleta();

    // O_NOFOLLOW muda de valor entre arquiteturas; as demais flags usadas são iguais nelas.
    private static int? NoFollow() => RuntimeInformation.ProcessArchitecture switch
    {
        Architecture.X64 or Architecture.X86 or Architecture.RiscV64 or Architecture.LoongArch64 or Architecture.S390x => 0x20000,
        Architecture.Arm64 or Architecture.Arm or Architecture.Ppc64le => 0x8000,
        _ => null
    };

    private const int TamanhoDoStatx = 256;
    private const int AtFdCwd = -100;
    private const int AtSymlinkNoFollow = 0x100;
    private const int AtEmptyPath = 0x1000;
    private const uint StatxBasico = 0x7ff;
    // O_PATH é igual nas arquiteturas mapeadas em NoFollow.
    private const int ORdOnly = 0, ONoCtty = 0x100, ONonBlock = 0x800, OCloExec = 0x80000, OPath = 0x200000;
    private const int Enoent = 2, Enxio = 6, Eloop = 40;
    private const int SIfMt = 0xF000, SIfSock = 0xC000, SIfLnk = 0xA000, SIfReg = 0x8000, SIfBlk = 0x6000, SIfDir = 0x4000,
        SIfChr = 0x2000, SIfIfo = 0x1000;

    [DllImport("libc", SetLastError = true)] private static extern int open(string path, int flags);
    [DllImport("libc", SetLastError = true)] private static extern int openat(int dirfd, string path, int flags);
    [DllImport("libc")] private static extern int close(int fd);
    [DllImport("libc", SetLastError = true)] private static extern int statx(int dirfd, string path, int flags, uint mask, byte[] buffer);
    [DllImport("libc")] private static extern uint geteuid();
}
