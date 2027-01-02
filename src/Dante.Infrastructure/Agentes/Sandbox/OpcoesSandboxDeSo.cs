using System.Globalization;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Configuration;

namespace Dante.Infrastructure.Agentes.Sandbox;

// Sandbox de sistema operacional aplicado de fora ao processo inteiro de uma CLI de agente (#341, spike #335):
// bubblewrap dentro do scope systemd da AD-63. O modo vem do papel da sessão (escrita ou leitura), nunca do prompt nem do
// conteúdo da worktree: em Escrita, só as worktrees são graváveis; em Leitura, nada é. Em LeituraIsolada (#401, AD-105) não
// há repositório: o agente vê só o runtime mínimo e um diretório vazio próprio da sessão. Os dois modos de leitura
// recebem ferramentas do D.A.N.T.E. pela ponte por sessão; a revisão (Leitura, #518, AD-173), só o dante_coordenacao.
public enum ModoDoSandbox { Leitura, Escrita, LeituraIsolada }

// Como o host entrega a credencial do provider ao sandbox. Nenhuma: o processo não recebe credencial. Claude: só o
// access token OAuth do host, sem refresh token; renovar é papel do host, antes da sessão, nunca do agente.
public enum TipoDeCredencialDoProvedor { Nenhuma, ClaudeOAuthSemRenovacao }

// Destino exato liberado pelo proxy de saída do host: nome DNS e porta, sem curinga, sem IP literal.
public sealed partial record DestinoDeEgress(string Host, int Porta)
{
    public static DestinoDeEgress Interpretar(string valor)
    {
        var separador = valor.LastIndexOf(':');
        if (separador <= 0 || !int.TryParse(valor.AsSpan(separador + 1), NumberStyles.None, CultureInfo.InvariantCulture, out var porta))
            throw new ArgumentException($"Destino de egress inválido: use host:porta ({valor}).");
        var destino = new DestinoDeEgress(valor[..separador].ToLowerInvariant(), porta);
        destino.Validar();
        return destino;
    }

    public void Validar()
    {
        if (Host is null || !NomeDns().IsMatch(Host) || Host.Split('.').All(parte => parte.All(char.IsAsciiDigit)))
            throw new ArgumentException("Destino de egress precisa de um nome DNS exato (sem curinga nem IP literal).");
        if (Porta is < 1 or > 65535) throw new ArgumentException("Porta de egress fora do intervalo 1–65535.");
    }

    public override string ToString() => Host + ":" + Porta.ToString(CultureInfo.InvariantCulture);

    [GeneratedRegex("^(?=.{1,253}$)[a-z0-9]([a-z0-9-]{0,61}[a-z0-9])?(\\.[a-z0-9]([a-z0-9-]{0,61}[a-z0-9])?)+$", RegexOptions.CultureInvariant)]
    private static partial Regex NomeDns();
}

// Limites do scope da sessão: prazo total (RuntimeMaxSec), memória (MemoryMax, sem swap) e tarefas (TasksMax).
public sealed record LimitesDoSandbox(TimeSpan PrazoMaximo, long MemoriaMaximaBytes, int TarefasMaximas)
{
    public static LimitesDoSandbox Padrao { get; } = new(TimeSpan.FromHours(1), 8L * 1024 * 1024 * 1024, 1024);

    public void Validar()
    {
        if (PrazoMaximo < TimeSpan.FromSeconds(1) || PrazoMaximo > TimeSpan.FromHours(12))
            throw new ArgumentException("Prazo máximo do sandbox fora do intervalo 1 s–12 h.");
        if (MemoriaMaximaBytes < 64L * 1024 * 1024) throw new ArgumentException("Memória máxima do sandbox abaixo de 64 MiB.");
        if (TarefasMaximas is < 16 or > 65536) throw new ArgumentException("Tarefas máximas do sandbox fora do intervalo 16–65536.");
    }

