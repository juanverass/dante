using System.Diagnostics;
using System.Runtime.InteropServices;
using Dante.Application.Agentes;
using Dante.Domain.Agentes;
using Microsoft.Extensions.Logging;

namespace Dante.Infrastructure.Agentes.Sandbox;

// Lançador de sessão de agente em sandbox de SO (#341), aplicado de fora ao processo inteiro da CLI, como comprovado no
// spike #335: bubblewrap dentro do scope systemd exclusivo da AD-63 (--expand-environment=no, bootstrap fixo, handshake
// e pidfd), com prazo, memória e tarefas do perfil como propriedades do scope. Por sessão: estado efêmero 0700, HOME
// novo, /etc sintético, credencial mínima do provider e um proxy de saída no host com a allowlist exata do perfil.
// Não depende de prompt, de conteúdo da Issue nem da worktree: modo, raízes e destinos vêm do D.A.N.T.E. e do perfil.
// Falha em qualquer etapa recusa a sessão (nenhum agente sem sandbox) e desfaz o que já existia.
[System.Runtime.Versioning.SupportedOSPlatform("linux")]
public sealed class SandboxDeSo : ICredencialDoAgente
{
    private readonly OpcoesSandboxDeSo opcoes;
    private readonly IAgentExecutableResolver resolvedor;
    private readonly TimeProvider relogio;
    private readonly ILogger? logger;
    private readonly Func<CancellationToken, Task<IReadOnlyCollection<string>>> scopesCarregados;
    private readonly Func<string, CancellationToken, Task> pararScope;
    private readonly RenovacaoDoLoginDoClaude renovacao;

    public SandboxDeSo(OpcoesSandboxDeSo opcoes, IAgentExecutableResolver resolvedor, TimeProvider? relogio = null,
        ILogger<SandboxDeSo>? logger = null)
        : this(opcoes, resolvedor, relogio, logger, null)
    {
    }

    internal SandboxDeSo(OpcoesSandboxDeSo opcoes, IAgentExecutableResolver resolvedor, TimeProvider? relogio, ILogger? logger,
        Func<CancellationToken, Task<IReadOnlyCollection<string>>>? scopesCarregados,
        Func<string, CancellationToken, Task>? pararScope = null, RenovacaoDoLoginDoClaude? renovacao = null)
    {
        ArgumentNullException.ThrowIfNull(opcoes);
        ArgumentNullException.ThrowIfNull(resolvedor);
        opcoes.Validar();
        this.opcoes = opcoes;
        this.resolvedor = resolvedor;
        this.relogio = relogio ?? TimeProvider.System;
        this.logger = logger;
        this.scopesCarregados = scopesCarregados ?? (async token =>
            (await new UnidadesDeContencaoSystemd().ListarAsync(token)).ToHashSet(StringComparer.Ordinal));
        this.pararScope = pararScope ?? ((unidade, token) => new UnidadesDeContencaoSystemd().PararAsync(unidade, token));
        this.renovacao = renovacao ?? new RenovacaoDoLoginDoClaude();
    }

    // Há perfil configurado para o provider. Não garante que o host tenha bwrap e systemd: isso é conferido a cada
    // lançamento, e a falta recusa a sessão.
    public bool Suporta(AgentKind agente) => opcoes.Provedores.ContainsKey(agente);

    // Credencial do host conferida antes de um passo (#369, AD-96), pela mesma regra do lançamento, que confere de novo.
    public CredencialInsuficiente? Conferir(AgentKind agente)
    {
        if (!opcoes.Provedores.TryGetValue(agente, out var perfil) ||
            perfil.Credencial != TipoDeCredencialDoProvedor.ClaudeOAuthSemRenovacao) return null;
        try
        {
            CredencialMinima.DoClaude(perfil.OrigemDaCredencial!, relogio.GetUtcNow(),
                perfil.Limites.PrazoMaximo + perfil.MargemDaCredencial);
            return null;
        }
        catch (CredencialDoSandboxInsuficienteException exception)
        {
            return new CredencialInsuficiente(exception.Message, exception.VenceEm);
        }
    }

