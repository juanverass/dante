using System.Runtime.InteropServices;
using System.Text;

namespace Dante.Infrastructure.Agentes.Sandbox;

// A referência do token de longa duração (#512, AD-169) nunca é alcançável por uma montagem de sandbox (#513, AD-170), em nenhum
// perfil: escrita, leitura, revisão, leitura isolada, validação e servidor de ferramentas. A conferência roda sobre os argumentos
// efetivos de cada bwrap, imediatamente antes de cada lançamento (cada etapa da validação, cada processo servidor), e não sobre uma
// lista de caminhos conhecidos: toda origem de --bind, --ro-bind, --dev-bind (e as variantes -try) entra.
//
// A referência é identificada pelo mesmo caminho canônico que a leitura abre (ReferenciaDoTokenDeLongaDuracao.Componentes: barra
// final ou repetida não muda o arquivo). Só ENOENT prova ausência; qualquer outro erro ao identificá-la recusa todas as sessões.
//
// A comparação é por identidade do sistema de arquivos, não por texto do caminho:
// * a referência e cada diretório acima dela (do caminho real, sem links) formam o conjunto protegido;
// * a posição da referência dentro do seu sistema de arquivos (dispositivo e caminho a partir da raiz, pelo mountinfo e pelo
//   STATX_MNT_ID) vale por todos os caminhos que o host tem para ela: se a referência, ou um diretório dela, é um bind de outro
//   caminho (/privado/ref.json montado de /cache/pacote.json), a origem /cache está acima da mesma posição e é recusada. Uma origem
//   ou montagem abaixo dela cuja posição contém a da referência a expõe; sem posição identificável, recusa;
// * uma origem alcança a referência quando ela mesma, ou um ponto de montagem abaixo dela (o bwrap monta recursivamente), tem a
//   identidade de um item do conjunto. Assim, uma worktree que contém a referência, um bind do host que a expõe noutro caminho,
//   um diretório-pai montado e a própria referência montada como arquivo são todos recusados, qualquer que seja o nome;
// * a referência precisa ter um único nome (um link): um link físico dela, no cache do NuGet, numa base ou em qualquer lugar,
//   daria o mesmo conteúdo por um caminho que nenhuma lista enumera, então referência com mais de um nome é recusada.
// Um link simbólico dentro de uma montagem não leva à referência: ele é resolvido dentro do namespace do sandbox, onde a referência
// não está montada. Referência ausente não tem o que proteger (a leitura dela já recusa a escrita). Nunca lança; o motivo é seguro
// (o caminho da origem, nunca o conteúdo).
[System.Runtime.Versioning.SupportedOSPlatform("linux")]
internal static class AlcanceDaReferencia
{
    private static readonly HashSet<string> Montagens = new(StringComparer.Ordinal)
    {
        "--bind", "--bind-try", "--ro-bind", "--ro-bind-try", "--dev-bind", "--dev-bind-try"
    };

    // Opções do bwrap com argumento próprio (o valor não é uma opção). As demais que começam com -- não têm argumento.
    private static readonly Dictionary<string, int> Aridade = new(StringComparer.Ordinal)
    {
        ["--bind"] = 2, ["--bind-try"] = 2, ["--ro-bind"] = 2, ["--ro-bind-try"] = 2, ["--dev-bind"] = 2, ["--dev-bind-try"] = 2,
        ["--symlink"] = 2, ["--file"] = 2, ["--bind-data"] = 2, ["--ro-bind-data"] = 2, ["--setenv"] = 2, ["--chmod"] = 2,
        ["--overlay"] = 3, ["--perms"] = 1, ["--size"] = 1, ["--tmpfs"] = 1, ["--dir"] = 1, ["--proc"] = 1, ["--dev"] = 1,
        ["--mqueue"] = 1, ["--remount-ro"] = 1, ["--chdir"] = 1, ["--hostname"] = 1, ["--cap-drop"] = 1, ["--cap-add"] = 1,
        ["--unsetenv"] = 1, ["--uid"] = 1, ["--gid"] = 1, ["--lock-file"] = 1, ["--sync-fd"] = 1, ["--info-fd"] = 1,
        ["--json-status-fd"] = 1, ["--block-fd"] = 1, ["--userns-block-fd"] = 1, ["--seccomp"] = 1, ["--add-seccomp-fd"] = 1,
        ["--exec-label"] = 1, ["--file-label"] = 1, ["--userns"] = 1, ["--userns2"] = 1, ["--pidns"] = 1, ["--args"] = 1,
        ["--argv0"] = 1, ["--overlay-src"] = 1, ["--tmp-overlay"] = 1, ["--ro-overlay"] = 1
    };

