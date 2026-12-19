using System.Text.RegularExpressions;

namespace Dante.Application.Conectores;

// Forma dos campos de um conector (#404). Só recusa o que nunca pode ser válido; o que o servidor diz é conferido depois.
internal static class ConectorValidator
{
    // Também é o nome do arquivo (<id>.json): minúsculas, sem ponto nem separador.
    internal static string ExigirId(string? id) =>
        id is not null && Regex.IsMatch(id, "^[a-z][a-z0-9_-]{0,39}$", RegexOptions.None, TimeSpan.FromMilliseconds(100))
            ? id
            : throw new ArgumentException("Identificador de conector inválido; use minúsculas, dígitos, - ou _.", nameof(id));

    // Mesmo alfabeto dos nomes de ferramenta do MCP.
    internal static string ExigirNomeDeFerramenta(string? nome) =>
        nome is not null && Regex.IsMatch(nome, "^[A-Za-z0-9_.-]{1,64}$", RegexOptions.None, TimeSpan.FromMilliseconds(100))
            ? nome
            : throw new ArgumentException("Nome de ferramenta inválido.", nameof(nome));

    internal static string ExigirHash(string? hash, string parametro) =>
        hash is not null && Regex.IsMatch(hash, "^[0-9a-f]{64}$", RegexOptions.None, TimeSpan.FromMilliseconds(100))
            ? hash
            : throw new ArgumentException("Hash SHA-256 inválido.", parametro);

    // Executável fixo: caminho absoluto, sem shell e sem interpolação; a existência é conferida no lançamento.
    internal static string ExigirExecutavel(string? executavel) =>
        executavel is { Length: > 0 and <= 4096 } && Path.IsPathFullyQualified(executavel) && ArgumentoValido(executavel)
            ? executavel
            : throw new ArgumentException("O executável do conector precisa ser um caminho absoluto do host.", nameof(executavel));

    // Diretório de leitura do stdio: absoluto, normalizado (sem ., .. nem barra repetida ou final) e nunca a raiz.
    internal static bool DiretorioDeLeituraValido(string? diretorio) =>
        diretorio is { Length: > 1 and <= 4096 } && diretorio[0] == '/' && ArgumentoValido(diretorio) && !diretorio.EndsWith('/') &&
        !diretorio.Contains("//", StringComparison.Ordinal) &&
        diretorio.Split('/').Skip(1).All(parte => parte is not ("." or ".."));

    internal static bool ArgumentoValido(string? argumento) =>
        argumento is { Length: <= 4096 } && !argumento.Any(char.IsControl);

    // HTTPS sem usuário, consulta nem fragmento: a credencial só existe por referência, nunca embutida na URL.
    internal static Uri ExigirUrl(Uri? url) =>
        url is { IsAbsoluteUri: true } && url.Scheme == Uri.UriSchemeHttps && url.UserInfo.Length == 0 && url.Query.Length == 0 &&
        url.Fragment.Length == 0 && url.OriginalString.Length <= 2048
            ? url
            : throw new ArgumentException("A URL do conector precisa ser HTTPS, sem usuário, consulta nem fragmento.", nameof(url));

    internal static string ExigirReferenciaDeCredencial(string? referencia) =>
        referencia is not null && Regex.IsMatch(referencia, "^secret://host/[A-Za-z_][A-Za-z0-9_]{0,127}$", RegexOptions.None, TimeSpan.FromMilliseconds(100))
            ? referencia
            : throw new ArgumentException("A credencial do conector deve ser uma referência secret://host/NOME, nunca o valor.",
                nameof(referencia));

    internal static string ExigirNomeDeVariavel(string? nome) =>
        nome is not null && Regex.IsMatch(nome, "^[A-Za-z_][A-Za-z0-9_]{0,127}$", RegexOptions.None, TimeSpan.FromMilliseconds(100))
            ? nome
            : throw new ArgumentException("A variável que recebe a credencial no conector é obrigatória e precisa ser um nome simples.",
                nameof(nome));
}