    // Propriedades fixas do scope (AD-63). Só números validados entram; nada vem do agente.
    internal IReadOnlyList<string> PropriedadesDoScope() =>
    [
        "RuntimeMaxSec=" + ((long)Math.Ceiling(PrazoMaximo.TotalSeconds)).ToString(CultureInfo.InvariantCulture) + "s",
        "MemoryMax=" + MemoriaMaximaBytes.ToString(CultureInfo.InvariantCulture),
        "MemorySwapMax=0",
        "TasksMax=" + TarefasMaximas.ToString(CultureInfo.InvariantCulture),
        // Scope morto por prazo ou memória termina "failed"; sem isto ficaria carregado no manager.
        "CollectMode=inactive-or-failed",
        // Estouro de memória mata só o processo que o kernel escolheu, em geral o build ou o teste: com o padrão do systemd (stop), a
        // sessão inteira morreria e o agente nunca saberia a causa (#487, AD-156). O limite é o mesmo.
        "OOMPolicy=continue"
    ];
}

// Perfil de sandbox de um provider (driver da CLI). É configuração de host: o agente não o recebe nem o altera, e o
// mesmo perfil vale para qualquer agente registrado com esse driver, em qualquer papel. Provider sem perfil não roda
// em sandbox (recusa explícita, nunca execução sem sandbox).
public sealed record PerfilDeSandboxDoProvedor
{
    // Nome do binário dentro do sandbox (/opt/dante/agente/<nome>), igual ao que o resolvedor procura no PATH.
    public required string NomeDoExecutavel { get; init; }

    // Destinos exatos que o proxy do host libera. Vazio: o sandbox fica sem nenhuma rede.
    public IReadOnlyList<DestinoDeEgress> Egress { get; init; } = [];

    public TipoDeCredencialDoProvedor Credencial { get; init; } = TipoDeCredencialDoProvedor.Nenhuma;

    // Arquivo de credencial do host lido (nunca montado) pelo D.A.N.T.E. para extrair a credencial mínima.
    public string? OrigemDaCredencial { get; init; }

    // Validade mínima que a credencial ainda precisa ter além do prazo máximo da sessão: o token não pode vencer
    // durante a sessão, porque o sandbox não tem como renová-lo.
    public TimeSpan MargemDaCredencial { get; init; } = TimeSpan.FromMinutes(5);

    // Referência do token de longa duração do Claude no host, por caminho absoluto (#512, AD-169). Nula: a conta segue a AD-141.
    // Configurada, a admissão da escrita também exige a referência válida, e a sessão de escrita recebe o token por descritor num
    // tmpfs do próprio namespace (#513, AD-170); a leitura e a revisão continuam com o access token do host.
    public string? ReferenciaDoTokenDeLongaDuracao { get; init; }

    // Variáveis fixas e não secretas do processo dentro do sandbox (desligar atualização automática e telemetria).
    public IReadOnlyDictionary<string, string> Ambiente { get; init; } = new Dictionary<string, string>();

    public LimitesDoSandbox Limites { get; init; } = LimitesDoSandbox.Padrao;

