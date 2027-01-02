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
    private readonly IniciarContido iniciarContido;

    // A contenção da AD-63 que recebe o bwrap montado; substituível só nos testes, para conferir o que sai do lançador sem systemd.
    internal delegate Task<ProcessoContido> IniciarContido(ProcessStartInfo inicio, string identificador, IReadOnlyList<string> propriedades,
        EntregaPorDescritor? entrega, CancellationToken cancellationToken);

    public SandboxDeSo(OpcoesSandboxDeSo opcoes, IAgentExecutableResolver resolvedor, TimeProvider? relogio = null,
        ILogger<SandboxDeSo>? logger = null)
        : this(opcoes, resolvedor, relogio, logger, null)
    {
    }

    internal SandboxDeSo(OpcoesSandboxDeSo opcoes, IAgentExecutableResolver resolvedor, TimeProvider? relogio, ILogger? logger,
        Func<CancellationToken, Task<IReadOnlyCollection<string>>>? scopesCarregados,
        Func<string, CancellationToken, Task>? pararScope = null, RenovacaoDoLoginDoClaude? renovacao = null,
        IniciarContido? iniciarContido = null)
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
        this.iniciarContido = iniciarContido ?? ((inicio, identificador, propriedades, entrega, token) =>
            ContencaoSystemd.IniciarAsync(inicio, token, identificador: identificador, propriedades: propriedades, entrega: entrega));
    }

    // Há perfil configurado para o provider. Não garante que o host tenha bwrap e systemd: isso é conferido a cada
    // lançamento, e a falta recusa a sessão.
    public bool Suporta(AgentKind agente) => opcoes.Provedores.ContainsKey(agente);

    // Trecho do prompt do implementador com as ferramentas de build do projeto (#463, AD-146); nulo sem seção para o alias.
    public string? InstrucoesDoProjeto(string? alias) => opcoes.FerramentasDe(alias)?.Instrucoes();

    // Antecedência do aviso de vencimento do token de longa duração no painel (#512, AD-169).
    internal static readonly TimeSpan AvisoDeVencimento = TimeSpan.FromDays(15);

    // Última recusa da referência registrada no log: cada mudança é registrada uma vez, não a cada admissão.
    private string? recusaDaReferencia;

    // Credencial do host conferida antes de um passo (#369, AD-96), pela mesma regra do lançamento, que confere de novo.
    // Com a referência do token de longa duração configurada (#512, AD-169), ela é conferida antes: recusada ou vencendo antes da
    // sessão, a conta espera e relê, sem renovar o login. Válida, vale a conferência de sempre do access token (o token de longa
    // duração vai só à sessão de escrita, por descritor (#513, AD-170); a revisão e a leitura do Claude continuam com o access token).
    public CredencialInsuficiente? Conferir(AgentKind agente)
    {
        if (!opcoes.Provedores.TryGetValue(agente, out var perfil) ||
            perfil.Credencial != TipoDeCredencialDoProvedor.ClaudeOAuthSemRenovacao) return null;
        if (perfil.ReferenciaDoTokenDeLongaDuracao is { } referencia)
        {
            var agora = relogio.GetUtcNow();
            var minima = perfil.Limites.PrazoMaximo + perfil.MargemDaCredencial;
            CredencialInsuficiente? recusa = null;
            if (ReferenciaDoTokenDeLongaDuracao.Ler(referencia, out var token) is { } motivo)
                recusa = new CredencialInsuficiente($"referência do token de longa duração recusada: {motivo}", null, RenovavelNoHost: false);
            else if (token!.VenceEm - agora < minima)
                recusa = new CredencialInsuficiente(
                    $"o token de longa duração vence em {token.VenceEm:u}, antes dos {minima.TotalMinutes:F0} min que a sessão exige; " +
                    "gere outro token e atualize a referência", token.VenceEm, RenovavelNoHost: false);
            RegistrarReferencia(agente, recusa?.Motivo);
            if (recusa is not null) return recusa;
        }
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

    // Só o vencimento do arquivo do host, nunca o token (#511, AD-168): muda a cada renovação ou novo login.
    public DateTimeOffset? VencimentoAtual(AgentKind agente)
    {
        if (!opcoes.Provedores.TryGetValue(agente, out var perfil) ||
            perfil.Credencial != TipoDeCredencialDoProvedor.ClaudeOAuthSemRenovacao) return null;
        try
        {
            return CredencialMinima.DoClaude(perfil.OrigemDaCredencial!, DateTimeOffset.MinValue, TimeSpan.Zero).Vencimento;
        }
        catch (CredencialDoSandboxInsuficienteException)
        {
            return null;
        }
    }

    // Marca do login do host (#511, AD-168), nunca o conteúdo: o vencimento da credencial do Claude; o instante da última gravação e o
    // tamanho do arquivo de login do Codex ($CODEX_HOME/auth.json, ou ~/.codex/auth.json do host), que `codex login` e a renovação
    // regravam. Só lê metadados do arquivo: nenhum token é aberto aqui, e o sandbox não muda.
    public string? MarcaDoLogin(AgentKind agente)
    {
        if (agente == AgentKind.Codex)
            return MarcaDoArquivo(ArquivoDoLoginDoCodex(opcoes.HomeDoHost, Environment.GetEnvironmentVariable("CODEX_HOME")));
        return VencimentoAtual(agente) is { } vence
            ? vence.UtcTicks.ToString(System.Globalization.CultureInfo.InvariantCulture) : null;
    }

    internal static string ArquivoDoLoginDoCodex(string homeDoHost, string? codexHome) =>
        Path.Combine(codexHome is { Length: > 0 } ? codexHome : Path.Combine(homeDoHost, ".codex"), "auth.json");

    internal static string? MarcaDoArquivo(string caminho)
    {
        try
        {
            var arquivo = new FileInfo(caminho);
            return arquivo.Exists
                ? string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{arquivo.LastWriteTimeUtc.Ticks}:{arquivo.Length}")
                : null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    // Painel (#512, AD-169): a referência recusada ou o token de longa duração a 15 dias ou menos do vencimento. Sem referência, nulo.
    public string? Aviso(AgentKind agente)
    {
        if (!opcoes.Provedores.TryGetValue(agente, out var perfil) || perfil.ReferenciaDoTokenDeLongaDuracao is not { } referencia)
            return null;
        if (ReferenciaDoTokenDeLongaDuracao.Ler(referencia, out var token) is { } motivo)
            return $"referência do token de longa duração recusada: {motivo}";
        var falta = token!.VenceEm - relogio.GetUtcNow();
        if (falta <= TimeSpan.Zero) return $"token de longa duração vencido em {token.VenceEm:yyyy-MM-dd}";
        if (falta > AvisoDeVencimento) return null;
        var dias = (int)Math.Ceiling(falta.TotalDays);
        return $"token de longa duração vence em {dias} dia{(dias == 1 ? "" : "s")} ({token.VenceEm:yyyy-MM-dd})";
    }

    // Diagnóstico da referência no log, só quando muda: a recusa com o motivo seguro e a volta depois de corrigida.
    private void RegistrarReferencia(AgentKind agente, string? motivo)
    {
        var anterior = Interlocked.Exchange(ref recusaDaReferencia, motivo);
        if (anterior == motivo) return;
        if (motivo is not null)
            logger?.LogWarning("Sessões de escrita do {Provider} aguardam: {Motivo}. A referência é relida em instantes.", agente, motivo);
        else if (anterior is not null)
            logger?.LogInformation("Referência do token de longa duração do {Provider} voltou a valer.", agente);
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

    internal async Task<ProcessoContido> IniciarAsync(AgentProcessRequest request, ProcessStartInfo modelo,
        CancellationToken cancellationToken)
    {
        var pedido = request.Sandbox ?? throw new ArgumentException("Pedido sem sandbox.", nameof(request));
        if (!Enum.IsDefined(pedido.Modo)) throw new AgentProcessStartException("Modo do sandbox inválido.");
        var isolada = pedido.Modo == ModoDoSandbox.LeituraIsolada;
        // Só a leitura isolada roda sem repositório (#401): nas demais, o General Mode continua recusado.
        if (request.IsGeneral && !isolada) throw new AgentProcessStartException("O General Mode não roda no sandbox de repositório.");
        var ferramentas = pedido.Ferramentas ?? [];
        // Ferramentas do D.A.N.T.E. só entram na leitura isolada (#401, AD-105) e na revisão (Leitura, #518, AD-173), que aceita
        // uma só, a que registra o veredito; nunca na escrita.
        if (ferramentas.Count > 0 && !isolada &&
            (pedido.Modo != ModoDoSandbox.Leitura || ferramentas is not [{ Nome: PedidoDeSandboxDeSo.FerramentaDaRevisao }]))
            throw new AgentProcessStartException("Ferramentas do D.A.N.T.E. no sandbox só na leitura isolada ou, na revisão, o " +
                $"{PedidoDeSandboxDeSo.FerramentaDaRevisao} sozinho; sessão recusada.");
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
            {
                MontagemDoServidorDeFerramenta.Conferir(canal.Servidor, opcoes.HomeDoHost, opcoes.RaizDoEstado);
                ConferirAlcance(perfil, MontagemDoServidorDeFerramenta.Argumentos(canal.Servidor));
            }
        }

        var executavel = resolvedor.Resolve(request.Agent)
            ?? throw new AgentProcessStartException($"{request.Agent} executable is unavailable. Install it and add its native binary to PATH.");
        var real = Path.GetFullPath(executavel);
        var info = new FileInfo(real);
        // O link ~/.local/bin/claude aponta para a versão instalada: monta-se o arquivo final, nunca o link.
        if (info.LinkTarget is not null) real = info.ResolveLinkTarget(returnFinalTarget: true)?.FullName ?? real;
        if (!File.Exists(real) || new FileInfo(real).LinkTarget is not null)
            throw new AgentProcessStartException("Executável do agente inexistente para o sandbox.");

        string trabalho;
        string[] adicionais, raizes, gits;
        string? nuget = null, postgreSql = null;
        var ferramentasDoProjeto = opcoes.FerramentasDe(pedido.Projeto);
        IReadOnlyList<MontagemDoProjeto> montagensDoProjeto = [];
        if (isolada)
        {
            // O diretório de trabalho do pedido não é montado: o agente trabalha no diretório vazio da própria sessão.
            trabalho = AmbienteDoSandbox.DiretorioIsolado;
            adicionais = raizes = gits = [];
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
        }

        // Token de longa duração só na escrita (#513, AD-170): preparado do zero a cada sessão, antes de qualquer estado, e entregue
        // por descritor ao bwrap, que o copia num tmpfs deste namespace. Nenhuma cópia no estado, no host nem em montagem
        // compartilhada, e nenhum outro perfil (leitura, revisão, leitura isolada, Codex) recebe o descritor. Falha vira
        // PreparoDaCredencialDoSandboxException, sem abrir sessão e sem cair no access token do host.
        using var entrega = pedido.Modo == ModoDoSandbox.Escrita && perfil.ReferenciaDoTokenDeLongaDuracao is { } referencia
            ? PrepararEntrega(perfil, referencia) : null;
        await LimparOrfaosAsync(cancellationToken);
        var estado = EstadoDoSandbox.Criar(opcoes.RaizDoEstado, geteuid(), getegid());
        ProxyDeEgress? proxy = null;
        PonteDeFerramentas? ponte = null;
        var transferido = false;
        try
        {
            var vencimento = entrega is not null ? entrega.VenceEm : CredencialMinima.Gravar(perfil, estado.Home, relogio.GetUtcNow());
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
                // Cada processo servidor nasce numa conexão, depois da abertura: a referência é conferida de novo a cada um.
                ponte = PonteDeFerramentas.Iniciar(estado.Ferramentas, ferramentas, servidor =>
                {
                    var inicioDoServidor = MontagemDoServidorDeFerramenta.Inicio(bubblewrap, servidor);
                    ConferirAlcance(perfil, inicioDoServidor.ArgumentList);
                    return inicioDoServidor;
                }, logger);
                FerramentasDaUltimaSessao = ponte;
            }
            var plano = new PlanoDoSandbox(real, perfil.NomeDoExecutavel, pedido.Modo, trabalho, adicionais, gits, estado.Caminho,
                comRede, nuget, postgreSql, ponte is not null, montagensDoProjeto, entrega is not null);
            var inicio = new ProcessStartInfo(opcoes.Bubblewrap)
            {
                UseShellExecute = false, WorkingDirectory = isolada ? estado.Trabalho : trabalho, CreateNoWindow = true,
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
            // Sobre as montagens efetivas deste lançamento, imediatamente antes dele (#513, AD-170): nenhuma alcança a referência.
            ConferirAlcance(perfil, inicio.ArgumentList);

            logger?.LogInformation(
                "Sandbox de SO {Unidade}: provider {Provider}, modo {Modo}, {Raizes} raiz(es), {Montagens} montagem(ns) de projeto, rede {Rede}, ferramentas {Ferramentas}, credencial vence {Vencimento:u}",
                estado.Unidade, request.Agent, pedido.Modo, raizes.Length, montagensDoProjeto.Count,
                comRede ? string.Join(",", perfil.Egress) : "nenhuma",
                ferramentas.Count == 0 ? "nenhuma" : string.Join(",", ferramentas.Select(canal => canal.Nome)), vencimento);
            var contido = await iniciarContido(inicio, estado.Id, perfil.Limites.PropriedadesDoScope(), entrega?.Descritor,
                cancellationToken);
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
            if (falha is OperationCanceledException or AgentProcessStartException or PreparoDaCredencialDoSandboxException) throw;
            // O bootstrap não abriu o descritor da credencial (#513, AD-170): o scope já foi confirmado vazio e o estado removido; a
            // conta espera e a próxima tentativa prepara tudo de novo. Só esta saída do bootstrap vira espera.
            if (falha is EntregaPorDescritorNaoAbertaException)
                throw new PreparoDaCredencialDoSandboxException("o descritor da credencial não chegou ao bootstrap da sessão");
            if (falha is CredencialDoSandboxInsuficienteException) throw new AgentProcessStartException(falha.Message, falha);
            throw new AgentProcessStartException("Não foi possível montar o sandbox de SO; sessão recusada.", falha);
        }
    }

    // Referências do token de longa duração de todos os perfis (#513, AD-170): nenhuma sessão, de nenhum provider, as alcança.
    private IEnumerable<string> Referencias => opcoes.Provedores.Values.Select(p => p.ReferenciaDoTokenDeLongaDuracao).OfType<string>();

    // Referência alcançável pelas montagens: na sessão do perfil que a usa, vira espera da conta com o motivo (a configuração do host
    // é corrigida e a releitura volta sozinha); em outro perfil, recusa a sessão. Nos dois casos nada é lançado.
    private void ConferirAlcance(PerfilDeSandboxDoProvedor perfil, IEnumerable<string> argumentos)
    {
        if (AlcanceDaReferencia.Conferir(Referencias, argumentos.ToArray()) is not { } motivo) return;
        if (perfil.ReferenciaDoTokenDeLongaDuracao is not null) throw new PreparoDaCredencialDoSandboxException(motivo);
        throw new AgentProcessStartException(motivo + "; sessão recusada.");
    }

    // Lê a referência de novo (a admissão a conferiu, mas ela pode ter mudado), confere a validade para o prazo da sessão e põe a
    // credencial mínima num pipe deste lançamento. Só o motivo seguro sai daqui; o texto do token fica no pipe e nesta pilha.
    private CredencialPorDescritor PrepararEntrega(PerfilDeSandboxDoProvedor perfil, string referencia)
    {
        if (ReferenciaDoTokenDeLongaDuracao.Ler(referencia, out var token) is { } motivo)
            throw new PreparoDaCredencialDoSandboxException($"referência do token de longa duração recusada: {motivo}");
        var minima = perfil.Limites.PrazoMaximo + perfil.MargemDaCredencial;
        if (token!.VenceEm - relogio.GetUtcNow() < minima)
            throw new PreparoDaCredencialDoSandboxException(
                $"o token de longa duração vence em {token.VenceEm:u}, antes dos {minima.TotalMinutes:F0} min que a sessão exige");
        var conteudo = CredencialMinima.DoTokenDeLongaDuracao(token);
        try
        {
            return new CredencialPorDescritor(EntregaPorDescritor.Criar(conteudo), token.VenceEm);
        }
        catch (AgentProcessStartException exception)
        {
            throw new PreparoDaCredencialDoSandboxException(exception.Message);
        }
        finally
        {
            Array.Clear(conteudo);
        }
    }

    private sealed class CredencialPorDescritor(EntregaPorDescritor descritor, DateTimeOffset venceEm) : IDisposable
    {
        internal EntregaPorDescritor Descritor { get; } = descritor;
        internal DateTimeOffset VenceEm { get; } = venceEm;
        public void Dispose() => Descritor.Dispose();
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
