namespace Dante.Infrastructure.Agentes.Sandbox;

// Ambiente do processo dentro do sandbox. Chega pelo ambiente do processo (systemd-run → bootstrap → bwrap → agente),
// nunca por argumento: o argv do bwrap é legível dentro do sandbox (spike #335, achado 3). Nada do ambiente do Worker é
// herdado; só entram as variáveis fixas abaixo, as do perfil do provider, as das ferramentas do projeto (#463, já conferidas
// na configuração) e as do repositório que passam pelo filtro daqui e pela política comum de nomes reservados (#348).
internal static class AmbienteDoSandbox
{
    internal const string Home = "/home/agente";
    internal const string Usuario = "agente";
    internal const string DiretorioDoAgente = "/opt/dante/agente";
    internal const string DiretorioDaPonte = "/opt/dante/ponte";
    internal const string DiretorioDoEgress = "/run/dante-egress";
    internal const string DiretorioDoPostgreSql = "/run/pg";
    // Leitura isolada (#401, AD-105): sockets da ponte de ferramentas desta sessão e o diretório vazio próprio do agente.
    internal const string DiretorioDasFerramentas = "/run/dante-mcp";
    internal const string DiretorioIsolado = "/trabalho";
    // Diretório de configuração do Claude (CLAUDE_CONFIG_DIR do perfil). Na escrita com o token de longa duração (#513, AD-170), é um
    // tmpfs privado do namespace do sandbox, com a credencial copiada do descritor pelo bwrap: nada dele chega ao estado da sessão.
    internal const string DiretorioDaCredencialDoClaude = Home + "/.claude";
    internal const int PortaDaPonte = 3128;

    // Variáveis que só o D.A.N.T.E. define: o perfil e o repositório não as sobrescrevem.
    private static readonly string[] Fixas = ["HOME", "USER", "LOGNAME", "PATH", "LANG", "TMPDIR", "SHELL", "HTTPS_PROXY",
        "HTTP_PROXY", "https_proxy", "http_proxy", "NO_PROXY", "no_proxy", "ALL_PROXY", "all_proxy", "NUGET_PACKAGES",
        "GIT_CONFIG_NOSYSTEM", "XDG_RUNTIME_DIR", "DBUS_SESSION_BUS_ADDRESS", "SSH_AUTH_SOCK"];

    // Prefixos que nunca entram: credenciais do D.A.N.T.E. e do GitHub, conexão de banco do host, carregador dinâmico,
    // configuração do Git e credenciais de provider (só a credencial mínima do perfil chega ao agente).
    private static readonly string[] PrefixosProibidos = ["DANTE_", "Telegram__", "ConnectionStrings__", "Google__", "Github__",
        "GitHub__", "GH_", "GITHUB_", "PG", "LD_", "GIT_", "SSH_", "ANTHROPIC_", "OPENAI_", "CLAUDE_CODE_OAUTH", "AWS_",
        "GOOGLE_", "AZURE_", "DOCKER_", "SYSTEMD_", "BASH_FUNC_", "NODE_OPTIONS", "DOTNET_STARTUP_HOOKS"];

    internal static bool NomePermitidoNoPerfil(string nome) => NomeValido(nome) && !Fixas.Contains(nome, StringComparer.Ordinal) &&
        !PrefixosProibidos.Any(prefixo => nome.StartsWith(prefixo, StringComparison.OrdinalIgnoreCase));

    private static bool NomeValido(string nome) => nome.Length is > 0 and <= 128 &&
        (char.IsAsciiLetter(nome[0]) || nome[0] == '_') && nome.All(c => char.IsAsciiLetterOrDigit(c) || c == '_');

    internal static Dictionary<string, string> Montar(PerfilDeSandboxDoProvedor perfil,
        IReadOnlyDictionary<string, string>? doRepositorio, bool comRede, bool comGit, bool comNuGet,
        IReadOnlyDictionary<string, string>? doProjeto = null)
    {
        var ambiente = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (nome, valor) in doRepositorio ?? new Dictionary<string, string>())
            if (NomePermitidoNoPerfil(nome) && PoliticaDeAmbienteDosAgentes.BindingPermitido(nome, valor)) ambiente[nome] = valor;
        foreach (var (nome, valor) in doProjeto ?? new Dictionary<string, string>())
            if (NomePermitidoNoPerfil(nome) && PoliticaDeAmbienteDosAgentes.BindingPermitido(nome, valor)) ambiente[nome] = valor;
        foreach (var (nome, valor) in perfil.Ambiente) ambiente[nome] = valor;
        ambiente["HOME"] = Home;
        ambiente["USER"] = Usuario;
        ambiente["LOGNAME"] = Usuario;
        ambiente["SHELL"] = "/usr/bin/bash";
        ambiente["PATH"] = DiretorioDoAgente + ":/usr/local/bin:/usr/bin:/bin";
        ambiente["LANG"] = "C.UTF-8";
        ambiente["TMPDIR"] = "/tmp";
        ambiente["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1";
        ambiente["DOTNET_NOLOGO"] = "1";
        ambiente["DOTNET_CLI_HOME"] = Home;
        ambiente["MSBUILDDISABLENODEREUSE"] = "1";
        if (comRede)
        {
            var proxy = "http://127.0.0.1:" + PortaDaPonte;
            foreach (var nome in new[] { "HTTPS_PROXY", "HTTP_PROXY", "https_proxy", "http_proxy" }) ambiente[nome] = proxy;
        }
        if (comGit) ambiente["GIT_CONFIG_NOSYSTEM"] = "1";
        if (comNuGet) ambiente["NUGET_PACKAGES"] = Home + "/.nuget/packages";
        return ambiente;
    }
}