    public void Validar()
    {
        if (string.IsNullOrWhiteSpace(NomeDoExecutavel) || NomeDoExecutavel.Contains('/') || NomeDoExecutavel is "." or "..")
            throw new ArgumentException("Nome do executável do perfil de sandbox inválido.");
        foreach (var destino in Egress) destino.Validar();
        if (!Enum.IsDefined(Credencial)) throw new ArgumentException("Tipo de credencial do perfil de sandbox inválido.");
        if (Credencial != TipoDeCredencialDoProvedor.Nenhuma && (OrigemDaCredencial is null || !Path.IsPathFullyQualified(OrigemDaCredencial)))
            throw new ArgumentException("A credencial do perfil de sandbox exige um arquivo de origem absoluto no host.");
        if (MargemDaCredencial < TimeSpan.Zero) throw new ArgumentException("Margem da credencial negativa.");
        if (ReferenciaDoTokenDeLongaDuracao is { } referencia && (!Path.IsPathFullyQualified(referencia) ||
                Credencial != TipoDeCredencialDoProvedor.ClaudeOAuthSemRenovacao))
            throw new ArgumentException("A referência do token de longa duração exige caminho absoluto no host e a credencial " +
                "ClaudeOAuthSemRenovacao.");
        // A credencial por descritor fica no tmpfs de ~/.claude (#513, AD-170): outro diretório de configuração não a acharia.
        if (ReferenciaDoTokenDeLongaDuracao is not null && Ambiente.TryGetValue("CLAUDE_CONFIG_DIR", out var configuracao) &&
            configuracao != AmbienteDoSandbox.DiretorioDaCredencialDoClaude)
            throw new ArgumentException("Com a referência do token de longa duração, CLAUDE_CONFIG_DIR do perfil precisa ser " +
                AmbienteDoSandbox.DiretorioDaCredencialDoClaude + ".");
        foreach (var nome in Ambiente.Keys)
            if (!AmbienteDoSandbox.NomePermitidoNoPerfil(nome))
                throw new ArgumentException($"Variável {nome} não pode vir do perfil de sandbox.");
        Limites.Validar();
    }
}

public sealed class OpcoesSandboxDeSo
{
    // Estado efêmero por sessão (<raiz>/<id>: HOME, /etc sintético, socket do proxy, credencial mínima). O caminho do
    // socket precisa caber em sun_path (108 bytes), por isso a raiz é curta.
    public required string RaizDoEstado { get; init; }

    public string Bubblewrap { get; init; } = "/usr/bin/bwrap";

    // Ponte de rede dentro do sandbox (repassa bytes ao socket do proxy; não decide nada). Precisa estar sob /usr,
    // que é o único sistema de arquivos do host visível dentro do sandbox.
    public string Python { get; init; } = "/usr/bin/python3";

    // Cache de pacotes NuGet do host, montado só leitura quando o pedido pede a toolchain offline.
    public string? CacheNuGet { get; init; }

    // Ferramentas de build por projeto (#463, AD-146), pelo alias com @: só a sessão de escrita daquele alias as recebe.
    // Sem entrada para o alias, a sessão é a de sempre.
    public IReadOnlyDictionary<string, FerramentasDoProjeto> Projetos { get; init; } =
        new Dictionary<string, FerramentasDoProjeto>(StringComparer.Ordinal);

    // Home do usuário do host: nunca pode ser montada nem conter a raiz gravável inteira.
    public string HomeDoHost { get; init; } = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

    public IReadOnlyDictionary<Dante.Domain.Agentes.AgentKind, PerfilDeSandboxDoProvedor> Provedores { get; init; } =
        new Dictionary<Dante.Domain.Agentes.AgentKind, PerfilDeSandboxDoProvedor>();

    public const int TamanhoMaximoDoSocket = 107;

    // O mesmo comprimento que EstadoDoSandbox usa: <raiz>/<32 hex>/egress/egress.sock.
    internal static int TamanhoDoSocket(string raiz) => raiz.TrimEnd('/').Length + 1 + 32 + "/egress/egress.sock".Length;

