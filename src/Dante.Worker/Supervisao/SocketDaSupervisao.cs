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
    private const int FilaDeConexoes = 4;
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
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                using var cliente = await AceitarAsync(stoppingToken);
                if (cliente is null) continue;
                if (!AutorizarPeer(cliente, uid))
                {
                    logger.LogWarning("Conexão local recusada: peer fora da conta ou do namespace autorizado.");
                    continue;
                }
                using var canal = new NetworkStream(cliente);
                await ReceberAsync(canal, stoppingToken);
            }
            catch (Exception erro) when (!stoppingToken.IsCancellationRequested)
            {
                // Um cliente nunca encerra o atendimento: exceção não tratada aqui pararia o host do Worker.
                logger.LogWarning("Conexão local encerrada ({Tipo}).", erro.GetType().Name);
            }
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
