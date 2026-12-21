using System.Collections;
using System.Collections.Concurrent;
using System.Text.RegularExpressions;
using Dante.Domain.Agentes;

namespace Dante.Infrastructure.Agentes;

// Contrato do ambiente dos processos de agente (#348). Vale para todo lançamento de Claude e Codex — one-shot e sessão
// interativa, General Mode e Repository Mode com ou sem bindings — e, na parte dos bindings, também para o sandbox de
// SO (que já monta o próprio ambiente sem herdar nada do Worker):
//
// 1. Nada do Worker é herdado por padrão. Do host passam só as variáveis desta allowlist: localização, terminal,
//    temporários, diretórios de configuração das CLIs (onde fica o login legítimo delas), certificados e proxies.
// 2. A chave de API de um provedor só vai para a CLI desse provedor (ANTHROPIC_API_KEY → Claude, OPENAI_API_KEY →
//    Codex), e só se já estiver no host: nenhum fallback novo de autenticação é criado aqui.
// 3. Proxy com usuário/senha na URL é credencial do host: não é herdado.
// 4. Variáveis reservadas guardam credenciais do Worker e nunca vão para agentes, nem herdadas nem por binding (como
//    nome no agente ou como variável de origem): as famílias de credencial do D.A.N.T.E. (DANTE_GITHUB_APP_*,
//    DANTE_CI_*, DANTE_BRAIN*, DANTE_GOOGLE*, DANTE_COORDENACAO*), as seções de configuração do Worker (Telegram__,
//    Google__, IntegracaoDeCi__, IntegracaoDeCodigo__, Orquestracao__, SandboxDeSo__, EscritaAutorizada__,
//    ConnectionStrings__Dante), GitHub (GITHUB_*, GH_*), Telegram (TELEGRAM_*), PostgreSQL (PG*) e toda variável que a
//    configuração do host referencia como secret://host/NOME (a credencial de CI da AD-76 pode ter qualquer nome).
//    A comparação ignora maiúsculas/minúsculas. Outras DANTE_* não são herdadas (item 1), mas o dono pode vinculá-las
//    a um repositório de propósito, como já podia.
// 5. Binding do repositório (literal ou do host) é a única forma de acrescentar variáveis. O cadastro recusa nome
//    reservado (RepositoryRegistry); no lançamento, um nome reservado que ainda chegue (catálogo editado à mão, snapshot
//    de sessão anterior) é descartado, como o sandbox já fazia, e um binding cujo valor carrega o valor de uma
//    credencial reservada presente no host (token copiado sob outro nome) recusa o lançamento inteiro.
internal static partial class PoliticaDeAmbienteDosAgentes
{
    internal const string PrefixoDaReferencia = "secret://host/";

    private static readonly string[] Herdaveis =
    [
        "PATH", "HOME", "USER", "LOGNAME", "SHELL", "LANG", "LANGUAGE", "LC_ALL", "LC_CTYPE", "LC_MESSAGES", "TERM", "TZ",
        "TMPDIR", "TMP", "TEMP", "XDG_CONFIG_HOME", "XDG_DATA_HOME", "XDG_CACHE_HOME", "XDG_STATE_HOME",
        "CODEX_HOME", "CLAUDE_CONFIG_DIR", "DOTNET_ROOT", "SSL_CERT_FILE", "SSL_CERT_DIR", "NODE_EXTRA_CA_CERTS",
        "USERPROFILE", "APPDATA", "LOCALAPPDATA", "SYSTEMROOT", "WINDIR", "COMSPEC"
    ];

    private static readonly string[] Proxies =
        ["HTTPS_PROXY", "HTTP_PROXY", "ALL_PROXY", "NO_PROXY", "https_proxy", "http_proxy", "all_proxy", "no_proxy"];

    private static readonly string[] PrefixosReservados =
    [
        "DANTE_GITHUB_APP", "DANTE_CI_", "DANTE_BRAIN", "DANTE_GOOGLE", "DANTE_COORDENACAO", "Telegram__", "TELEGRAM_",
        "Google__", "IntegracaoDeCi__", "IntegracaoDeCodigo__", "Orquestracao__", "SandboxDeSo__", "EscritaAutorizada__",
        "GITHUB_", "GH_", "PG"
    ];

    private static readonly string[] NomesReservados = ["ConnectionStrings__Dante"];

    // Referências secret://host/NOME vindas da configuração composta (appsettings + ambiente), registradas na composição
    // da Infrastructure. Só cresce: um nome reservado não deixa de ser reservado durante a vida do processo.
    private static readonly ConcurrentDictionary<string, byte> ReferenciadasNaConfiguracao = new(StringComparer.OrdinalIgnoreCase);