    // Renovação preventiva no host (AD-141): só a credencial que o sandbox recebe sem refresh token. A CLI roda no host,
    // fora de qualquer sandbox, com o refresh token só no ambiente dela. A troca revoga o access token anterior: quem chama
    // só renova sem sessão de escrita em andamento.
    public async Task<bool?> RenovarAsync(AgentKind agente, CancellationToken cancellationToken)
    {
        if (!opcoes.Provedores.TryGetValue(agente, out var perfil) ||
            perfil.Credencial != TipoDeCredencialDoProvedor.ClaudeOAuthSemRenovacao) return null;
        var executavel = resolvedor.Resolve(agente);
        var falha = executavel is null ? "a CLI do Claude não está instalada no host"
            : await renovacao.RenovarAsync(Path.GetFullPath(executavel), perfil.OrigemDaCredencial!, opcoes.HomeDoHost, cancellationToken);
        if (falha is null)
        {
            logger?.LogInformation("Login do {Provider} renovado no host antes da sessão.", agente);
            return true;
        }
        logger?.LogWarning("Renovação do login do {Provider} no host falhou: {Motivo}. Sessões de escrita aguardam a renovação; " +
            "se persistir, rode `claude auth login` com a conta do Worker.", agente, falha);
        return false;
    }

    // Decisões do proxy da última sessão iniciada por este lançador, para evidência e diagnóstico (destino e motivo).
    internal Func<IReadOnlyList<DecisaoDeEgress>>? DecisoesDaUltimaSessao { get; private set; }

