using System.Collections.Concurrent;
using System.Globalization;
using System.Net.Sockets;
using System.Runtime.Versioning;
using System.Text.Json;
using Dante.Application.Comum;
using Dante.Application.SegurancaDoBrain;
using Dante.Application.Supervisao;
using Dante.Infrastructure.Supervisao;
using Dante.Worker.Execucoes;
using static Dante.Infrastructure.Supervisao.IdentidadeDoSocketLocal;

namespace Dante.Worker.Supervisao;

[SupportedOSPlatform("linux")]
internal sealed class SocketDaSupervisao(
    uint uid,
    string runtime,
    Func<bool> recuperacaoConcluida,
    Func<uint, PedidoDaSupervisao, CancellationToken, Task<RespostaDaSupervisao>> atender,
    ILogger<SocketDaSupervisao> logger) : BackgroundService
{
    // AD-104: conexões atendidas ao mesmo tempo. Acima disso, a conexão recebe a recusa na hora; no máximo
    // MaximoDeRecusas recusas ficam abertas esperando o pedido, e uma nova desloca a mais antiga.
    internal const int MaximoDeConexoes = 16;
    internal const int MaximoDeRecusas = 16;
    internal const string ConexoesEsgotadas =
        "A supervisão local está no limite de conexões simultâneas. Aguarde um pedido terminar e tente novamente.";
    // Tempo mínimo que uma recusa fica aberta antes de poder ser deslocada: dá ao cliente a chance de enviar o
    // pedido sem encontrar o socket já fechado.
    internal static readonly TimeSpan CarenciaDaRecusa = TimeSpan.FromSeconds(1);
    // Fila do listen: absorve uma rajada enquanto o accept trabalha ou espera a carência de uma recusa.
    private const int FilaDeConexoes = 64;
    private static readonly byte[] QuadroDeRecusa = Quadro(new RespostaDaSupervisao(3, Erro: ConexoesEsgotadas));
    private readonly ConcurrentDictionary<Task, byte> atendimentos = new();
    private readonly LinkedList<Recusa> recusas = new();
    private int atendidas;
    private Socket? servidor;
    private FileStream? trava;

    internal static void Registrar(IServiceCollection services, IConfiguration configuration, bool orquestracao) =>
        Registrar(services, configuration, orquestracao, string.Equals(
            Environment.GetEnvironmentVariable("DANTE_AGENT_CONTAINMENT_MODE"), "strict", StringComparison.OrdinalIgnoreCase));

    internal static void Registrar(IServiceCollection services, IConfiguration configuration, bool orquestracao,
        bool contencaoEstrita)
    {
        if (!configuration.GetValue<bool>("CliSupervisionada:Habilitada")) return;

        if (!orquestracao || !contencaoEstrita)
            throw new InvalidOperationException("A supervisão local exige orquestração e contenção estrita.");
        if (!uint.TryParse(configuration["CliSupervisionada:UidDoOperador"], NumberStyles.None, CultureInfo.InvariantCulture,
                out var uid) || uid == 0 || uid != UidAtual)
            throw new InvalidOperationException("Configure o UID autorizado da conta dedicada que executa o Worker.");

        services.AddSingleton<ComandosDaSupervisao>();
        services.AddHostedService(provider => new SocketDaSupervisao(uid, DiretorioDoRuntime(uid),
            // O mesmo serviço hospedado que recupera o gateway, resolvido a cada pedido (nunca na construção do host).
            () => provider.GetServices<IHostedService>().OfType<ManutencaoDasAprovacoesDeAcao>().Single().RecuperacaoConcluida,
            provider.GetRequiredService<ComandosDaSupervisao>().AtenderAsync,
            provider.GetRequiredService<ILogger<SocketDaSupervisao>>()));
    }

    public override async Task StartAsync(CancellationToken cancellationToken)
    {
        Exigir(runtime, uid, Diretorio, ModoPrivadoDiretorio);
        var diretorio = Path.Combine(runtime, Subdiretorio);
        const UnixFileMode modoDiretorio = (UnixFileMode)ModoPrivadoDiretorio;
        const UnixFileMode modoArquivo = (UnixFileMode)ModoPrivadoArquivo;
        Directory.CreateDirectory(diretorio, modoDiretorio);
        Exigir(diretorio, uid, Diretorio, ModoPrivadoDiretorio);

        var caminhoDaTrava = Path.Combine(diretorio, "worker.lock");
        if (Inspecionar(caminhoDaTrava) is not null)
            Exigir(caminhoDaTrava, uid, ArquivoRegular, ModoPrivadoArquivo);

        var caminho = Path.Combine(diretorio, NomeDoSocket);
        try
        {
            trava = new FileStream(caminhoDaTrava, new FileStreamOptions
            {
                Mode = FileMode.OpenOrCreate, Access = FileAccess.Write, Share = FileShare.ReadWrite, UnixCreateMode = modoArquivo
            });
            Exigir(caminhoDaTrava, uid, ArquivoRegular, ModoPrivadoArquivo);
            TravarInstancia(trava);
            // Um Worker morto pode deixar o inode. Só removemos um socket privado da conta após adquirir a trava.
            if (Inspecionar(caminho) is not null)
            {
                Exigir(caminho, uid, SocketUnix, ModoPrivadoArquivo);
                File.Delete(caminho);
            }

            servidor = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            servidor.Bind(new UnixDomainSocketEndPoint(caminho));
            File.SetUnixFileMode(caminho, modoArquivo);
            Exigir(caminho, uid, SocketUnix, ModoPrivadoArquivo);
            servidor.Listen(FilaDeConexoes);
            await base.StartAsync(cancellationToken);
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                Socket? cliente = null;
                try
                {
                    cliente = await AceitarAsync(stoppingToken);
                    if (cliente is null) continue;
                    if (!AutorizarPeer(cliente, uid))
                    {
                        logger.LogWarning("Conexão local recusada: peer fora da conta ou do namespace autorizado.");
                        continue;
                    }
                    // AD-104: cada conexão autorizada segue em tarefa própria; o accept volta a escutar na hora.
                    // Atendimentos e recusas têm contagens separadas: recusa pendente nunca ocupa vaga de atendimento.
                    if (Interlocked.Increment(ref atendidas) <= MaximoDeConexoes)
                        Acompanhar(AtenderConexaoAsync(cliente, stoppingToken));
                    else
                    {
                        Interlocked.Decrement(ref atendidas);
                        // A vaga é aberta e a recusa escrita por inteiro antes de a conexão entrar na lista de
                        // deslocáveis: um deslocamento nunca interrompe a escrita da mensagem.
                        await AbrirVagaDeRecusaAsync(stoppingToken);
                        if (!EscreverRecusa(cliente)) continue;
                        Acompanhar(DrenarRecusaAsync(cliente, RegistrarRecusa(), stoppingToken));
                    }
                    cliente = null;
                }
                catch (Exception erro) when (!stoppingToken.IsCancellationRequested)
                {
                    // Um cliente nunca encerra o atendimento: exceção não tratada aqui pararia o host do Worker.
                    logger.LogWarning("Conexão local encerrada ({Tipo}).", erro.GetType().Name);
                }
                finally
                {
                    cliente?.Dispose();
                }
            }
        }
        finally
        {
            // Os atendimentos em curso terminam (ou são cancelados pelo shutdown) antes de o serviço parar.
            await Task.WhenAll(atendimentos.Keys);
        }
    }

    private void Acompanhar(Task atendimento)
    {
        atendimentos.TryAdd(atendimento, 0);
        _ = atendimento.ContinueWith(concluido => atendimentos.TryRemove(concluido, out _), CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    private async Task AtenderConexaoAsync(Socket cliente, CancellationToken stoppingToken)
    {
        await Task.Yield();
        try
        {
            using (cliente)
            await using (var canal = new NetworkStream(cliente))
                await ReceberAsync(canal, stoppingToken);
        }
        catch (Exception erro)
        {
            if (!stoppingToken.IsCancellationRequested)
                logger.LogWarning("Conexão local encerrada ({Tipo}).", erro.GetType().Name);
        }
        finally
        {
            Interlocked.Decrement(ref atendidas);
        }
    }

    private sealed class Recusa
    {
        public CancellationTokenSource Deslocamento { get; } = new();
        public long Inicio { get; } = Environment.TickCount64;
        public TaskCompletionSource Encerrada { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private static byte[] Quadro(RespostaDaSupervisao resposta)
    {
        using var memoria = new MemoryStream();
        ProtocoloDaSupervisao.EscreverAsync(memoria, resposta, ProtocoloDaSupervisao.MaximoResposta, CancellationToken.None)
            .GetAwaiter().GetResult();
        return memoria.ToArray();
    }

    // Com todas as vagas de recusa tomadas, desloca a mais antiga só depois da carência; até lá o accept espera (no
    // máximo a carência), e a fila do listen segura as conexões seguintes. Assim os recursos continuam limitados.
    private async Task AbrirVagaDeRecusaAsync(CancellationToken stoppingToken)
    {
        while (true)
        {
            Recusa antiga;
            TimeSpan espera;
            lock (recusas)
            {
                if (recusas.Count < MaximoDeRecusas) return;
                antiga = recusas.First!.Value;
                espera = CarenciaDaRecusa - TimeSpan.FromMilliseconds(Environment.TickCount64 - antiga.Inicio);
                if (espera <= TimeSpan.Zero)
                {
                    recusas.RemoveFirst();
                    antiga.Deslocamento.Cancel();
                    return;
                }
            }
            await Task.WhenAny(antiga.Encerrada.Task, Task.Delay(espera, stoppingToken));
            stoppingToken.ThrowIfCancellationRequested();
        }
    }

    // A recusa (poucas centenas de bytes) é escrita de uma vez, sem bloquear, no buffer de um socket recém-aceito.
    // Se o kernel não aceitar o quadro inteiro, a conexão é fechada em vez de receber uma mensagem truncada.
    private bool EscreverRecusa(Socket cliente)
    {
        cliente.Blocking = false;
        var enviados = cliente.Send(QuadroDeRecusa, SocketFlags.None, out var erro);
        cliente.Blocking = true;
        if (erro == SocketError.Success && enviados == QuadroDeRecusa.Length) return true;
        logger.LogWarning("A recusa local não coube no buffer da conexão ({Codigo}).", erro);
        return false;
    }

    private LinkedListNode<Recusa> RegistrarRecusa()
    {
        lock (recusas) return recusas.AddLast(new Recusa());
    }

    // A mensagem já foi entregue ao kernel. O pedido é drenado (até 5 s) para o fechamento não atropelar a escrita
    // do cliente; o deslocamento só encurta essa espera.
    private async Task DrenarRecusaAsync(Socket cliente, LinkedListNode<Recusa> vaga, CancellationToken stoppingToken)
    {
        await Task.Yield();
        try
        {
            using var espera = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken, vaga.Value.Deslocamento.Token);
            espera.CancelAfter(TimeSpan.FromSeconds(5));
            using (cliente)
            await using (var canal = new NetworkStream(cliente))
                await ProtocoloDaSupervisao.LerAsync<PedidoDaSupervisao>(canal, ProtocoloDaSupervisao.MaximoPedido,
                    espera.Token);
        }
        catch (Exception erro)
        {
            // Cliente parado, pedido inválido ou recusa deslocada: a mensagem já foi entregue.
            if (!stoppingToken.IsCancellationRequested && erro is not (OperationCanceledException or JsonException
                    or InvalidDataException or EndOfStreamException or IOException))
                logger.LogWarning("Conexão local recusada encerrada ({Tipo}).", erro.GetType().Name);
        }
        finally
        {
            lock (recusas)
            {
                if (vaga.List is not null) recusas.Remove(vaga);
            }
            vaga.Value.Deslocamento.Dispose();
            vaga.Value.Encerrada.TrySetResult();
        }
    }

    // Falha do próprio accept (ex.: sem descritores livres): espera e volta a escutar, sem laço ocupado.
    private async Task<Socket?> AceitarAsync(CancellationToken stoppingToken)
    {
        try
        {
            return await servidor!.AcceptAsync(stoppingToken);
        }
        catch (SocketException erro)
        {
            logger.LogWarning("O socket local não aceitou a conexão ({Codigo}).", erro.SocketErrorCode);
            await Task.Delay(TimeSpan.FromSeconds(1), stoppingToken);
            return null;
        }
    }

    internal static bool AutorizarPeer(Socket cliente, uint uid) => PeerAutorizado(cliente, uid);

    private async Task ReceberAsync(Stream canal, CancellationToken stoppingToken)
    {
        using var entrada = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        entrada.CancelAfter(TimeSpan.FromSeconds(5));
        PedidoDaSupervisao? pedido = null;
        RespostaDaSupervisao resposta;
        try
        {
            pedido = await ProtocoloDaSupervisao.LerAsync<PedidoDaSupervisao>(canal, ProtocoloDaSupervisao.MaximoPedido,
                entrada.Token);
            if (!recuperacaoConcluida())
                resposta = new(3, Erro: "A recuperação do gateway ainda não terminou.");
            else
            {
                using var operacao = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
                operacao.CancelAfter(TimeSpan.FromMinutes(4));
                // Depois de receber o pedido completo, a desconexão do cliente não cancela o efeito.
                // O timeout e o shutdown seguem o tratamento de ação incerta do gateway.
                resposta = await atender(uid, pedido, operacao.Token);
            }
        }
        catch (Exception erro) when (pedido is null && erro is (JsonException or InvalidDataException or EndOfStreamException))
        {
            resposta = new(2, Erro: "Mensagem local inválida.");
        }
        catch (ConflitoDeConcorrenciaException)
        {
            resposta = new(3, Erro: "O estado mudou. Consulte o roteiro ou o pedido antes de tentar novamente.");
        }
        catch (Exception erro) when (erro is ArgumentException or InvalidOperationException)
        {
            resposta = new(3, Erro: ProtecaoDeSegredos.Redigir(erro.Message));
        }
        catch (OperationCanceledException) when (!stoppingToken.IsCancellationRequested)
        {
            resposta = new(3, Erro: "Prazo local encerrado. Consulte o estado antes de tentar novamente.");
        }
        catch (Exception erro) when (erro is not OperationCanceledException)
        {
            logger.LogWarning("A operação local falhou ({Tipo}).", erro.GetType().Name);
            resposta = new(3, Erro: "Operação indisponível. Consulte o estado antes de tentar novamente.");
        }

        using var saida = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        saida.CancelAfter(TimeSpan.FromSeconds(5));
        try
        {
            await ProtocoloDaSupervisao.EscreverAsync(canal, resposta, ProtocoloDaSupervisao.MaximoResposta, saida.Token);
        }
        catch (InvalidDataException)
        {
            await ProtocoloDaSupervisao.EscreverAsync(canal, new RespostaDaSupervisao(3, Erro: "Resultado acima do limite."),
                ProtocoloDaSupervisao.MaximoResposta, saida.Token);
        }
    }

    public override void Dispose()
    {
        base.Dispose();
        servidor?.Dispose();
        trava?.Dispose();
    }
}
