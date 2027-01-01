namespace Dante.Infrastructure.Agentes.Sandbox;

// Conferências de caminho do host feitas antes de montar qualquer coisa no sandbox. Um link em qualquer componente
// recusa: o bwrap seguiria o link e montaria outro diretório que não o conferido.
internal static class CaminhosDoSandbox
{
    // O primeiro dos outros caminhos que contém o caminho ou fica dentro dele; nulo sem sobreposição.
    internal static string? Sobreposto(string caminho, IEnumerable<string> outros) => outros
        .Where(outro => !string.IsNullOrWhiteSpace(outro))
        .FirstOrDefault(outro => Contem(caminho, outro) || Contem(outro, caminho));

    // Diretórios do host que já são montados pelo próprio sandbox (só leitura ou sintéticos) ou que nunca podem ser
    // raiz de trabalho.
    private static readonly string[] Reservados = ["/", "/usr", "/bin", "/sbin", "/lib", "/lib64", "/etc", "/proc", "/dev",
        "/sys", "/run", "/boot", "/var", "/root", "/home", "/opt", "/tmp", "/srv", "/mnt", "/media", "/snap"];

    internal static bool Contem(string pai, string caminho)
    {
        var p = pai.TrimEnd('/');
        var c = caminho.TrimEnd('/');
        return p.Length == 0 || c == p || c.StartsWith(p + "/", StringComparison.Ordinal);
    }

    // Regras de caminho das montagens só leitura de ferramentas sob /base (#369 e #463, AD-98 e AD-146), as mesmas na validação
    // do artefato e na sessão de escrita: o destino fica sob /base, normalizado; a origem é um diretório próprio do host,
    // absoluto e normalizado, nunca a raiz, um diretório de primeiro nível, a home ou um ancestral dela.
    internal static bool DestinoSobABase(string? destino) =>
        destino is not null && destino.StartsWith("/base/", StringComparison.Ordinal) && Path.GetFullPath(destino) == destino;

    internal static bool OrigemPropria(string? origem, string homeDoHost) =>
        origem is not null && Path.IsPathFullyQualified(origem) && Path.GetFullPath(origem).TrimEnd('/') == origem &&
        origem.Count(c => c == '/') >= 2 && !Contem(origem, homeDoHost);

    // Diretório existente, absoluto, normalizado e sem link em nenhum componente.
    internal static string DiretorioReal(string caminho, string papel)
    {
        if (string.IsNullOrWhiteSpace(caminho) || !Path.IsPathFullyQualified(caminho))
            throw new AgentProcessStartException($"{papel}: caminho absoluto obrigatório.");
        var normalizado = Path.GetFullPath(caminho).TrimEnd('/');
        if (normalizado.Length == 0) normalizado = "/";
        if (normalizado != caminho.TrimEnd('/'))
            throw new AgentProcessStartException($"{papel}: caminho não normalizado.");
        SemLinks(normalizado, papel);
        if (!Directory.Exists(normalizado)) throw new AgentProcessStartException($"{papel}: diretório inexistente.");
        return normalizado;
    }