    // Origens das montagens dos argumentos do bwrap, até o "--" que separa o comando. Argumento fora da forma (valor solto, opção
    // sem o valor) devolve nulo: quem chama recusa, porque não há como saber o que seria montado.
    internal static IReadOnlyList<string>? Origens(IReadOnlyList<string> argumentos)
    {
        var origens = new List<string>();
        for (var i = 0; i < argumentos.Count;)
        {
            var opcao = argumentos[i];
            if (opcao == "--") return origens;
            if (!opcao.StartsWith("--", StringComparison.Ordinal)) return null;
            var n = Aridade.GetValueOrDefault(opcao);
            if (i + n >= argumentos.Count) return null;
            if (Montagens.Contains(opcao)) origens.Add(argumentos[i + 1]);
            i += n + 1;
        }
        return origens;
    }

    // Montagem do mountinfo: identificador, dispositivo (maior:menor), raiz (o caminho, dentro do sistema de arquivos, que aparece no
    // ponto) e ponto de montagem.
    internal sealed record Montagem(ulong Id, string Dispositivo, string Raiz, string Ponto);

    // Posição de um caminho dentro do seu sistema de arquivos: o dispositivo e o caminho a partir da raiz dele, qualquer que seja o
    // ponto de montagem pelo qual foi visto.
    internal readonly record struct Posicao(string Dispositivo, string Caminho);

