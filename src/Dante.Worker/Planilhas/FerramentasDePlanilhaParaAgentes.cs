using System.Collections.Concurrent;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Dante.Application.Planilhas;
using Dante.Worker.Sessions;

namespace Dante.Worker.Planilhas;

// Oferece o servidor MCP de planilhas às sessões quando há conta conectada no início da sessão (#224). O servidor é
// este mesmo executável em modo --mcp-planilhas; recebe só caminhos e a origem (usuário/agente) para a auditoria —
// a credencial cifrada é lida do disco pelo próprio processo, nunca passada pela linha de comando.
public sealed class FerramentasDePlanilhaParaAgentes(
    IServiceScopeFactory scopes,
    IConfiguration configuration,
    ILogger<FerramentasDePlanilhaParaAgentes> logger,
    (string Command, IReadOnlyList<string> Prefix)? comando = null) : IProvedorDeFerramentas, IDisposable
{
    private sealed class Canal(NamedPipeServerStream pipe)
    {
        public NamedPipeServerStream Pipe { get; } = pipe;
        public CancellationTokenSource Cancelamento { get; } = new();
    }

    private readonly ConcurrentDictionary<string, Canal> canais = new();
    private bool descartado;

    // Sessão em leitura isolada (#401, AD-105): além do servidor comum, um canal exclusivo da sessão (pipe aleatório, só
    // do mesmo usuário, uma conexão) por onde o processo servidor confinado manda só tools/call. A credencial cifrada, o
    // cadastro e a rede do Google ficam no Worker; a origem da auditoria é fixada aqui. As demais sessões não mudam.
    public async Task<IReadOnlyList<AgentToolServer>> ForSessionAsync(string sessionId, SessionStartRequest request,
        CancellationToken cancellationToken = default)
    {
        // Execução automática (#430, AD-130): só pelo canal da sessão isolada, e só com o caso de uso das execuções respondendo para a
        // execução do escopo. Fora disso, nenhuma planilha: sem o servidor, a leitura isolada que o concede é recusada (AD-105).
        var execucao = request.RegisteredAgent?.PlanilhasDaExecucao;
        if (execucao is not null && (request.RegisteredAgent!.LeituraIsolada != true || !await ExecucaoDisponivelAsync(execucao, cancellationToken)))
            return [];
        var servidores = await ForAsync(request.OwnerUserId, request.Agent, cancellationToken);
        if (servidores.Count == 0 || request.RegisteredAgent?.LeituraIsolada != true) return servidores;
        if (descartado) return [];
        var nome = ServidorMcpDePlanilhas.PrefixoDoPipe + Guid.NewGuid().ToString("N");
        var pipe = new NamedPipeServerStream(nome, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly, 4096, 4096);
        var canal = new Canal(pipe);
        if (!canais.TryAdd(sessionId, canal))
        {
            pipe.Dispose();
            canal.Cancelamento.Dispose();
            return [];
        }
        var agente = request.Agent.ToString().ToLowerInvariant();
        _ = AtenderAsync(canal, new OrigemDaSolicitacao("mcp", $"telegram:{request.OwnerUserId}", agente), execucao);
        string[] argumentos = execucao is null
            ? [ServidorMcpDePlanilhas.Argumento, "--pipe", nome]
            : [ServidorMcpDePlanilhas.Argumento, "--pipe", nome, ServidorMcpDePlanilhas.ArgumentoDaExecucao];
        // Na execução automática, o pedido de escrita roda sem aprovação da CLI (também em plan): ele não escreve, só pede ao gateway,
        // que é quem decide pelo dono.
        return servidores.Select(servidor => servidor with
        {
            PreAuthorizedTools = execucao is null ? servidor.PreAuthorizedTools : [ServidorMcpDePlanilhas.EscritaPorPedido],
            Confinado = ServidorConfinadoDoWorker.Para(comando, argumentos, [nome])
        }).ToArray();
    }

    // Sem banco, sem orquestração ou com a execução fora de uma demanda de projeto ativo, a execução não recebe planilhas.
    private async Task<bool> ExecucaoDisponivelAsync(Dante.Application.Planilhas.EscopoDePlanilhasDaExecucao execucao,
        CancellationToken cancellationToken)
    {
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            return scope.ServiceProvider.GetService<IPlanilhasDaExecucaoAppService>() is { } planilhas &&
                   await planilhas.ConferirAsync(execucao, cancellationToken) is null;
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger.LogWarning("Planilhas indisponíveis para a execução automática ({ErrorType}).", exception.GetType().Name);
            return false;
        }
    }

    public void EndSession(string sessionId)
    {
        if (!canais.TryRemove(sessionId, out var canal)) return;
        canal.Cancelamento.Cancel();
        canal.Pipe.Dispose();
    }

    public void Dispose()
    {
        descartado = true;
        foreach (var sessao in canais.Keys.ToArray()) EndSession(sessao);
    }

    // Lado do Worker do canal: cada linha é {nome, argumentos}; a resposta é o resultado MCP da ferramenta, executada com a
    // origem do canal. Linha acima do limite é descartada sem acumular e respondida com erro.
    private async Task AtenderAsync(Canal canal, OrigemDaSolicitacao origem, EscopoDePlanilhasDaExecucao? execucao = null)
    {
        var ct = canal.Cancelamento.Token;
        try
        {
            using (var conectar = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                conectar.CancelAfter(TimeSpan.FromMinutes(2));
                await canal.Pipe.WaitForConnectionAsync(conectar.Token);
            }
            using var leitor = new StreamReader(canal.Pipe, Encoding.UTF8, false, 4096, true);
            await using var escritor = new StreamWriter(canal.Pipe, new UTF8Encoding(false), 4096, true) { AutoFlush = true };
            var servidor = execucao is null ? new ServidorMcpDePlanilhas(scopes, origem) : new ServidorMcpDePlanilhas(scopes, origem, execucao);
            while (await Brain.ServidorMcpDoBrain.LerOuDescartarLinhaAsync(leitor, ServidorMcpDePlanilhas.MaximoDaChamada, ct) is { } lida)
            {
                JsonObject resultado;
                if (lida.Excedida) resultado = ServidorMcpDePlanilhas.Conteudo("Pedido acima do limite.", erro: true);
                else
                {
                    JsonObject? chamada;
                    try { chamada = JsonNode.Parse(lida.Texto!) as JsonObject; }
                    catch (JsonException) { chamada = null; }
                    try
                    {
                        resultado = chamada?["nome"] is JsonValue nomeDaFerramenta && nomeDaFerramenta.TryGetValue<string>(out var ferramenta)
                            ? await servidor.ChamarAsync(ferramenta, chamada["argumentos"] as JsonObject ?? [], ct)
                            : ServidorMcpDePlanilhas.Conteudo("Pedido inválido.", erro: true);
                    }
                    catch (Exception exception) when (exception is not OperationCanceledException)
                    {
                        // Uma falha inesperada responde só àquele pedido, como no servidor stdio.
                        resultado = ServidorMcpDePlanilhas.Conteudo($"Falha interna ({exception.GetType().Name}).", erro: true);
                    }
                }
                await escritor.WriteLineAsync(resultado.ToJsonString().AsMemory(), ct);
                if (lida.Abortada) return;
            }
        }
        catch (Exception exception) when (exception is OperationCanceledException or IOException or ObjectDisposedException)
        {
        }
        catch (Exception exception)
        {
            logger.LogWarning("Canal de planilhas da sessão isolada encerrado com falha ({ErrorType}).", exception.GetType().Name);
        }
    }

    public async Task<IReadOnlyList<AgentToolServer>> ForAsync(long ownerUserId, AgentKind agent,
        CancellationToken cancellationToken = default)
    {
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            var conexao = await scope.ServiceProvider.GetRequiredService<PlanilhasAppService>().ObterConexaoAsync(cancellationToken);
            if (!conexao.Conectada) return [];
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            // Planilhas indisponíveis nunca impedem a sessão de começar.
            logger.LogWarning("Ferramentas de planilha indisponíveis para a sessão ({ErrorType}).", exception.GetType().Name);
            return [];
        }

        var (command, prefix) = comando ?? ServidorConfinadoDoWorker.DoProcesso();
        var environment = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["HOME"] = Environment.GetEnvironmentVariable("HOME") ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)
        };
        foreach (var nome in new[] { "DOTNET_ROOT", "PATH" })
            if (Environment.GetEnvironmentVariable(nome) is { Length: > 0 } valor) environment[nome] = valor;
        foreach (var nome in new[] { "DANTE_GOOGLE_DIR", "DANTE_PLANILHAS_DIR" })
            if (configuration[nome] is { Length: > 0 } valor) environment[nome] = Path.GetFullPath(valor);
        return
        [
            new AgentToolServer(ServidorMcpDePlanilhas.Nome, command,
                [.. prefix, ServidorMcpDePlanilhas.Argumento, "--origem", $"telegram:{ownerUserId}", "--agente", agent.ToString().ToLowerInvariant()],
                environment, ServidorMcpDePlanilhas.FerramentasDeLeitura)
        ];
    }
}