    internal async Task<ProcessoContido> IniciarAsync(AgentProcessRequest request, ProcessStartInfo modelo,
        CancellationToken cancellationToken)
    {
        var pedido = request.Sandbox ?? throw new ArgumentException("Pedido sem sandbox.", nameof(request));
        if (!Enum.IsDefined(pedido.Modo)) throw new AgentProcessStartException("Modo do sandbox inválido.");
        if (request.IsGeneral) throw new AgentProcessStartException("O General Mode não roda no sandbox de repositório.");
        // Mesma regra de bindings dos lançamentos sem sandbox (#348): valor com credencial reservada do host recusa a
        // sessão antes de qualquer estado; nomes reservados são descartados pelo AmbienteDoSandbox.
        if (PoliticaDeAmbienteDosAgentes.ConferirBindings(request.EnvironmentVariables) is { } recusa)
            throw new AgentProcessStartException(recusa);
        if (!opcoes.Provedores.TryGetValue(request.Agent, out var perfil))
            throw new AgentProcessStartException($"O provider {request.Agent} não tem perfil de sandbox de SO; sessão recusada.");
        if (!OperatingSystem.IsLinux()) throw new AgentProcessStartException("Sandbox de SO disponível apenas em Linux.");
        ExigirExecutavel(opcoes.Bubblewrap, "bubblewrap");
        var comRede = perfil.Egress.Count > 0;
        if (comRede) ExigirExecutavel(opcoes.Python, "Python da ponte de rede");

        var executavel = resolvedor.Resolve(request.Agent)
            ?? throw new AgentProcessStartException($"{request.Agent} executable is unavailable. Install it and add its native binary to PATH.");
        var real = Path.GetFullPath(executavel);
        var info = new FileInfo(real);
        // O link ~/.local/bin/claude aponta para a versão instalada: monta-se o arquivo final, nunca o link.
        if (info.LinkTarget is not null) real = info.ResolveLinkTarget(returnFinalTarget: true)?.FullName ?? real;
        if (!File.Exists(real) || new FileInfo(real).LinkTarget is not null)
            throw new AgentProcessStartException("Executável do agente inexistente para o sandbox.");

        var trabalho = CaminhosDoSandbox.RaizDeTrabalho(request.WorkingDirectory, opcoes.HomeDoHost, opcoes.RaizDoEstado);
        var adicionais = (pedido.RaizesAdicionais ?? []).Select(raiz =>
            CaminhosDoSandbox.RaizDeTrabalho(raiz, opcoes.HomeDoHost, opcoes.RaizDoEstado)).Distinct(StringComparer.Ordinal).ToArray();
        var raizes = new[] { trabalho }.Concat(adicionais).ToArray();
        if (raizes.Distinct(StringComparer.Ordinal).Count() != raizes.Length ||
            raizes.Any(a => raizes.Any(b => a != b && CaminhosDoSandbox.Contem(a, b))))
            throw new AgentProcessStartException("Raízes do sandbox repetidas ou aninhadas.");
        var gits = raizes.Select(CaminhosDoSandbox.DiretorioGitComum).OfType<string>().Distinct(StringComparer.Ordinal).ToArray();
        if (gits.Any(git => raizes.Any(raiz => CaminhosDoSandbox.Contem(git, raiz))))
            throw new AgentProcessStartException("Uma raiz do sandbox fica dentro de um diretório Git comum.");
        string? nuget = null;
        // Cache declarado pelo host entra em toda sessão (#369, AD-98): o implementador compila e testa sem rede antes de entregar.
        if (pedido.ComCacheNuGet || opcoes.CacheNuGet is not null)
            nuget = CaminhosDoSandbox.DiretorioReal(opcoes.CacheNuGet
                ?? throw new AgentProcessStartException("Toolchain offline pedida sem cache NuGet configurado."), "Cache NuGet");
        var postgreSql = pedido.PostgreSqlDeTeste is { } pg ? CaminhosDoSandbox.DiretorioReal(pg.DiretorioDoSocket, "Socket do PostgreSQL de teste") : null;

        await LimparOrfaosAsync(cancellationToken);
        var estado = EstadoDoSandbox.Criar(opcoes.RaizDoEstado, geteuid(), getegid());
        ProxyDeEgress? proxy = null;
        var transferido = false;
        try
        {
            var vencimento = CredencialMinima.Gravar(perfil, estado.Home, relogio.GetUtcNow());
            if (comRede)
            {
                proxy = ProxyDeEgress.Iniciar(estado.Socket, perfil.Egress, logger);
                var ativo = proxy;
                DecisoesDaUltimaSessao = () => ativo.Decisoes;
            }
            var plano = new PlanoDoSandbox(real, perfil.NomeDoExecutavel, pedido.Modo, trabalho, adicionais, gits, estado.Caminho,
                comRede, nuget, postgreSql);
            var inicio = new ProcessStartInfo(opcoes.Bubblewrap)
            {
                UseShellExecute = false, WorkingDirectory = trabalho, CreateNoWindow = true,
                RedirectStandardInput = modelo.RedirectStandardInput, RedirectStandardOutput = true, RedirectStandardError = true,
                StandardInputEncoding = modelo.StandardInputEncoding, StandardOutputEncoding = modelo.StandardOutputEncoding,
                StandardErrorEncoding = modelo.StandardErrorEncoding
            };
            inicio.Environment.Clear();
            var ambiente = AmbienteDoSandbox.Montar(perfil, request.EnvironmentVariables, comRede, gits.Length > 0, nuget is not null);
            if (pedido.PostgreSqlDeTeste is { } teste)
                ambiente["DANTE_TEST_POSTGRES"] = $"Host={AmbienteDoSandbox.DiretorioDoPostgreSql};Username={teste.Usuario};" +
                    $"Password={teste.Senha};Database={teste.Banco}";
            foreach (var (nome, valor) in ambiente) inicio.Environment[nome] = valor;
            foreach (var argumento in MontagemDoBubblewrap.Argumentos(plano, request.Arguments)) inicio.ArgumentList.Add(argumento);

            logger?.LogInformation(
                "Sandbox de SO {Unidade}: provider {Provider}, modo {Modo}, {Raizes} raiz(es), rede {Rede}, credencial vence {Vencimento:u}",
                estado.Unidade, request.Agent, pedido.Modo, raizes.Length,
                comRede ? string.Join(",", perfil.Egress) : "nenhuma", vencimento);
            var contido = await ContencaoSystemd.IniciarAsync(inicio, cancellationToken, identificador: estado.Id,
                propriedades: perfil.Limites.PropriedadesDoScope());
            var resultado = contido with { Contencao = new ContencaoDoSandbox(contido.Contencao, estado, proxy) };
            transferido = true;
            return resultado;
        }
        catch (Exception falha) when (!transferido)
        {
            // A contenção já confirmou o scope vazio (ou nunca o criou) antes de chegar aqui.
            if (proxy is not null) await proxy.DisposeAsync();
            try { estado.Remover(); }
            catch (Exception erroDeLimpeza) when (erroDeLimpeza is IOException or UnauthorizedAccessException)
            {
                throw new AgentProcessStartException("Sandbox recusado e estado da sessão não removido; fica para a limpeza de órfãos.",
                    new AggregateException(falha, erroDeLimpeza));
            }
            if (falha is OperationCanceledException or AgentProcessStartException) throw;
            if (falha is CredencialDoSandboxInsuficienteException) throw new AgentProcessStartException(falha.Message, falha);
            throw new AgentProcessStartException("Não foi possível montar o sandbox de SO; sessão recusada.", falha);
        }
    }

    // Reconciliação depois de uma queda do Worker (#343). Sem --die-with-parent (AD-78), o scope de uma sessão pode
    // sobreviver ao Worker até o RuntimeMaxSec do perfil. Antes de cada lançamento e na inicialização do Worker:
    // 1. scope carregado cujo estado não tem dono vivo (EstadoDoSandbox.SemDono) é parado pelo nome exato
    //    dante-agent-<id>.scope (systemctl stop mata o grupo inteiro);
    // 2. o estado é removido sem seguir links só quando o scope não está mais carregado (listagem nova).
    // Listagem ilegível adia tudo (nada é parado sem comparar com o gerenciador); falha ao parar mantém o estado para
    // a próxima passada. Scope sem estado não é tocado aqui (pode não ser do sandbox): a recuperação do ledger
    // (AD-67) para os registrados de um boot anterior.
    internal async Task<IReadOnlyList<string>> LimparOrfaosAsync(CancellationToken cancellationToken) =>
        (await RecuperarAsync(cancellationToken)).EstadosRemovidos;