    public void Validar()
    {
        Absoluto(RaizDoEstado, "Raiz do estado do sandbox");
        Absoluto(Bubblewrap, "Bubblewrap");
        Absoluto(Python, "Python da ponte de rede");
        Absoluto(HomeDoHost, "Home do host");
        if (!Python.StartsWith("/usr/", StringComparison.Ordinal))
            throw new ArgumentException("O Python da ponte de rede precisa estar sob /usr, o único sistema do host visível no sandbox.");
        if (CacheNuGet is not null) Absoluto(CacheNuGet, "Cache NuGet");
        if (TamanhoDoSocket(RaizDoEstado) > TamanhoMaximoDoSocket)
            throw new ArgumentException("Raiz do estado do sandbox longa demais para o socket Unix do proxy (108 bytes).");
        if (CaminhosDoSandbox.Contem(RaizDoEstado, HomeDoHost))
            throw new ArgumentException("A raiz do estado do sandbox não pode conter a home do host.");
        foreach (var (agente, perfil) in Provedores)
        {
            if (!Enum.IsDefined(agente)) throw new ArgumentException("Provider desconhecido no perfil de sandbox.");
            ArgumentNullException.ThrowIfNull(perfil);
            // O token de longa duração é do Claude (#512, AD-169): outro provider com a opção é configuração errada, não ignorada.
            if (perfil.ReferenciaDoTokenDeLongaDuracao is not null && agente != Dante.Domain.Agentes.AgentKind.Claude)
                throw new ArgumentException($"ReferenciaDoTokenDeLongaDuracao só vale para o perfil do Claude, não para {agente}.");
            perfil.Validar();
        }
        foreach (var (alias, ferramentas) in Projetos)
        {
            ArgumentNullException.ThrowIfNull(ferramentas);
            ferramentas.Validar(alias, HomeDoHost, RaizDoEstado, VisiveisAlemDe(alias));
        }
    }

    // O que outras montagens expõem a uma sessão do alias: os binds comuns a toda sessão (/usr, o /etc do host e o cache
    // NuGet global, que continua como está) e as bases dos outros projetos. A base de um alias não pode se sobrepor a nada disso.
    internal IEnumerable<string> VisiveisAlemDe(string alias) =>
        new[] { "/usr" }.Concat(MontagemDoBubblewrap.EtcDoHost)
            .Concat(CacheNuGet is null ? [] : [CacheNuGet])
            .Concat(Projetos.Where(p => p.Key != alias).SelectMany(p => p.Value?.Montagens ?? []).Select(m => m?.Origem).OfType<string>());

    // Primeira raiz ou diretório Git da sessão que contém a base de outro projeto, ou fica dentro dela, nos dois sentidos.
    // Compara a origem declarada e o caminho real dela (um link no caminho da base de outro alias não a esconde). O alias
    // da sessão fica de fora: a própria base é conferida pelas regras dela ao resolver as montagens.
    internal (string Caminho, string Alias)? BaseDeOutroProjetoSobreposta(string? aliasDaSessao, IEnumerable<string> caminhosDaSessao)
    {
        var proprio = aliasDaSessao?.ToLowerInvariant();
        var bases = Projetos.Where(p => p.Key != proprio)
            .SelectMany(p => (p.Value?.Montagens ?? []).Select(m => m?.Origem).OfType<string>()
                .SelectMany(origem => new[] { origem, CaminhosDoSandbox.CaminhoResolvido(origem) }).OfType<string>()
                .Select(origem => (Origem: origem, Alias: p.Key)))
            .ToArray();
        foreach (var caminho in caminhosDaSessao)
            foreach (var (origem, alias) in bases)
                if (CaminhosDoSandbox.Contem(caminho, origem) || CaminhosDoSandbox.Contem(origem, caminho))
                    return (caminho, alias);
        return null;
    }

    // Ferramentas declaradas para o projeto da sessão; nulo quando o alias não tem seção.
    internal FerramentasDoProjeto? FerramentasDe(string? alias) =>
        alias is not null && Projetos.TryGetValue(alias.ToLowerInvariant(), out var ferramentas) ? ferramentas : null;

    private static void Absoluto(string? caminho, string nome)
    {
        if (string.IsNullOrWhiteSpace(caminho) || !Path.IsPathFullyQualified(caminho) || Path.GetFullPath(caminho) != caminho.TrimEnd('/') && caminho != "/")
            throw new ArgumentException($"{nome}: caminho absoluto e normalizado obrigatório.");
    }