    // Nulo quando nenhuma referência é alcançável pelas montagens; senão o motivo seguro. pontosDeMontagem, tabela e montagemDe
    // existem para os testes simularem binds que o processo de teste não pode criar; em produção vêm do /proc/self/mountinfo.
    internal static string? Conferir(IEnumerable<string> referencias, IReadOnlyList<string> argumentosDoBwrap,
        Func<IReadOnlyList<string>>? pontosDeMontagem = null, Func<IReadOnlyList<Montagem>>? tabela = null,
        Func<string, Montagem?>? montagemDe = null)
    {
        var protegidas = referencias.Where(referencia => !string.IsNullOrEmpty(referencia)).Distinct(StringComparer.Ordinal).ToArray();
        if (protegidas.Length == 0) return null;
        try
        {
            IReadOnlyList<Montagem>? lida = null;
            IReadOnlyList<Montagem> Tabela() => lida ??= (tabela ?? TabelaDeMontagens)();
            montagemDe ??= caminho => MontagemDe(caminho, Tabela());

            var conjunto = new HashSet<(ulong, ulong, ulong)>();
            var posicoes = new List<Posicao>();
            foreach (var configurada in protegidas)
            {
                // O mesmo caminho que a leitura abriria (barra final ou repetida não muda o arquivo). Caminho que a leitura recusa
                // pela forma ainda pode existir com o segredo: é identificado como está, pelo kernel.
                var referencia = ReferenciaDoTokenDeLongaDuracao.Canonico(configurada) ?? configurada;
                var erro = Identidade(referencia, seguir: false, out var arquivo, out var links, out var tipo);
                // Só ENOENT prova que não há arquivo a proteger; qualquer outro erro (ENOTDIR, ELOOP, EACCES...) recusa.
                if (erro == Enoent) continue;
                if (erro != 0) return "a referência do token de longa duração não pôde ser identificada";
                if (tipo != SIfReg) return "a referência do token de longa duração não é um arquivo regular";
                if (links != 1) return "a referência do token de longa duração tem outro nome (link físico)";
                conjunto.Add(arquivo);
                if (Real(referencia) is not { } real) return "a referência do token de longa duração não tem caminho real";
                for (var diretorio = Path.GetDirectoryName(real); diretorio is not null; diretorio = Path.GetDirectoryName(diretorio))
                {
                    if (Identidade(diretorio, seguir: true, out var ancestral, out _, out _) != 0)
                        return "um diretório da referência do token de longa duração é ilegível";
                    conjunto.Add(ancestral);
                }
                // A posição no sistema de arquivos cobre o que a identidade não vê: a referência (ou um diretório dela) que é um bind
                // de outro caminho do host. Sem posição garantida, recusa.
                if (PosicaoDe(real, montagemDe) is not { } posicao)
                    return "a montagem da referência do token de longa duração não pôde ser identificada";
                posicoes.Add(posicao);
            }
            if (conjunto.Count == 0) return null;
            if (Origens(argumentosDoBwrap) is not { } origens) return "argumentos do bubblewrap fora da forma esperada";
            IReadOnlyList<string>? montados = null;
            foreach (var origem in origens)
            {
                // Origem que não resolve não é montada (--ro-bind-try) ou faz o bwrap falhar: nada a alcançar. Outro erro recusa.
                var erro = Identidade(origem, seguir: true, out var identidade, out _, out _);
                if (erro is Enoent or Enotdir) continue;
                if (erro != 0) return $"a montagem {origem} não pôde ser conferida contra a referência do token de longa duração";
                if (conjunto.Contains(identidade)) return Alcancavel(origem);
                var real = Real(origem);
                if (real is null) return Alcancavel(origem);
                // A origem expõe tudo o que está abaixo da posição dela no mesmo sistema de arquivos: se a referência está ali,
                // qualquer que seja o nome ou o bind pelo qual o host a vê, é alcançável.
                if (PosicaoDe(real, montagemDe) is not { } daOrigem) return Alcancavel(origem);
                if (posicoes.Any(p => Expoe(daOrigem.Dispositivo, daOrigem.Caminho, p))) return Alcancavel(origem);
                // O bwrap monta recursivamente: cada montagem abaixo da origem expõe a raiz dela.
                foreach (var abaixo in Tabela())
                {
                    if (abaixo.Ponto == real || !CaminhosDoSandbox.Contem(real, abaixo.Ponto)) continue;
                    if (posicoes.Any(p => Expoe(abaixo.Dispositivo, abaixo.Raiz, p))) return Alcancavel(origem);
                }
                montados ??= (pontosDeMontagem ?? PontosDeMontagem)();
                foreach (var ponto in montados)
                {
                    if (ponto == real || !CaminhosDoSandbox.Contem(real, ponto)) continue;
                    if (Identidade(ponto, seguir: true, out var submontagem, out _, out _) == 0 && conjunto.Contains(submontagem))
                        return Alcancavel(origem);
                }
            }
            return null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or FormatException or OverflowException
            or DecoderFallbackException or EncoderFallbackException)
        {
            return "montagens do host ilegíveis para conferir a referência do token de longa duração";
        }

        static string Alcancavel(string origem) => $"a referência do token de longa duração é alcançável pela montagem {origem}";
        static bool Expoe(string dispositivo, string caminho, Posicao referencia) =>
            dispositivo == referencia.Dispositivo && CaminhosDoSandbox.Contem(caminho, referencia.Caminho);
    }

    // Posição de um caminho real (sem links): a montagem em que o kernel o resolve, e o caminho relativo ao ponto dela somado à raiz.
    // Nula quando a montagem não é identificada ou o caminho não está sob o ponto dela (sem garantia).
    internal static Posicao? PosicaoDe(string real, Func<string, Montagem?> montagemDe)
    {
        if (montagemDe(real) is not { } montagem || !CaminhosDoSandbox.Contem(montagem.Ponto, real)) return null;
        var relativo = montagem.Ponto.TrimEnd('/').Length == 0 ? real : real[montagem.Ponto.TrimEnd('/').Length..];
        var caminho = montagem.Raiz.TrimEnd('/') + relativo;
        return new Posicao(montagem.Dispositivo, caminho.Length == 0 ? "/" : caminho);
    }