    public async Task<RelatorioDeOrfaosDoSandbox> RecuperarAsync(CancellationToken cancellationToken = default)
    {
        IReadOnlyCollection<string> carregados;
        try { carregados = await scopesCarregados(cancellationToken); }
        catch (Exception exception) when (exception is IOException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            logger?.LogWarning("Limpeza de estados de sandbox adiada: scopes do systemd ilegíveis.");
            return new RelatorioDeOrfaosDoSandbox([], [], [], ListagemIndisponivel: true);
        }
        List<string> parados = [], falhas = [];
        foreach (var unidade in EstadoDoSandbox.SemDono(opcoes.RaizDoEstado).Select(id => "dante-agent-" + id + ".scope")
                     .Where(carregados.Contains))
        {
            try
            {
                await pararScope(unidade, cancellationToken);
                parados.Add(unidade);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                falhas.Add(unidade);
            }
        }
        if (parados.Count > 0)
        {
            logger?.LogWarning("Scopes de sandbox sem dono parados: {Quantidade}.", parados.Count);
            try { carregados = await scopesCarregados(cancellationToken); }
            catch (Exception exception) when (exception is IOException or InvalidOperationException or System.ComponentModel.Win32Exception)
            {
                logger?.LogWarning("Limpeza de estados de sandbox adiada: scopes do systemd ilegíveis depois da parada.");
                return new RelatorioDeOrfaosDoSandbox(parados, falhas, [], ListagemIndisponivel: true);
            }
        }
        if (falhas.Count > 0) logger?.LogWarning("Scopes de sandbox sem dono que não pararam: {Quantidade}.", falhas.Count);
        var (removidos, _) = EstadoDoSandbox.LimparOrfaos(opcoes.RaizDoEstado, unidade => carregados.Contains(unidade));
        if (removidos.Count > 0) logger?.LogWarning("Estados de sandbox órfãos removidos: {Quantidade}.", removidos.Count);
        return new RelatorioDeOrfaosDoSandbox(parados, falhas, removidos, ListagemIndisponivel: false);
    }

    private static void ExigirExecutavel(string caminho, string nome)
    {
        if (!File.Exists(caminho) || access(caminho, 1) != 0)
            throw new AgentProcessStartException($"Sandbox de SO indisponível: {nome} ausente ({caminho}).");
    }

    [DllImport("libc")] private static extern uint geteuid();
    [DllImport("libc")] private static extern uint getegid();
    [DllImport("libc", SetLastError = true)] private static extern int access(string path, int mode);
}

// Resultado de uma reconciliação: scopes sem dono parados, os que não pararam, estados removidos e se a listagem do
// systemd falhou (nesse caso nada foi tocado).
public sealed record RelatorioDeOrfaosDoSandbox(IReadOnlyList<string> ScopesParados, IReadOnlyList<string> ScopesNaoParados,
    IReadOnlyList<string> EstadosRemovidos, bool ListagemIndisponivel);

// A contenção da AD-63 mais a desmontagem do sandbox. O proxy cai primeiro (o agente perde a saída de rede no mesmo
// instante); o estado só é removido depois de o scope estar confirmadamente vazio. Se a confirmação falha, o estado fica
// (nenhum processo pode estar usando um HOME apagado por engano) e a limpeza de órfãos o remove depois.
[System.Runtime.Versioning.SupportedOSPlatform("linux")]
internal sealed class ContencaoDoSandbox(IContencaoDeAgente interna, EstadoDoSandbox estado, ProxyDeEgress? proxy)
    : IContencaoDeAgente
{
    private int desmontado;

    public string? Unidade => interna.Unidade;

    public async Task EncerrarEConfirmarVaziaAsync(CancellationToken cancellationToken)
    {
        if (proxy is not null) await proxy.DisposeAsync();
        await interna.EncerrarEConfirmarVaziaAsync(cancellationToken);
        if (Interlocked.Exchange(ref desmontado, 1) == 0) estado.Remover();
    }

    public void Dispose()
    {
        proxy?.DisposeAsync().AsTask().GetAwaiter().GetResult();
        interna.Dispose();
        estado.Dispose();
    }
}