    // Caminho real de um diretório do host, com os links de qualquer componente seguidos; a parte que não existe fica
    // como está. Nulo quando não dá para resolver (laço de links, sem permissão). Só para comparar, nunca para montar.
    internal static string? CaminhoResolvido(string caminho, int saltos = 40)
    {
        if (saltos <= 0 || !Path.IsPathFullyQualified(caminho)) return null;
        try
        {
            var atual = "/";
            var partes = Path.GetFullPath(caminho).Split('/', StringSplitOptions.RemoveEmptyEntries);
            for (var i = 0; i < partes.Length; i++)
            {
                atual = Path.Combine(atual, partes[i]);
                var info = new FileInfo(atual);
                if (info.LinkTarget is not { } alvo) continue;
                var destino = Path.GetFullPath(alvo, Path.GetDirectoryName(atual) ?? "/");
                return CaminhoResolvido(Path.Combine([destino, .. partes[(i + 1)..]]), saltos - 1);
            }
            return atual;
        }
        catch (Exception falha) when (falha is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
    }

    internal static void SemLinks(string caminho, string papel)
    {
        var atual = "/";
        foreach (var parte in caminho.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            atual = Path.Combine(atual, parte);
            FileSystemInfo info = new FileInfo(atual);
            if (!info.Exists) info = new DirectoryInfo(atual);
            if (info.Exists && info.LinkTarget is not null)
                throw new AgentProcessStartException($"{papel}: link simbólico no caminho; montagem recusada.");
        }
    }

    // Raiz de trabalho do agente: nunca um diretório de sistema, nunca a home do host nem um ancestral dela, nunca
    // algo que contenha o estado do sandbox (credencial, socket do proxy).
    internal static string RaizDeTrabalho(string caminho, string homeDoHost, string raizDoEstado)
    {
        var real = DiretorioReal(caminho, "Raiz de trabalho do sandbox");
        if (Reservados.Contains(real, StringComparer.Ordinal) || Contem(real, homeDoHost) || Contem(real, raizDoEstado) ||
            Contem(raizDoEstado, real))
            throw new AgentProcessStartException("Raiz de trabalho do sandbox abrangente demais (sistema, home do host ou estado do sandbox).");
        return real;
    }

    // Diretório Git comum de uma worktree (arquivo .git com "gitdir:" e commondir), montado só leitura. Diretório de
    // trabalho que é um checkout comum (.git diretório) não recebe o Git: o sandbox não deve montar o repositório
    // principal. Retorna null sem Git.
    internal static string? DiretorioGitComum(string raiz)
    {
        var marcador = Path.Combine(raiz, ".git");
        var info = new FileInfo(marcador);
        if (!info.Exists)
        {
            if (Directory.Exists(marcador))
                throw new AgentProcessStartException("A raiz de trabalho é um checkout principal; o sandbox só aceita worktrees.");
            return null;
        }
        if (info.LinkTarget is not null) throw new AgentProcessStartException("O .git da worktree é um link; montagem recusada.");
        var linha = File.ReadLines(marcador).FirstOrDefault() ?? "";
        if (!linha.StartsWith("gitdir: ", StringComparison.Ordinal))
            throw new AgentProcessStartException("O .git da worktree não aponta para um diretório Git.");
        var gitdir = DiretorioReal(linha["gitdir: ".Length..].Trim(), "Diretório Git da worktree");
        var commondir = Path.Combine(gitdir, "commondir");
        if (!File.Exists(commondir) || new FileInfo(commondir).LinkTarget is not null)
            throw new AgentProcessStartException("A worktree não declara o diretório Git comum.");
        var relativo = File.ReadLines(commondir).FirstOrDefault()?.Trim() ?? "";
        var comum = DiretorioReal(Path.GetFullPath(Path.Combine(gitdir, relativo)).TrimEnd('/'), "Diretório Git comum");
        if (!Contem(comum, gitdir)) throw new AgentProcessStartException("Diretório Git da worktree fora do diretório comum.");
        ConfigSemCredencial(Path.Combine(comum, "config"));
        return comum;
    }

    // O config do repositório fica legível dentro do sandbox: recusa se ele carrega credencial (cabeçalho HTTP extra,
    // helper de credencial ou URL com usuário e senha).
    internal static void ConfigSemCredencial(string config)
    {
        if (!File.Exists(config)) return;
        if (new FileInfo(config).LinkTarget is not null) throw new AgentProcessStartException("Config do Git é um link; montagem recusada.");
        foreach (var linha in File.ReadLines(config))
        {
            var texto = linha.Trim().ToLowerInvariant();
            if (texto.StartsWith("extraheader", StringComparison.Ordinal) || texto.StartsWith("[credential", StringComparison.Ordinal) ||
                texto.StartsWith("helper", StringComparison.Ordinal) ||
                System.Text.RegularExpressions.Regex.IsMatch(texto, "://[^/@\\s]+:[^/@\\s]+@"))
                throw new AgentProcessStartException("O config do repositório tem credencial; o Git não é montado no sandbox.");
        }
    }
}
