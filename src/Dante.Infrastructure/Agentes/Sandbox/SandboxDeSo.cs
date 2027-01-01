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

    // Quanto uma sondagem dos estados espera pela trava da varredura (EstadoDoSandbox.TravarVarredura); os testes a encurtam.
    internal TimeSpan? EsperaDaVarredura { get => esperaDaVarredura; init => esperaDaVarredura = value; }
    private readonly TimeSpan? esperaDaVarredura;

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

    // Escrita isolada na área de trabalho de uma sessão de produção (#414, AD-107): áreas configuradas e perfil do provider
    // que entrega credencial ao agente. Um perfil sem credencial só serve à sonda local lançada direto aqui (sem sessão), e
    // a sessão recusa antes de lançar a CLI.
    public bool SuportaEscritaIsolada(AgentKind agente) => opcoes.AreasDeTrabalho is not null &&
        opcoes.Provedores.TryGetValue(agente, out var perfil) && perfil.Credencial != TipoDeCredencialDoProvedor.Nenhuma;

    // Trecho do prompt do implementador com as ferramentas de build do projeto (#463, AD-146); nulo sem seção para o alias.
    public string? InstrucoesDoProjeto(string? alias) => opcoes.FerramentasDe(alias)?.Instrucoes();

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

    // Ponte de ferramentas da última sessão iniciada por este lançador (#401), para evidência: conexões aceitas.
    internal PonteDeFerramentas? FerramentasDaUltimaSessao { get; private set; }

    // Escrita isolada (#414, AD-107): o lançamento acontece dentro da ocupação ativa da área, e o scope lançado fica
    // vinculado a ela. Liberar a área espera este lançamento e para o scope antes de soltar a posse; uma ocupação que já
    // terminou recusa antes de qualquer estado.
    internal async Task<ProcessoContido> IniciarAsync(AgentProcessRequest request, ProcessStartInfo modelo,
        CancellationToken cancellationToken)
    {
        // Tudo o que vem do chamador é fixado uma vez, antes de qualquer conferência: a mesma cópia imutável segue até o
        // bwrap do agente e até o segundo sandbox de cada servidor de ferramenta, aberto depois na conexão.
        request = Fixado(request);
        if (request.Sandbox?.AreaDeTrabalho is not { } pedida) return await IniciarCoreAsync(request, modelo, cancellationToken);
        var ocupacao = OcupacaoDe(pedida);
        return await LancarNaOcupacaoAsync(ocupacao, () => ocupacao.Segura,
            () => IniciarCoreAsync(request, modelo, cancellationToken),
            contido => token => contido.Contencao.EncerrarEConfirmarVaziaAsync(token));
    }

    internal static AgentProcessRequest Fixado(AgentProcessRequest request) => request with
    {
        Arguments = request.Arguments is null ? null! : PedidoDeSandboxDeSo.Fixar(request.Arguments),
        EnvironmentVariables = request.EnvironmentVariables is null ? null : PedidoDeSandboxDeSo.Fixar(request.EnvironmentVariables),
        Sandbox = request.Sandbox?.Fixado()
    };

    // O processo lançado é sempre vinculado pelo próprio lançamento, mesmo que o encerramento da ocupação tenha começado no
    // meio: a parada dele fica com o encerramento, nunca é feita por fora. Assim a falha de parar chega ao encerramento, que
    // prende a área e as entradas (as travas não são soltas com o processo talvez vivo). Se o encerramento começou, quem
    // lançou espera essa parada e recusa a sessão, com a falha da parada quando houver.
    internal static async Task<T> LancarNaOcupacaoAsync<T>(Dante.Application.Execucoes.OcupacaoDaAreaDeTrabalho ocupacao, Func<bool> segura,
        Func<Task<T>> lancar, Func<T, Func<CancellationToken, Task>> parada)
    {
        Dante.Application.Execucoes.OcupacaoDaAreaDeTrabalho.LancamentoNaArea lancamento;
        try
        {
            lancamento = ocupacao.IniciarLancamento();
        }
        catch (InvalidOperationException falha)
        {
            throw new AgentProcessStartException(falha.Message, falha);
        }
        T lancado;
        bool encerrando;
        using (lancamento)
        {
            if (!segura())
                throw new AgentProcessStartException("A área de trabalho não está ocupada por esta escrita; sessão recusada.");
            lancado = await lancar();
            lancamento.Vincular(parada(lancado));
            encerrando = !ocupacao.Ativa;
        }
        if (!encerrando) return lancado;
        try
        {
            await ocupacao.PararVinculadosAsync(CancellationToken.None);
        }
        catch (InvalidOperationException falha)
        {
            throw new AgentProcessStartException(
                "A ocupação da área de trabalho terminou durante o lançamento e o processo não pôde ser parado; a área " +
                "continua presa.", falha);
        }
        throw new AgentProcessStartException("A ocupação da área de trabalho terminou durante o lançamento; sessão encerrada.");
    }

    // Só a ocupação real de uma área desta raiz configurada é montada; outra implementação nunca chega ao bwrap.
    private AreasDeTrabalhoDasExecucoes.OcupacaoNoDisco OcupacaoDe(AreaDeTrabalhoDoSandbox pedida)
    {
        var raiz = opcoes.AreasDeTrabalho?.Raiz
            ?? throw new AgentProcessStartException("Áreas de trabalho não configuradas no sandbox; escrita isolada recusada.");
        if (pedida.Ocupacao is not AreasDeTrabalhoDasExecucoes.OcupacaoNoDisco ocupacao || ocupacao.Raiz != raiz)
            throw new AgentProcessStartException("A área de trabalho não vem de uma ocupação desta raiz; sessão recusada.");
        return ocupacao;
    }

    private async Task<ProcessoContido> IniciarCoreAsync(AgentProcessRequest request, ProcessStartInfo modelo,
        CancellationToken cancellationToken)
    {
        var pedido = request.Sandbox ?? throw new ArgumentException("Pedido sem sandbox.", nameof(request));
        if (!Enum.IsDefined(pedido.Modo)) throw new AgentProcessStartException("Modo do sandbox inválido.");
        var isolada = pedido.Modo == ModoDoSandbox.LeituraIsolada;
        var naArea = pedido.Modo == ModoDoSandbox.EscritaIsolada;
        // Só a leitura isolada (#401) e a escrita na área de trabalho (#414) rodam sem repositório: nas demais, o General
        // Mode continua recusado.
        if (request.IsGeneral && !isolada && !naArea)
            throw new AgentProcessStartException("O General Mode não roda no sandbox de repositório.");
        // A área de trabalho só entra pela escrita isolada, e a escrita isolada só com ela (#414, AD-107): nenhuma raiz, Git,
        // cache, banco, ferramentas de projeto nem ferramentas do D.A.N.T.E.
        if ((pedido.AreaDeTrabalho is not null) != naArea)
            throw new AgentProcessStartException("A escrita isolada exige a área de trabalho da execução, e só ela; sessão recusada.");
        if (naArea && ((pedido.RaizesAdicionais?.Count ?? 0) > 0 || pedido.ComCacheNuGet || pedido.PostgreSqlDeTeste is not null ||
                       pedido.Projeto is not null || (pedido.Ferramentas?.Count ?? 0) > 0))
            throw new AgentProcessStartException(
                "Escrita isolada não monta repositório, cache NuGet, banco nem ferramentas; sessão recusada.");
        var ferramentas = pedido.Ferramentas ?? [];
        // Ferramentas do D.A.N.T.E. só entram pela leitura isolada (#401, AD-105); a escrita e a revisão seguem sem elas.
        if (ferramentas.Count > 0 && !isolada)
            throw new AgentProcessStartException("Ferramentas do D.A.N.T.E. no sandbox só na leitura isolada; sessão recusada.");
        if (ferramentas.Any(canal => canal is null || canal.Servidor is null || string.IsNullOrWhiteSpace(canal.Nome)) ||
            ferramentas.Select(canal => canal.Nome).Distinct(StringComparer.Ordinal).Count() != ferramentas.Count)
            throw new AgentProcessStartException("Canais de ferramenta do sandbox inválidos ou repetidos; sessão recusada.");
        // A leitura isolada vê só o runtime mínimo e o próprio diretório: nenhuma raiz, cache ou banco do host.
        if (isolada && ((pedido.RaizesAdicionais?.Count ?? 0) > 0 || pedido.ComCacheNuGet || pedido.PostgreSqlDeTeste is not null))
            throw new AgentProcessStartException("Leitura isolada não monta repositório, cache NuGet nem banco; sessão recusada.");
        // Ferramentas de projeto só na escrita (#463, AD-146): a revisão e a leitura isolada nunca as recebem.
        if (pedido.Projeto is not null && pedido.Modo != ModoDoSandbox.Escrita)
            throw new AgentProcessStartException("Ferramentas de projeto só na sessão de escrita; sessão recusada.");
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
        if (ferramentas.Count > 0)
        {
            // O repassador roda o Python configurado (o mesmo conferido aqui) sob env -i, e o lançador é o bash do /usr.
            ExigirExecutavel(opcoes.Python, "Python da ponte de ferramentas");
            ExigirExecutavel("/usr/bin/env", "env da ponte de ferramentas");
            PonteDeFerramentas.ScriptDoLancador(opcoes.Python);
            // O processo que interpreta o MCP de cada servidor roda num segundo sandbox: tudo conferido antes do estado.
            foreach (var canal in ferramentas)
                MontagemDoServidorDeFerramenta.Conferir(canal.Servidor, opcoes.HomeDoHost, opcoes.RaizDoEstado);
        }

        var executavel = resolvedor.Resolve(request.Agent)
            ?? throw new AgentProcessStartException($"{request.Agent} executable is unavailable. Install it and add its native binary to PATH.");
        var real = ExecutavelReal(executavel);

        string trabalho;
        string[] adicionais, raizes, gits, entradas = [];
        string? area = null;
        string? nuget = null, postgreSql = null;
        var ferramentasDoProjeto = opcoes.FerramentasDe(pedido.Projeto);
        IReadOnlyList<MontagemDoProjeto> montagensDoProjeto = [];
        if (isolada)
        {
            // O diretório de trabalho do pedido não é montado: o agente trabalha no diretório vazio da própria sessão.
            trabalho = AmbienteDoSandbox.DiretorioIsolado;
            adicionais = raizes = gits = [];
        }
        else if (naArea)
        {
            // O agente trabalha em /trabalho, que é a área da execução; o diretório de trabalho do pedido não é montado.
            trabalho = AmbienteDoSandbox.DiretorioIsolado;
            adicionais = raizes = gits = [];
            (area, entradas) = ConferirArea(pedido.AreaDeTrabalho!);
        }
        else
        {
            trabalho = CaminhosDoSandbox.RaizDeTrabalho(request.WorkingDirectory, opcoes.HomeDoHost, opcoes.RaizDoEstado);
            adicionais = (pedido.RaizesAdicionais ?? []).Select(raiz =>
                CaminhosDoSandbox.RaizDeTrabalho(raiz, opcoes.HomeDoHost, opcoes.RaizDoEstado)).Distinct(StringComparer.Ordinal).ToArray();
            raizes = new[] { trabalho }.Concat(adicionais).ToArray();
            if (raizes.Distinct(StringComparer.Ordinal).Count() != raizes.Length ||
                raizes.Any(a => raizes.Any(b => a != b && CaminhosDoSandbox.Contem(a, b))))
                throw new AgentProcessStartException("Raízes do sandbox repetidas ou aninhadas.");
            gits = raizes.Select(CaminhosDoSandbox.DiretorioGitComum).OfType<string>().Distinct(StringComparer.Ordinal).ToArray();
            if (gits.Any(git => raizes.Any(raiz => CaminhosDoSandbox.Contem(git, raiz))))
                throw new AgentProcessStartException("Uma raiz do sandbox fica dentro de um diretório Git comum.");
            // A base de outro projeto nunca entra pela raiz gravável ou pelo Git desta sessão (#463, AD-146), com ou sem seção
            // própria: raiz ou Git que contenha a base de outro alias, ou fique dentro dela, recusa a sessão.
            if (opcoes.BaseDeOutroProjetoSobreposta(pedido.Projeto, raizes.Concat(gits)) is { } sobreposicao)
                throw new AgentProcessStartException(
                    $"O caminho {sobreposicao.Caminho} da sessão se sobrepõe à base do projeto {sobreposicao.Alias}; sessão recusada.");
            // Cache declarado pelo host entra em toda sessão (#369, AD-98): o implementador compila e testa sem rede antes de entregar.
            if (pedido.ComCacheNuGet || opcoes.CacheNuGet is not null)
                nuget = CaminhosDoSandbox.DiretorioReal(opcoes.CacheNuGet
                    ?? throw new AgentProcessStartException("Toolchain offline pedida sem cache NuGet configurado."), "Cache NuGet");
            // Só as do alias da sessão: um projeto nunca recebe a montagem de outro. Origem ausente ou link recusa a sessão.
            // Nem dentro do que a sessão já monta (binds comuns, outras bases, as raízes e o Git desta sessão).
            if (ferramentasDoProjeto is not null)
            {
                var alias = pedido.Projeto!.ToLowerInvariant();
                montagensDoProjeto = ferramentasDoProjeto.Resolver(alias, opcoes.HomeDoHost, opcoes.RaizDoEstado,
                    opcoes.VisiveisAlemDe(alias).Concat(raizes).Concat(gits));
            }
            postgreSql = pedido.PostgreSqlDeTeste is { } pg ? CaminhosDoSandbox.DiretorioReal(pg.DiretorioDoSocket, "Socket do PostgreSQL de teste") : null;
            ConferirForaDasAreas(raizes.Concat(gits).Concat(montagensDoProjeto.Select(m => m.Origem))
                .Concat(nuget is null ? [] : [nuget]).Concat(postgreSql is null ? [] : [postgreSql]));
        }
        // O servidor de cada ferramenta roda num sandbox próprio, mas com binds do host pedidos nesta sessão.
        ConferirForaDasAreas(ferramentas.SelectMany(canal => canal.Servidor.Diretorios.Concat(canal.Servidor.Ocultos)
            .Concat(canal.Servidor.Sockets.Select(socket => socket.Origem)).Append(canal.Servidor.Executavel)));

        await LimparOrfaosAsync(cancellationToken);
        if (naArea) ConferirSemOrfaoNaArea(area!, entradas);
        var estado = EstadoDoSandbox.Criar(opcoes.RaizDoEstado, geteuid(), getegid());
        ProxyDeEgress? proxy = null;
        PonteDeFerramentas? ponte = null;
        var transferido = false;
        try
        {
            estado.RegistrarMontagens(area, entradas);
            var vencimento = CredencialMinima.Gravar(perfil, estado.Home, relogio.GetUtcNow());
            if (comRede)
            {
                proxy = ProxyDeEgress.Iniciar(estado.Socket, perfil.Egress, logger);
                var ativo = proxy;
                DecisoesDaUltimaSessao = () => ativo.Decisoes;
            }
            if (ferramentas.Count > 0)
            {
                EstadoDoSandbox.Escrever(Path.Combine(estado.Caminho, "ponte", "mcp.sh"), PonteDeFerramentas.ScriptDoLancador(opcoes.Python));
                var bubblewrap = opcoes.Bubblewrap;
                ponte = PonteDeFerramentas.Iniciar(estado.Ferramentas, ferramentas,
                    servidor => MontagemDoServidorDeFerramenta.Inicio(bubblewrap, servidor), logger);
                FerramentasDaUltimaSessao = ponte;
            }
            var plano = new PlanoDoSandbox(real, perfil.NomeDoExecutavel, pedido.Modo, trabalho, adicionais, gits, estado.Caminho,
                comRede, nuget, postgreSql, ponte is not null, montagensDoProjeto, area, entradas);
            var inicio = new ProcessStartInfo(opcoes.Bubblewrap)
            {
                UseShellExecute = false, WorkingDirectory = isolada ? estado.Trabalho : area ?? trabalho, CreateNoWindow = true,
                RedirectStandardInput = modelo.RedirectStandardInput, RedirectStandardOutput = true, RedirectStandardError = true,
                StandardInputEncoding = modelo.StandardInputEncoding, StandardOutputEncoding = modelo.StandardOutputEncoding,
                StandardErrorEncoding = modelo.StandardErrorEncoding
            };
            inicio.Environment.Clear();
            var ambiente = AmbienteDoSandbox.Montar(perfil, request.EnvironmentVariables, comRede, gits.Length > 0, nuget is not null,
                ferramentasDoProjeto?.Ambiente);
            if (pedido.PostgreSqlDeTeste is { } teste)
                ambiente["DANTE_TEST_POSTGRES"] = $"Host={AmbienteDoSandbox.DiretorioDoPostgreSql};Username={teste.Usuario};" +
                    $"Password={teste.Senha};Database={teste.Banco}";
            foreach (var (nome, valor) in ambiente) inicio.Environment[nome] = valor;
            foreach (var argumento in MontagemDoBubblewrap.Argumentos(plano, request.Arguments)) inicio.ArgumentList.Add(argumento);

            logger?.LogInformation(
                "Sandbox de SO {Unidade}: provider {Provider}, modo {Modo}, {Raizes} raiz(es), {Montagens} montagem(ns) de projeto, rede {Rede}, ferramentas {Ferramentas}, credencial vence {Vencimento:u}",
                estado.Unidade, request.Agent, pedido.Modo, raizes.Length, montagensDoProjeto.Count,
                comRede ? string.Join(",", perfil.Egress) : "nenhuma",
                ferramentas.Count == 0 ? "nenhuma" : string.Join(",", ferramentas.Select(canal => canal.Nome)), vencimento);
            var contido = await ContencaoSystemd.IniciarAsync(inicio, cancellationToken, identificador: estado.Id,
                propriedades: perfil.Limites.PropriedadesDoScope());
            var resultado = contido with { Contencao = new ContencaoDoSandbox(contido.Contencao, estado, proxy, ponte) };
            transferido = true;
            return resultado;
        }
        catch (Exception falha) when (!transferido)
        {
            // A contenção já confirmou o scope vazio (ou nunca o criou) antes de chegar aqui.
            if (proxy is not null) await proxy.DisposeAsync();
            if (ponte is not null) await ponte.DisposeAsync();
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
    // 0. os estados sem dono são fotografados antes da listagem dos scopes (EstadoDoSandbox.CandidatosAOrfao);
    // 1. scope carregado cujo estado não tem dono vivo na fotografia é parado pelo nome exato
    //    dante-agent-<id>.scope (systemctl stop mata o grupo inteiro);
    // 2. o estado da fotografia é removido sem seguir links só quando o scope não está mais carregado (listagem nova).
    // Listagem ilegível adia tudo (nada é parado sem comparar com o gerenciador); falha ao parar mantém o estado para
    // a próxima passada. Scope sem estado não é tocado aqui (pode não ser do sandbox): a recuperação do ledger
    // (AD-67) para os registrados de um boot anterior.
    internal async Task<IReadOnlyList<string>> LimparOrfaosAsync(CancellationToken cancellationToken) =>
        (await RecuperarAsync(cancellationToken)).EstadosRemovidos;

    public async Task<RelatorioDeOrfaosDoSandbox> RecuperarAsync(CancellationToken cancellationToken = default)
    {
        // Primeiro a fotografia dos sem dono, depois a listagem: tudo o que é parado ou removido já estava sem dono antes
        // da listagem que o confere. Sessão lançada depois da fotografia não entra nela, mesmo que caia antes da limpeza.
        IReadOnlyList<string> semDono;
        IReadOnlySet<string> removiveis;
        try { (semDono, removiveis) = EstadoDoSandbox.CandidatosAOrfao(opcoes.RaizDoEstado, esperaDaVarredura); }
        catch (VarreduraOcupadaException)
        {
            logger?.LogWarning("Limpeza de estados de sandbox adiada: outra varredura em curso.");
            return new RelatorioDeOrfaosDoSandbox([], [], [], ListagemIndisponivel: false);
        }
        IReadOnlyCollection<string> carregados;
        try { carregados = await scopesCarregados(cancellationToken); }
        catch (Exception exception) when (exception is IOException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            logger?.LogWarning("Limpeza de estados de sandbox adiada: scopes do systemd ilegíveis.");
            return new RelatorioDeOrfaosDoSandbox([], [], [], ListagemIndisponivel: true);
        }
        List<string> parados = [], falhas = [];
        foreach (var unidade in semDono.Select(id => "dante-agent-" + id + ".scope").Where(carregados.Contains))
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
        IReadOnlyList<string> removidos;
        try { (removidos, _) = EstadoDoSandbox.LimparOrfaos(opcoes.RaizDoEstado, unidade => carregados.Contains(unidade), esperaDaVarredura, removiveis); }
        catch (VarreduraOcupadaException)
        {
            logger?.LogWarning("Remoção de estados de sandbox órfãos adiada: outra varredura em curso.");
            return new RelatorioDeOrfaosDoSandbox(parados, falhas, [], ListagemIndisponivel: false);
        }
        if (removidos.Count > 0) logger?.LogWarning("Estados de sandbox órfãos removidos: {Quantidade}.", removidos.Count);
        return new RelatorioDeOrfaosDoSandbox(parados, falhas, removidos, ListagemIndisponivel: false);
    }

    // Nenhuma montagem dinâmica do host (raízes de repositório, Git comum, socket do banco, cache, bases de projeto e binds
    // das ferramentas) se sobrepõe à raiz das áreas de trabalho, nos dois sentidos (#414, AD-107): uma raiz que contenha a
    // das áreas exporia, gravável, as áreas, os estados e as travas de todas as execuções; uma dentro dela, a área de outra
    // execução sem a ocupação. Compara o caminho pedido e o real de cada lado. Raiz ilegível também recusa.
    // Arquivo do executável que o bwrap monta: o caminho efetivo, com os links de todos os componentes seguidos (o link
    // ~/.local/bin/claude para a versão instalada, ou um diretório ancestral que é link), e então conferido sem link em
    // nenhum componente. Monta-se esse arquivo final, nunca o caminho resolvido pelo PATH; ele nunca fica na raiz das
    // áreas de trabalho (nem na raiz real dela), senão a sessão executaria um arquivo da área de outra execução.
    private string ExecutavelReal(string executavel)
    {
        var completo = Path.GetFullPath(executavel);
        var real = CaminhosDoSandbox.CaminhoResolvido(completo);
        if (real is null || !File.Exists(real))
            throw new AgentProcessStartException("Executável do agente inexistente para o sandbox.");
        CaminhosDoSandbox.SemLinks(real, "Executável do agente");
        if (new FileInfo(real).LinkTarget is not null)
            throw new AgentProcessStartException("Executável do agente inexistente para o sandbox.");
        if (opcoes.AreasDeTrabalho is { } areas)
        {
            var raizes = new[] { areas.Raiz, CaminhosDoSandbox.CaminhoResolvido(areas.Raiz) }.OfType<string>();
            if (new[] { completo, real }.Any(caminho => AreasDeTrabalhoDasExecucoes.Sobreposto(caminho, raizes) is not null))
                throw new AgentProcessStartException("Executável do agente dentro da raiz das áreas de trabalho; sessão recusada.");
        }
        return real;
    }

    private void ConferirForaDasAreas(IEnumerable<string> montagens)
    {
        if (opcoes.AreasDeTrabalho is not { } areas) return;
        var raizes = new[] { areas.Raiz, CaminhosDoSandbox.CaminhoResolvido(areas.Raiz) }.OfType<string>().ToArray();
        foreach (var montagem in montagens.Where(caminho => !string.IsNullOrWhiteSpace(caminho)))
            foreach (var caminho in new[] { montagem, CaminhosDoSandbox.CaminhoResolvido(montagem) }.OfType<string>())
                if (AreasDeTrabalhoDasExecucoes.Sobreposto(caminho, raizes) is not null)
                    throw new AgentProcessStartException(
                        $"O caminho {montagem} da sessão se sobrepõe à raiz das áreas de trabalho; sessão recusada.");
    }

    // Área e entradas de uma escrita isolada (#414, AD-107), as da ocupação: diretórios reais, sem link, no formato
    // <raiz>/<id>/area sob a raiz configurada das áreas, distintos entre si. A raiz real não pode ficar sob o sistema do
    // host que o bwrap monta (nem contê-lo), a home nem o estado do sandbox (OpcoesDasAreasDeTrabalho.Validar).
    private (string Area, string[] Entradas) ConferirArea(AreaDeTrabalhoDoSandbox pedida)
    {
        var ocupacao = OcupacaoDe(pedida);
        var raiz = ocupacao.Raiz;
        var raizReal = CaminhosDoSandbox.CaminhoResolvido(raiz)
            ?? throw new AgentProcessStartException("Raiz das áreas de trabalho ilegível; sessão recusada.");
        var sistema = MontagemDoBubblewrap.SistemaDoHost
            .SelectMany(caminho => new[] { caminho, CaminhosDoSandbox.CaminhoResolvido(caminho) }).OfType<string>();
        if (AreasDeTrabalhoDasExecucoes.Sobreposto(raiz, sistema) is not null ||
            AreasDeTrabalhoDasExecucoes.Sobreposto(raizReal, sistema) is not null)
            throw new AgentProcessStartException("A raiz das áreas de trabalho fica sob o sistema do host visível no sandbox; sessão recusada.");
        string Real(string caminho, string papel)
        {
            var real = CaminhosDoSandbox.DiretorioReal(caminho, papel);
            if (!AreasDeTrabalhoDasExecucoes.CaminhoDeArea(raiz, real))
                throw new AgentProcessStartException($"{papel} fora da raiz das áreas de trabalho; sessão recusada.");
            return real;
        }
        var area = Real(ocupacao.Area.Caminho, "Área de trabalho");
        var entradas = ocupacao.Area.Entradas.Select(entrada => Real(entrada, "Entrada da área de trabalho")).ToArray();
        if (entradas.Contains(area, StringComparer.Ordinal) || entradas.Distinct(StringComparer.Ordinal).Count() != entradas.Length)
            throw new AgentProcessStartException("Entradas da área de trabalho repetidas ou iguais à própria área; sessão recusada.");
        return (area, entradas);
    }

    // Exclusividade depois de uma queda do Worker (#414, AD-107). As travas da área e das entradas morrem com o Worker, mas
    // o scope de uma sessão pode sobreviver a ele: a confirmação do dono libera a área no disco, nunca o processo antigo.
    // Por isso, depois da passada de órfãos, todo estado que continua sem dono é de um scope que não se comprovou parado
    // (parada que falhou, scope ainda carregado, listagem do systemd indisponível ou estado não removido). Se ele monta a
    // área pedida (como área ou como entrada) ou tem como área uma das entradas pedidas, a sessão é recusada antes de
    // qualquer estado, até uma passada comprovar a parada. Registro ausente ou ilegível conta como conflito. Duas leituras
    // da mesma entrada não conflitam.
    private void ConferirSemOrfaoNaArea(string area, IReadOnlyList<string> entradas)
    {
        // Sondagem e leitura dos registros sob a trava da varredura: uma passada de órfãos concorrente (que segura a trava de
        // cada sessão enquanto confere o scope) não faz um órfão parecer vivo. Sem a trava da varredura, recusa.
        IReadOnlyList<(string Id, (string? Area, IReadOnlyList<string> Entradas)? Montagens)> semDono;
        try { semDono = EstadoDoSandbox.MontagensSemDono(opcoes.RaizDoEstado, esperaDaVarredura); }
        catch (Exception falha) when (falha is IOException or UnauthorizedAccessException)
        {
            throw new AgentProcessStartException(
                "Estados do sandbox ilegíveis: não há como comprovar que nenhuma sessão anterior usa a área; sessão recusada.", falha);
        }
        foreach (var (id, montagens) in semDono)
        {
            var conflito = montagens is not { } registradas ||
                           registradas.Area is { } outra && (outra == area || entradas.Contains(outra, StringComparer.Ordinal)) ||
                           registradas.Entradas.Contains(area, StringComparer.Ordinal);
            if (!conflito) continue;
            logger?.LogWarning("Escrita isolada recusada: a sessão sem dono {Unidade} pode ainda usar a área de trabalho.",
                "dante-agent-" + id + ".scope");
            throw new AgentProcessStartException(
                "Uma sessão anterior do sandbox, sem dono e não comprovadamente parada, pode ainda usar a área de trabalho ou " +
                "uma entrada; sessão recusada até a parada ser comprovada.");
        }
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

// A contenção da AD-63 mais a desmontagem do sandbox. O proxy e a ponte de ferramentas caem primeiro (o agente perde a
// saída de rede e as ferramentas no mesmo instante; o repassador termina ao perder o socket); o estado só é removido
// depois de o scope estar confirmadamente vazio. Se a confirmação falha, o estado fica (nenhum processo pode estar usando
// um HOME apagado por engano) e a limpeza de órfãos o remove depois.
[System.Runtime.Versioning.SupportedOSPlatform("linux")]
internal sealed class ContencaoDoSandbox(IContencaoDeAgente interna, EstadoDoSandbox estado, ProxyDeEgress? proxy,
    PonteDeFerramentas? ponte = null) : IContencaoDeAgente
{
    private int desmontado;

    public string? Unidade => interna.Unidade;

    public async Task EncerrarEConfirmarVaziaAsync(CancellationToken cancellationToken)
    {
        if (proxy is not null) await proxy.DisposeAsync();
        if (ponte is not null) await ponte.DisposeAsync();
        await interna.EncerrarEConfirmarVaziaAsync(cancellationToken);
        if (Interlocked.Exchange(ref desmontado, 1) == 0) estado.Remover();
    }

    public void Dispose()
    {
        proxy?.DisposeAsync().AsTask().GetAwaiter().GetResult();
        ponte?.DisposeAsync().AsTask().GetAwaiter().GetResult();
        interna.Dispose();
        estado.Dispose();
    }
}
