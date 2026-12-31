using System.Collections.Concurrent;
using System.IO.Pipes;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Dante.Worker.Sessions;
using Dante.Worker.Telegram;

namespace Dante.Worker.Brain;

public sealed class FerramentasDoBrainParaAgentes(TelegramBrain brain, OperacoesMcpDoBrain operacoes,
    RegistroDeOperacoesBrain registro, ILogger<FerramentasDoBrainParaAgentes> logger,
    (string Command, IReadOnlyList<string> Prefix)? comando = null, OperacoesDaMemoriaDoProjeto? memoria = null)
    : IProvedorDeFerramentas, IDisposable
{
    private sealed class Canal(CancellationTokenSource cancelamento, NamedPipeServerStream pipe)
    {
        public CancellationTokenSource Cancelamento { get; } = cancelamento;
        public NamedPipeServerStream Pipe { get; } = pipe;
        public Task? Execucao { get; set; }
    }
    private readonly ConcurrentDictionary<string, Canal> canais = [];
    private bool disposed;
    public Task<IReadOnlyList<AgentToolServer>> ForAsync(long ownerUserId, AgentKind agent, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<AgentToolServer>>([]); // Sem conversa autenticada, falha fechado.
    public async Task<IReadOnlyList<AgentToolServer>> ForSessionAsync(string sessionId, SessionStartRequest request, CancellationToken ct = default)
    {
        // Memória do projeto (#421): só sem conversa autenticada. Com conversa, o fluxo do Telegram segue como antes.
        if (!disposed && request.BrainConversation is null && request.RegisteredAgent?.Memoria is not null)
            return AbrirMemoria(sessionId, request);
        if (disposed || request.BrainConversation is not { } contexto || contexto.Usuario != request.OwnerUserId) return [];
        var mensagem = contexto.ParaMensagem();
        try
        {
            using var disponibilidade = CancellationTokenSource.CreateLinkedTokenSource(ct);
            disponibilidade.CancelAfter(TimeSpan.FromSeconds(5));
            var escopo = await brain.ResolverEscopoMcpAsync(mensagem, disponibilidade.Token);
            if (escopo is null) return [];
            registro.RegistrarSessao(sessionId, mensagem);
            var nome = "dante-brain-" + Guid.NewGuid().ToString("N");
            // Endpoint aleatório, local, same-user e exclusivo desta sessão. Sem token persistente/credenciais.
            var pipe = new NamedPipeServerStream(nome, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
                PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly, 4096, 4096);
            var canal = new Canal(new CancellationTokenSource(), pipe);
            if (!canais.TryAdd(sessionId, canal)) { pipe.Dispose(); canal.Cancelamento.Dispose(); return []; }
            canal.Execucao = AtenderAsync(canal, sessionId, request.Agent.ToString().ToLowerInvariant(), mensagem, escopo, registro.VersaoConversa(mensagem));
            var executavel = Environment.ProcessPath ?? throw new InvalidOperationException();
            string[] prefixo = Path.GetFileNameWithoutExtension(executavel).Equals("dotnet", StringComparison.OrdinalIgnoreCase)
                ? [Assembly.GetEntryAssembly()!.Location] : [];
            if (comando is { } customizado) { executavel = customizado.Command; prefixo = customizado.Prefix.ToArray(); }
            return [new(ServidorMcpDoBrain.Nome, executavel, [.. prefixo, ServidorMcpDoBrain.Argumento, "--pipe", nome],
                new Dictionary<string, string>(), ServidorMcpDoBrain.FerramentasDeLeitura)
            {
                // Leitura isolada (#401, AD-105): o mesmo processo stdio, num sandbox próprio, com o mesmo pipe desta sessão.
                Confinado = ServidorConfinadoDoWorker.Para(comando, [ServidorMcpDoBrain.Argumento, "--pipe", nome], [nome])
            }];
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            EndSession(sessionId);
            logger.LogWarning("Ferramentas Brain indisponíveis ({ErrorType}).", ex.GetType().Name);
            return [];
        }
    }
    // A versão congelada precisa conceder o Brain e a mesma memória do escopo, e o escopo é do mesmo agente e versão. A sessão
    // que não recebe ferramentas fora do sandbox (escrita e revisão confinadas) é filtrada depois, pelo Granted.
    internal static bool RecebeMemoria(SessionStartRequest request) =>
        request.RegisteredAgent is { Memoria: { } escopo } agente &&
        escopo.Concessao != Dante.Domain.Agentes.EscopoDeMemoria.Nenhuma && agente.Configuracao.Memoria == escopo.Concessao &&
        agente.Configuracao.PermiteFerramenta(Dante.Domain.Agentes.FerramentaDoDante.Brain) &&
        agente.Handle == escopo.Origem.Agente && agente.Versao.Numero == escopo.Origem.VersaoDoAgente &&
        escopo.Acesso is { PermitirConfidencial: false, PermitirSecreto: false, IdProjeto: not null };
    private IReadOnlyList<AgentToolServer> AbrirMemoria(string sessionId, SessionStartRequest request)
    {
        if (memoria is null || !RecebeMemoria(request)) return [];
        var escopo = request.RegisteredAgent!.Memoria!;
        try
        {
            var nome = "dante-brain-" + Guid.NewGuid().ToString("N");
            var pipe = new NamedPipeServerStream(nome, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
                PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly, 4096, 4096);
            var canal = new Canal(new CancellationTokenSource(), pipe);
            if (!canais.TryAdd(sessionId, canal)) { pipe.Dispose(); canal.Cancelamento.Dispose(); return []; }
            canal.Execucao = AtenderMemoriaAsync(canal, sessionId, escopo);
            var executavel = Environment.ProcessPath ?? throw new InvalidOperationException();
            string[] prefixo = Path.GetFileNameWithoutExtension(executavel).Equals("dotnet", StringComparison.OrdinalIgnoreCase)
                ? [Assembly.GetEntryAssembly()!.Location] : [];
            if (comando is { } customizado) { executavel = customizado.Command; prefixo = customizado.Prefix.ToArray(); }
            string[] argumentos = [ServidorMcpDoBrain.Argumento, "--pipe", nome, ServidorMcpDoBrain.ArgumentoDaMemoria,
                ServidorMcpDoBrain.ArgumentoDe(escopo.Concessao)];
            var concedidas = ServidorMcpDoBrain.FerramentasDaMemoria(escopo.Concessao);
            var leitura = concedidas.Where(ServidorMcpDoBrain.FerramentasDeLeitura.Contains).ToArray();
            // Demandas rodam em plan, sem pessoa para aprovar: com LeituraECaptura, criar e corrigir candidato pendente são as
            // únicas escritas pré-autorizadas (mundo fechado: o Worker confere de novo escopo, concessão e natureza). Com
            // Leitura não há nenhuma, e qualquer outra escrita continua recusada pelo modo da sessão.
            var preAutorizadas = concedidas.Except(leitura).ToArray();
            return [new(ServidorMcpDoBrain.Nome, executavel, [.. prefixo, .. argumentos], new Dictionary<string, string>(), leitura,
                preAutorizadas.Length > 0 ? preAutorizadas : null)
            {
                Confinado = ServidorConfinadoDoWorker.Para(comando, argumentos, [nome])
            }];
        }
        catch (Exception ex)
        {
            EndSession(sessionId);
            logger.LogWarning("Memória do projeto indisponível ({ErrorType}).", ex.GetType().Name);
            return [];
        }
    }
    private async Task AtenderMemoriaAsync(Canal canal, string sessao, Dante.Application.SegurancaDoBrain.MemoriaDaSessaoDto escopo)
    {
        var ct = canal.Cancelamento.Token;
        try
        {
            using var conectar = CancellationTokenSource.CreateLinkedTokenSource(ct); conectar.CancelAfter(TimeSpan.FromMinutes(2));
            await canal.Pipe.WaitForConnectionAsync(conectar.Token);
            using var leitor = new StreamReader(canal.Pipe, Encoding.UTF8, false, 4096, true);
            using var escritor = new StreamWriter(canal.Pipe, new UTF8Encoding(false), 4096, true) { AutoFlush = true };
            var chamadas = 0;
            while (await ServidorMcpDoBrain.LerOuDescartarLinhaAsync(leitor, ServidorMcpDoBrain.MaximoEntrada, ct) is { } lida)
            {
                JsonObject resposta; var encerrar = lida.Abortada;
                try
                {
                    if (++chamadas > 1000) throw new ErroDoBrainMcp(CategoriaDeErroMcp.Indisponivel, ErrosDoBrainMcp.DetalheLimiteDeChamadas);
                    using var prazo = CancellationTokenSource.CreateLinkedTokenSource(ct); prazo.CancelAfter(TimeSpan.FromSeconds(30));
                    if (lida.Excedida) throw ErroDoBrainMcp.Entrada(lida.Abortada ? ErrosDoBrainMcp.DetalheEntradaAbortada : ErrosDoBrainMcp.DetalheEntradaGrande);
                    using var documento = JsonDocument.Parse(lida.Texto!); var pedido = documento.RootElement;
                    var nome = pedido.GetProperty("nome").GetString()!; var argumentos = pedido.GetProperty("argumentos");
                    var resultado = await memoria!.ExecutarAsync(escopo, brain.Instancia, sessao, nome, argumentos, prazo.Token);
                    var texto = JsonSerializer.Serialize(resultado);
                    resposta = texto.Length > 45_000 ? ErrosDoBrainMcp.Resultado(CategoriaDeErroMcp.EntradaInvalida, ErrosDoBrainMcp.DetalheRespostaGrande)
                        : ServidorMcpDoBrain.Resultado(resultado);
                }
                catch (Exception ex) when (!ct.IsCancellationRequested)
                {
                    resposta = ErrosDoBrainMcp.Resultado(ex);
                    encerrar |= ErrosDoBrainMcp.Classificar(ex) == CategoriaDeErroMcp.EscopoMudou;
                    if (!encerrar && ErrosDoBrainMcp.Classificar(ex) == CategoriaDeErroMcp.Indisponivel)
                        logger.LogWarning("Operação da memória do projeto indisponível ({ErrorType}).", ex.GetType().Name);
                }
                var json = resposta.ToJsonString();
                if (json.Length > ServidorMcpDoBrain.MaximoResposta - 1000) json = ErrosDoBrainMcp.Resultado(CategoriaDeErroMcp.EntradaInvalida, ErrosDoBrainMcp.DetalheRespostaGrande).ToJsonString();
                await escritor.WriteLineAsync(json.AsMemory(), ct);
                if (encerrar) return;
            }
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException or ArgumentException) { }
        finally { EndSession(sessao); }
    }
    private async Task AtenderAsync(Canal canal, string sessao, string agente, TelegramMessage inicial, TelegramBrain.EscopoBrainDaSessao escopo, int geracao)
    {
        var ct = canal.Cancelamento.Token;
        try
        {
            // Se a CLI nunca conectar, o endpoint expira em vez de sobreviver sem consumidor.
            using var conectar = CancellationTokenSource.CreateLinkedTokenSource(ct); conectar.CancelAfter(TimeSpan.FromMinutes(2));
            await canal.Pipe.WaitForConnectionAsync(conectar.Token);
            using var leitor = new StreamReader(canal.Pipe, Encoding.UTF8, false, 4096, true);
            using var escritor = new StreamWriter(canal.Pipe, new UTF8Encoding(false), 4096, true) { AutoFlush = true };
            var chamadas = 0;
            while (await ServidorMcpDoBrain.LerOuDescartarLinhaAsync(leitor, ServidorMcpDoBrain.MaximoEntrada, ct) is { } lida)
            {
                // Descarte abortado encerra o canal qualquer que seja a resposta: a entrada perdeu o alinhamento de linhas.
                JsonObject resposta; var encerrar = lida.Abortada;
                try
                {
                    if (++chamadas > 1000) throw new ErroDoBrainMcp(CategoriaDeErroMcp.Indisponivel, ErrosDoBrainMcp.DetalheLimiteDeChamadas);
                    using var prazo = CancellationTokenSource.CreateLinkedTokenSource(ct); prazo.CancelAfter(TimeSpan.FromSeconds(30));
                    // Resolver de novo em cada operação: troca de espaço/projeto revoga a capacidade antiga.
                    var atual = await brain.ResolverEscopoMcpAsync(inicial, prazo.Token);
                    if (atual != escopo || !registro.ConversaPermitida(sessao, inicial) || registro.VersaoConversa(inicial) != geracao)
                        throw ErroDoBrainMcp.EscopoMudou();
                    // Pedido acima do limite: descartado sem acumular, conta no limite de chamadas e não derruba o canal (#251).
                    // Se o excedente não terminou dentro do descarte máximo/janela, responde e encerra o canal.
                    if (lida.Excedida) throw ErroDoBrainMcp.Entrada(lida.Abortada ? ErrosDoBrainMcp.DetalheEntradaAbortada : ErrosDoBrainMcp.DetalheEntradaGrande);
                    using var documento = JsonDocument.Parse(lida.Texto!); var pedido = documento.RootElement;
                    var nome = pedido.GetProperty("nome").GetString()!; var argumentos = pedido.GetProperty("argumentos");
                    TelegramMessage mensagemAtual;
                    try { mensagemAtual = registro.Atual(sessao); } catch (UnauthorizedAccessException) { throw ErroDoBrainMcp.EscopoMudou(); }
                    var resultado = await operacoes.ExecutarAsync(escopo, mensagemAtual, sessao, agente, nome, argumentos, prazo.Token);
                    var texto = JsonSerializer.Serialize(resultado);
                    if (texto.Length > 45_000) resposta = ErrosDoBrainMcp.Resultado(CategoriaDeErroMcp.EntradaInvalida, ErrosDoBrainMcp.DetalheRespostaGrande);
                    else resposta = ServidorMcpDoBrain.Resultado(resultado);
                }
                catch (Exception ex) when (!ct.IsCancellationRequested)
                {
                    // Código estável por categoria, sem mensagem da exceção (#251). escopo_mudou continua encerrando o canal.
                    resposta = ErrosDoBrainMcp.Resultado(ex);
                    encerrar |= ErrosDoBrainMcp.Classificar(ex) == CategoriaDeErroMcp.EscopoMudou;
                    if (!encerrar && ErrosDoBrainMcp.Classificar(ex) == CategoriaDeErroMcp.Indisponivel)
                        logger.LogWarning("Operação Brain MCP indisponível ({ErrorType}).", ex.GetType().Name);
                }
                var json = resposta.ToJsonString();
                if (json.Length > ServidorMcpDoBrain.MaximoResposta - 1000) json = ErrosDoBrainMcp.Resultado(CategoriaDeErroMcp.EntradaInvalida, ErrosDoBrainMcp.DetalheRespostaGrande).ToJsonString();
                await escritor.WriteLineAsync(json.AsMemory(), ct);
                if (encerrar) return;
            }
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException or ArgumentException) { }
        finally { EndSession(sessao); }
    }
    public void BeginTurn(string sessionId, AgentInput input)
    {
        if (input.BrainConversation is { } contexto) registro.IniciarTurno(sessionId, contexto.ParaMensagem());
        else registro.Revogar(sessionId); // Entrada sem evidência autenticada não reutiliza a origem anterior.
    }
    public void EndSession(string sessionId)
    {
        registro.Revogar(sessionId);
        if (!canais.TryRemove(sessionId, out var canal)) return;
        canal.Cancelamento.Cancel(); canal.Pipe.Dispose();
        // Token source é liberado depois que o pump terminar, sem bloquear shutdown/loop do driver.
        if (canal.Execucao is { } tarefa) _ = tarefa.ContinueWith(_ => canal.Cancelamento.Dispose(), TaskScheduler.Default);
        else canal.Cancelamento.Dispose();
    }
    public void Dispose()
    { disposed = true; foreach (var sessao in canais.Keys) EndSession(sessao); }
}