    // A montagem em que o kernel resolve o caminho (STATX_MNT_ID), procurada na tabela. Nula quando o kernel não informa ou a tabela
    // não a tem: quem chama recusa.
    internal static Montagem? MontagemDe(string caminho, IReadOnlyList<Montagem> tabela)
    {
        if (string.IsNullOrEmpty(caminho) || caminho.Contains('\0') || !Representavel(caminho)) return null;
        var buffer = new byte[256];
        if (statx(AtFdCwd, caminho, 0, StatxMntId, buffer) != 0) return null;
        if ((BitConverter.ToUInt32(buffer, 0) & StatxMntId) == 0) return null;
        var id = BitConverter.ToUInt64(buffer, 144);
        return tabela.LastOrDefault(montagem => montagem.Id == id);
    }

    // UTF-8 estrito: byte inválido ou unidade UTF-16 isolada lança em vez de virar U+FFFD. Um caminho recodificado com perdas deixaria
    // de ser o caminho que o kernel conhece (a raiz /dados/📦\040pacotes viraria outra), e a comparação falharia em silêncio.
    private static readonly UTF8Encoding Estrito = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    private const string MountinfoDoWorker = "/proc/self/mountinfo";

    // Tabela de montagens do namespace do Worker, com os escapes octais desfeitos. O arquivo é lido em bytes e cada campo é
    // desescapado e decodificado sem perdas; campo que não é UTF-8 válido lança (quem confere recusa).
    internal static IReadOnlyList<Montagem> TabelaDeMontagens() => TabelaDeMontagens(MountinfoDoWorker);

    internal static IReadOnlyList<Montagem> TabelaDeMontagens(string mountinfo) =>
        Linhas(mountinfo).Where(campos => campos.Length > 4)
            .Select(campos => new Montagem(ulong.Parse(Estrito.GetString(campos[0]), System.Globalization.CultureInfo.InvariantCulture),
                Estrito.GetString(campos[2]), Desescapar(campos[3]), Desescapar(campos[4]))).ToArray();

    // Pontos de montagem do namespace do Worker (o mesmo em que o bwrap resolve as origens), com os escapes octais desfeitos.
    internal static IReadOnlyList<string> PontosDeMontagem() => PontosDeMontagem(MountinfoDoWorker);

    internal static IReadOnlyList<string> PontosDeMontagem(string mountinfo) =>
        Linhas(mountinfo).Where(campos => campos.Length > 4).Select(campos => Desescapar(campos[4])).ToArray();

    // Linhas do mountinfo separadas em campos por espaço, em bytes (o kernel escapa espaço, tabulação, quebra e barra invertida
    // dentro dos campos; os demais bytes do caminho vêm crus).
    private static IEnumerable<byte[][]> Linhas(string mountinfo)
    {
        var conteudo = File.ReadAllBytes(mountinfo);
        foreach (var linha in Separar(conteudo, (byte)'\n'))
            if (linha.Length > 0) yield return Separar(linha, (byte)' ');
    }

    private static byte[][] Separar(byte[] bytes, byte separador)
    {
        var partes = new List<byte[]>();
        var inicio = 0;
        for (var i = 0; i <= bytes.Length; i++)
        {
            if (i < bytes.Length && bytes[i] != separador) continue;
            partes.Add(bytes[inicio..i]);
            inicio = i + 1;
        }
        return [.. partes];
    }

    // Desfaz os escapes octais (\\ooo) sobre os bytes e decodifica em UTF-8 estrito: o texto fora dos escapes é preservado inteiro,
    // inclusive pares substitutos. Texto que não é UTF-16 válido ou bytes que não são UTF-8 válido lançam.
    internal static string Desescapar(string campo) => campo.Contains('\\') ? Desescapar(Estrito.GetBytes(campo)) : Bem(campo);