    // Perfil do Claude Code validado no spike #335: só api.anthropic.com:443, credencial mínima sem refresh token e
    // tráfego não essencial, telemetria e atualização automática desligados.
    public static PerfilDeSandboxDoProvedor PerfilDoClaude(string homeDoHost) => new()
    {
        NomeDoExecutavel = "claude",
        Egress = [new DestinoDeEgress("api.anthropic.com", 443)],
        Credencial = TipoDeCredencialDoProvedor.ClaudeOAuthSemRenovacao,
        OrigemDaCredencial = Path.Combine(homeDoHost, ".claude", ".credentials.json"),
        Ambiente = new Dictionary<string, string>
        {
            ["CLAUDE_CONFIG_DIR"] = AmbienteDoSandbox.Home + "/.claude",
            ["DISABLE_AUTOUPDATER"] = "1",
            ["CLAUDE_CODE_DISABLE_NONESSENTIAL_TRAFFIC"] = "1",
            ["DISABLE_TELEMETRY"] = "1",
            ["DISABLE_ERROR_REPORTING"] = "1"
        }
    };

    // Seção SandboxDeSo: RaizDoEstado, Bubblewrap, Python, CacheNuGet e Provedores:<Claude|Codex>:{Egress (lista
    // host:porta), Credencial, OrigemDaCredencial, ReferenciaDoTokenDeLongaDuracao, MargemDaCredencialMinutos, PrazoMaximoMinutos,
    // MemoriaMaximaMiB, TarefasMaximas} e Projetos:<alias sem @>:{Montagens (lista de Origem e Destino), Ambiente, Validacao}. O provider listado parte do perfil conhecido dele (Claude) e só o que estiver na seção muda; um
    // provider sem perfil conhecido precisa declarar NomeDoExecutavel. Valor inválido recusa a configuração inteira.
    // Referências do token de longa duração declaradas na seção SandboxDeSo (#513, AD-170), lidas só pelo texto: a validação e os
    // conectores, que não compõem o sandbox dos agentes, conferem que nenhuma montagem delas as alcança, mesmo com o sandbox desligado.
    public static IReadOnlyList<string> ReferenciasConfiguradas(IConfiguration configuracao)
    {
        ArgumentNullException.ThrowIfNull(configuracao);
        return configuracao.GetSection("SandboxDeSo:Provedores").GetChildren()
            .Select(filho => filho["ReferenciaDoTokenDeLongaDuracao"]).OfType<string>().Where(r => r.Length > 0).ToArray();
    }