    // Nomes que indicam segredo entre as reservadas; só os valores destas entram na conferência por valor (um caminho
    // como Telegram__AgentWorkingDirectory não pode recusar um binding que por acaso o contenha).
    [GeneratedRegex("SECRET|TOKEN|PASSWORD|PASSWD|PRIVATE|CREDENTIAL|KEY|PEM|ConnectionStrings__|GITHUB_APP",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex NomeDeSegredo();

    // Valores curtos demais produziriam falsos positivos na conferência por valor.
    private const int TamanhoMinimoDoSegredo = 8;

    internal static void ReservarReferencias(IEnumerable<string?> valoresDaConfiguracao)
    {
        foreach (var nome in Referencias(valoresDaConfiguracao)) ReferenciadasNaConfiguracao.TryAdd(nome, 0);
    }

    // Reservada para o host em qualquer modo. Considera também as referências secret://host/ do ambiente informado.
    internal static bool Reservada(string nome, IReadOnlyDictionary<string, string?>? host = null) =>
        NomesReservados.Any(reservado => nome.Equals(reservado, StringComparison.OrdinalIgnoreCase)) ||
        PrefixosReservados.Any(prefixo => nome.StartsWith(prefixo, StringComparison.OrdinalIgnoreCase)) ||
        Dante.Application.IntegracaoDeCodigo.ConexaoDeCodigo.VariavelReservada(nome) ||
        ReferenciadasNaConfiguracao.ContainsKey(nome) ||
        (host ?? DoProcesso()).Values.Any(valor => valor is not null &&
            valor.StartsWith(PrefixoDaReferencia, StringComparison.OrdinalIgnoreCase) &&
            valor[PrefixoDaReferencia.Length..].Trim().Equals(nome, StringComparison.OrdinalIgnoreCase));

    // Ambiente final do agente fora do sandbox: a allowlist do host, a chave do próprio provedor e os bindings permitidos.
    internal static bool TryMontar(AgentKind agente, IReadOnlyDictionary<string, string?> host,
        IReadOnlyDictionary<string, string>? doRepositorio, out Dictionary<string, string> ambiente, out string? erro)
    {
        ambiente = new Dictionary<string, string>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        erro = ConferirBindings(doRepositorio, host);
        if (erro is not null) return false;

        var segredos = SegredosReservados(host);
        var chaveDoProvedor = agente switch
        {
            AgentKind.Claude => "ANTHROPIC_API_KEY",
            AgentKind.Codex => "OPENAI_API_KEY",
            _ => null
        };
        foreach (var nome in Herdaveis.Concat(Proxies).Append(chaveDoProvedor).OfType<string>())
        {
            if (!host.TryGetValue(nome, out var valor) || valor is null) continue;
            if (Reservada(nome, host) || Contem(valor, segredos)) continue;
            if (Proxies.Contains(nome, StringComparer.Ordinal) && ProxyComCredencial(valor)) continue;
            ambiente[nome] = valor;
        }
        foreach (var (nome, valor) in doRepositorio ?? new Dictionary<string, string>())
            if (BindingPermitido(nome, valor, host)) ambiente[nome] = valor;
        return true;
    }

    // Um binding entra só com nome não reservado e valor sem NUL; o resto é descartado (mesma regra do sandbox).
    internal static bool BindingPermitido(string nome, string? valor, IReadOnlyDictionary<string, string?>? host = null) =>
        valor is not null && !valor.Contains('\0') && !Reservada(nome, host);

    // Bindings do repositório no ponto final de lançamento: um valor que carrega uma credencial reservada presente no
    // host recusa o lançamento. A mensagem cita só o nome, nunca o valor.
    internal static string? ConferirBindings(IReadOnlyDictionary<string, string>? doRepositorio,
        IReadOnlyDictionary<string, string?>? host = null)
    {
        if (doRepositorio is not { Count: > 0 }) return null;
        host ??= DoProcesso();
        var segredos = SegredosReservados(host);
        foreach (var (nome, valor) in doRepositorio)
            if (valor is not null && Contem(valor, segredos))
                return $"O valor da variável {nome} do repositório contém uma credencial reservada do host (D.A.N.T.E., CI, " +
                       "GitHub, Telegram ou banco), que nunca vai para agentes; sessão recusada.";
        return null;
    }

    // Conferência por valor fora dos bindings (credencial de conector MCP, #404): true quando o valor carrega uma
    // credencial reservada do Worker presente no host, mesmo guardada sob um nome permitido.
    internal static bool CarregaSegredoReservado(string valor, IReadOnlyDictionary<string, string?>? host = null) =>
        Contem(valor, SegredosReservados(host ?? DoProcesso()));

    internal static IReadOnlyDictionary<string, string?> DoProcesso()
    {
        var host = new Dictionary<string, string?>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        foreach (DictionaryEntry entrada in Environment.GetEnvironmentVariables())
            host[(string)entrada.Key] = entrada.Value as string;
        return host;
    }

    internal static bool ProxyComCredencial(string valor) =>
        Uri.TryCreate(valor.Contains("://", StringComparison.Ordinal) ? valor : "http://" + valor, UriKind.Absolute, out var uri)
            ? uri.UserInfo.Length > 0
            : valor.Contains('@');

    private static string[] SegredosReservados(IReadOnlyDictionary<string, string?> host) =>
        host.Where(par => par.Value is { Length: >= TamanhoMinimoDoSegredo } && Reservada(par.Key, host) &&
                          (NomeDeSegredo().IsMatch(par.Key) || ReferenciadaComoSegredo(par.Key, host)))
            .Select(par => par.Value!).Distinct(StringComparer.Ordinal).ToArray();

    private static bool ReferenciadaComoSegredo(string nome, IReadOnlyDictionary<string, string?> host) =>
        ReferenciadasNaConfiguracao.ContainsKey(nome) ||
        Referencias(host.Values).Contains(nome, StringComparer.OrdinalIgnoreCase);

    private static IEnumerable<string> Referencias(IEnumerable<string?> valores) =>
        valores.OfType<string>().Where(valor => valor.StartsWith(PrefixoDaReferencia, StringComparison.OrdinalIgnoreCase))
            .Select(valor => valor[PrefixoDaReferencia.Length..].Trim()).Where(nome => nome.Length > 0);

    private static bool Contem(string valor, string[] segredos) =>
        segredos.Any(segredo => valor.Contains(segredo, StringComparison.Ordinal));
}