    internal static string Desescapar(byte[] campo)
    {
        var bytes = new List<byte>(campo.Length);
        for (var i = 0; i < campo.Length; i++)
        {
            if (campo[i] == (byte)'\\' && i + 3 < campo.Length && Octal(campo[i + 1]) && Octal(campo[i + 2]) && Octal(campo[i + 3]))
            {
                bytes.Add((byte)(((campo[i + 1] - '0') << 6) | ((campo[i + 2] - '0') << 3) | (campo[i + 3] - '0')));
                i += 3;
            }
            else bytes.Add(campo[i]);
        }
        return Estrito.GetString([.. bytes]);

        static bool Octal(byte b) => b is >= (byte)'0' and <= (byte)'7';
    }

    // O próprio texto, se for UTF-16 bem formado (representável sem perdas em UTF-8); senão lança.
    private static string Bem(string texto)
    {
        _ = Estrito.GetByteCount(texto);
        return texto;
    }

    // Um caminho só vai ao kernel se a conversão para UTF-8 não tiver perdas: o marshalling trocaria uma unidade isolada por U+FFFD
    // e o kernel consultaria outro caminho.
    private static bool Representavel(string caminho)
    {
        try { _ = Estrito.GetByteCount(caminho); return true; }
        catch (EncoderFallbackException) { return false; }
    }

    // Dispositivo (maior, menor) e inode, número de links e tipo. Zero quando leu; senão o errno.
    private static int Identidade(string caminho, bool seguir, out (ulong, ulong, ulong) identidade, out uint links, out int tipo)
    {
        identidade = default;
        links = 0;
        tipo = 0;
        if (string.IsNullOrEmpty(caminho) || caminho.Contains('\0') || !Representavel(caminho)) return Einval;
        var buffer = new byte[256];
        if (statx(AtFdCwd, caminho, seguir ? 0 : AtSymlinkNoFollow, StatxBasico, buffer) != 0)
            return Marshal.GetLastPInvokeError() is var errno and not 0 ? errno : Einval;
        links = BitConverter.ToUInt32(buffer, 16);
        tipo = BitConverter.ToUInt16(buffer, 28) & SIfMt;
        identidade = (BitConverter.ToUInt32(buffer, 136), BitConverter.ToUInt32(buffer, 140), BitConverter.ToUInt64(buffer, 32));
        return 0;
    }

    private static string? Real(string caminho)
    {
        if (string.IsNullOrEmpty(caminho) || caminho.Contains('\0') || !Representavel(caminho)) return null;
        var resolvido = realpath(caminho, IntPtr.Zero);
        if (resolvido == IntPtr.Zero) return null;
        // Decodificação estrita: caminho real que não é UTF-8 válido não tem representação sem perdas (quem chama recusa).
        try
        {
            var tamanho = 0;
            while (Marshal.ReadByte(resolvido, tamanho) != 0) tamanho++;
            var bytes = new byte[tamanho];
            Marshal.Copy(resolvido, bytes, 0, tamanho);
            try { return Estrito.GetString(bytes); }
            catch (DecoderFallbackException) { return null; }
        }
        finally { free(resolvido); }
    }

    private const int AtFdCwd = -100;
    private const int AtSymlinkNoFollow = 0x100;
    private const uint StatxBasico = 0x7ff, StatxMntId = 0x1000;
    private const int Enoent = 2, Enotdir = 20, Einval = 22;
    private const int SIfMt = 0xF000, SIfReg = 0x8000;

    [DllImport("libc", SetLastError = true)] private static extern int statx(int dirfd, string path, int flags, uint mask, byte[] buffer);
    [DllImport("libc", SetLastError = true)] private static extern IntPtr realpath(string path, IntPtr resolved);
    [DllImport("libc")] private static extern void free(IntPtr pointer);
}