    public static OpcoesSandboxDeSo DaConfiguracao(IConfiguration secao, string homeDoHost)
    {
        ArgumentNullException.ThrowIfNull(secao);
        var provedores = new Dictionary<Dante.Domain.Agentes.AgentKind, PerfilDeSandboxDoProvedor>();
        foreach (var filho in secao.GetSection("Provedores").GetChildren())
        {
            if (!Enum.TryParse<Dante.Domain.Agentes.AgentKind>(filho.Key, ignoreCase: false, out var agente) || !Enum.IsDefined(agente))
                throw new ArgumentException($"Provider desconhecido em SandboxDeSo:Provedores: {filho.Key}.");
            var perfil = agente == Dante.Domain.Agentes.AgentKind.Claude ? PerfilDoClaude(homeDoHost)
                : new PerfilDeSandboxDoProvedor { NomeDoExecutavel = filho["NomeDoExecutavel"] ?? "" };
            if (filho["NomeDoExecutavel"] is { } nome) perfil = perfil with { NomeDoExecutavel = nome };
            if (filho.GetSection("Egress").Exists())
                perfil = perfil with { Egress = filho.GetSection("Egress").GetChildren().Select(item => DestinoDeEgress.Interpretar(item.Value ?? "")).ToArray() };
            if (filho["Credencial"] is { } credencial)
                perfil = perfil with
                {
                    Credencial = Enum.TryParse<TipoDeCredencialDoProvedor>(credencial, ignoreCase: false, out var tipo) && Enum.IsDefined(tipo)
                        ? tipo : throw new ArgumentException($"Credencial desconhecida no perfil {filho.Key}: {credencial}.")
                };
            if (filho["OrigemDaCredencial"] is { } origem) perfil = perfil with { OrigemDaCredencial = origem };
            if (filho["ReferenciaDoTokenDeLongaDuracao"] is { } referencia)
                perfil = perfil with { ReferenciaDoTokenDeLongaDuracao = referencia };
            if (Inteiro(filho, "MargemDaCredencialMinutos") is { } margem) perfil = perfil with { MargemDaCredencial = TimeSpan.FromMinutes(margem) };
            var limites = perfil.Limites;
            if (Inteiro(filho, "PrazoMaximoMinutos") is { } prazo) limites = limites with { PrazoMaximo = TimeSpan.FromMinutes(prazo) };
            if (Inteiro(filho, "MemoriaMaximaMiB") is { } memoria) limites = limites with { MemoriaMaximaBytes = memoria * 1024L * 1024 };
            if (Inteiro(filho, "TarefasMaximas") is { } tarefas) limites = limites with { TarefasMaximas = (int)tarefas };
            provedores[agente] = perfil with { Limites = limites };
        }
        var opcoes = new OpcoesSandboxDeSo
        {
            RaizDoEstado = secao["RaizDoEstado"] ?? Path.Combine(homeDoHost, ".dante", "sandbox"),
            Bubblewrap = secao["Bubblewrap"] ?? "/usr/bin/bwrap",
            Python = secao["Python"] ?? "/usr/bin/python3",
            CacheNuGet = secao["CacheNuGet"],
            HomeDoHost = homeDoHost,
            Provedores = provedores,
            Projetos = ProjetosDaConfiguracao(secao.GetSection("Projetos"))
        };
        opcoes.Validar();
        return opcoes;
    }

    private static Dictionary<string, FerramentasDoProjeto> ProjetosDaConfiguracao(IConfigurationSection secao)
    {
        var projetos = new Dictionary<string, FerramentasDoProjeto>(StringComparer.Ordinal);
        foreach (var projeto in secao.GetChildren())
        {
            var alias = "@" + projeto.Key;
            if (!FerramentasDoProjeto.AliasValido(alias))
                throw new ArgumentException($"Alias inválido em SandboxDeSo:Projetos: {projeto.Key} (use o alias sem @, em minúsculas).");
            SoChaves(projeto, alias, "Montagens", "Ambiente", "Validacao");
            var montagens = projeto.GetSection("Montagens").GetChildren().Select(montagem =>
            {
                SoChaves(montagem, alias, "Origem", "Destino");
                return new MontagemDoProjeto(montagem["Origem"] ?? "", montagem["Destino"] ?? "");
            }).ToArray();
            var ambiente = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var variavel in projeto.GetSection("Ambiente").GetChildren())
                ambiente[variavel.Key] = variavel.Value
                    ?? throw new ArgumentException($"Variável {variavel.Key} do projeto {alias} sem valor em SandboxDeSo:Projetos.");
            projetos[alias] = new FerramentasDoProjeto { Montagens = montagens, Ambiente = ambiente, Validacao = projeto["Validacao"] ?? "" };
        }
        return projetos;
    }

    private static void SoChaves(IConfigurationSection secao, string alias, params string[] permitidas)
    {
        if (secao.GetChildren().FirstOrDefault(filho => !permitidas.Contains(filho.Key, StringComparer.Ordinal)) is { } desconhecida)
            throw new ArgumentException($"Chave desconhecida em SandboxDeSo:Projetos do projeto {alias}: {desconhecida.Key}.");
    }

    private static long? Inteiro(IConfiguration secao, string chave) => secao[chave] is not { } valor ? null
        : long.TryParse(valor, NumberStyles.None, CultureInfo.InvariantCulture, out var numero) && numero <= int.MaxValue ? numero
        : throw new ArgumentException($"Valor inteiro inválido em {chave}: {valor}.");
}
