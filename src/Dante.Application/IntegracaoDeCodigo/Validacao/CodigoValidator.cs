using System.Text.RegularExpressions;
using Dante.Application.IntegracaoDeCi;

namespace Dante.Application.IntegracaoDeCodigo;

// Validação de entrada da porta de código (#346). Alias, dono/repositorio e SHA seguem exatamente as regras da porta de
// CI (AD-76): a identidade de um repositório é a mesma nas duas portas.
internal static class CodigoValidator
{
    internal static string ExigirAlias(string? alias) => CiValidator.ExigirAlias(alias);

    internal static string ExigirNomeCompleto(string? nomeCompleto) => CiValidator.ExigirNomeCompleto(nomeCompleto);

    internal static string ExigirSha(string? sha) => CiValidator.ExigirSha(sha);

    internal static string ExigirIdDaConexao(string? id) =>
        id is not null && Regex.IsMatch(id, "^[a-z][a-z0-9_-]{0,39}$", RegexOptions.None, TimeSpan.FromMilliseconds(100))
            ? id
            : throw new ArgumentException("Identificador de conexão de código inválido.", nameof(id));

    // Só uma variável DANTE_GITHUB_APP_*: é o prefixo que o lançamento dos agentes remove e o cadastro recusa em
    // bindings. GITHUB_TOKEN, GH_TOKEN ou outra variável do host nunca servem de credencial (sem fallback).
    internal static string ExigirReferenciaDeCredencial(string? referencia) =>
        referencia is not null && Regex.IsMatch(referencia, "^secret://host/DANTE_GITHUB_APP_[A-Z0-9_]{1,64}$",
            RegexOptions.None, TimeSpan.FromMilliseconds(100))
            ? referencia
            : throw new ArgumentException(
                "Credencial de código deve ser uma referência secret://host/DANTE_GITHUB_APP_<NOME>, nunca o valor.",
                nameof(referencia));

    internal static int ExigirNumero(int numero, string parametro) =>
        numero > 0 ? numero : throw new ArgumentOutOfRangeException(parametro, "Número de Issue ou PR deve ser positivo.");

    internal static long ExigirPositivo(long valor, string parametro) =>
        valor > 0 ? valor : throw new ArgumentOutOfRangeException(parametro, "Identificador do provedor deve ser positivo.");

    internal static T ExigirDefinido<T>(T valor, string parametro) where T : struct, Enum =>
        CiValidator.ExigirDefinido(valor, parametro);

    // Label do provedor ou da política: 1 a 100 caracteres, sem controle e sem vírgula (separador do filtro da API).
    // Caracteres invisíveis são aceitos e comparados de forma exata: "status:ready​" nunca é "status:ready".
    internal static string ExigirLabel(string? label) =>
        label is { Length: > 0 and <= 100 } && !label.Any(c => char.IsControl(c) || c == ',') && label.Trim() == label
            ? label
            : throw new ArgumentException("Label vazia, longa demais, com espaço nas pontas, vírgula ou controle.", nameof(label));

    internal static IReadOnlyList<string> ExigirLabels(IEnumerable<string>? labels, string parametro) =>
        (labels ?? throw new ArgumentNullException(parametro)).Select(ExigirLabel).Distinct(StringComparer.Ordinal)
        .Order(StringComparer.Ordinal).ToArray();

    // Login do GitHub (até 39 caracteres) e o sufixo [bot] das Apps.
    internal static string ExigirLogin(string? login) =>
        login is not null && Regex.IsMatch(login, @"^[A-Za-z0-9][A-Za-z0-9-]{0,38}(?:\[bot\])?$", RegexOptions.None,
            TimeSpan.FromMilliseconds(100))
            ? login
            : throw new ArgumentException("Login do provedor inválido.", nameof(login));

    // Nome de branch pelas regras do git check-ref-format: sem controle, espaço, ~ ^ : ? * [ \, "..", "@{", "//",
    // barra ou ponto nas pontas, nem ".lock" no fim.
    internal static string ExigirBranch(string? branch, string parametro) =>
        branch is { Length: > 0 and <= 255 } && !branch.Any(c => char.IsControl(c) || char.IsWhiteSpace(c) || "~^:?*[\\".Contains(c))
            && !branch.Contains("..", StringComparison.Ordinal) && !branch.Contains("@{", StringComparison.Ordinal)
            && !branch.Contains("//", StringComparison.Ordinal) && branch != "@"
            && !branch.StartsWith('/') && !branch.EndsWith('/') && !branch.StartsWith('-') && !branch.EndsWith('.')
            && !branch.EndsWith(".lock", StringComparison.Ordinal)
            ? branch
            : throw new ArgumentException("Nome de branch inválido.", parametro);

    internal static string ExigirHash(string? hash) =>
        hash is not null && Regex.IsMatch(hash, "^[0-9a-f]{64}$", RegexOptions.None, TimeSpan.FromMilliseconds(100))
            ? hash
            : throw new ArgumentException("Hash da política deve ser SHA-256 em hexadecimal minúsculo.", nameof(hash));

    // Página oficial da Issue ou do PR no github.com, dentro do próprio repositório.
    internal static Uri ExigirUrlOficial(Uri? url, string nomeCompleto, string tipo, int numero, string parametro) =>
        url is { IsAbsoluteUri: true, IsDefaultPort: true } && url.Scheme == Uri.UriSchemeHttps
        && string.IsNullOrEmpty(url.UserInfo) && string.IsNullOrEmpty(url.Query) && string.IsNullOrEmpty(url.Fragment)
        && string.Equals(url.Host, "github.com", StringComparison.OrdinalIgnoreCase)
        && string.Equals(url.AbsolutePath, $"/{nomeCompleto}/{tipo}/{numero}", StringComparison.OrdinalIgnoreCase)
            ? url
            : throw new ArgumentException("URL oficial fora da página do item no github.com.", parametro);

    internal static string ExigirTitulo(string? titulo, int maximo) =>
        titulo is { Length: > 0 } && titulo.Length <= maximo && !titulo.Any(char.IsControl) && titulo.Trim() == titulo
            ? titulo
            : throw new ArgumentException("Título vazio, longo demais ou com controle; use o título sanitizado.", nameof(titulo));

    // Texto de várias linhas que o D.A.N.T.E. escreve no provedor (#350): sem controle além de \n, sem pontas e no limite.
    internal static string ExigirTextoLongo(string? texto, int maximo, string parametro) =>
        texto is { Length: > 0 } && texto.Length <= maximo && texto.Trim() == texto
        && !texto.Any(c => char.IsControl(c) && c != '\n')
            ? texto
            : throw new ArgumentException("Texto vazio, longo demais, com pontas ou com controle.", parametro);

    // Branch que o D.A.N.T.E. publica (#350): sempre sob dante/, com caracteres simples, nunca a padrão nem a de uma
    // pessoa. A branch remota é exatamente a local.
    internal static string ExigirBranchDoDante(string? branch) =>
        branch is { Length: <= 200 } && branch.StartsWith("dante/", StringComparison.Ordinal)
        && Regex.IsMatch(branch, "^dante/[A-Za-z0-9][A-Za-z0-9._/-]*$", RegexOptions.None, TimeSpan.FromMilliseconds(100))
            ? ExigirBranch(branch, nameof(branch))
            : throw new ArgumentException("A publicação só usa branches dante/<nome> com caracteres simples.", nameof(branch));
}
