using System.Diagnostics;
using System.Net.Sockets;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;

namespace Dante.Infrastructure.Agentes.Sandbox;

// Ponte por sessão das ferramentas do D.A.N.T.E. (#401, AD-105), no mesmo padrão da ponte de egress:
// - no host, um socket Unix 0600 por servidor concedido, em <estado>/mcp/<índice>.sock, montado só leitura no sandbox em
//   /run/dante-mcp. Só os canais desta sessão existem ali; o de outra sessão fica no estado dela, fora do sandbox;
// - cada socket aceita uma única conexão e some do disco em seguida: ninguém mais conecta, nem o próprio agente;
// - dentro do sandbox, o "servidor MCP" que a CLI inicia é um repassador fixo (o Python configurado do /usr do host, sob
//   env -i, gravado pelo D.A.N.T.E. e montado só leitura) que só copia bytes entre stdio e o socket;
// - quem interpreta o MCP é um processo servidor próprio por canal, aberto na conexão, num segundo sandbox
//   (MontagemDoServidorDeFerramenta): sem o ambiente do Worker, sem home, banco, rede nem socket da supervisão, falando
//   com o Worker só pelo pipe exclusivo da sessão (AD-56). O host apenas copia bytes entre o socket e o stdio dele.
// Encerrar a ponte fecha as conexões, mata cada processo servidor (a árvore inteira) e apaga os sockets; o repassador
// termina ao perder o socket.
public sealed partial class PonteDeFerramentas : IAsyncDisposable
{
    private const string Bash = "/usr/bin/bash";
    private const string Lancador = AmbienteDoSandbox.DiretorioDaPonte + "/mcp.sh";
    private static readonly TimeSpan PrazoDoEncerramento = TimeSpan.FromSeconds(5);
    private const int MaximoDoErroDoServidor = 4096;

    internal const string Script = """
        import socket
        import sys
        import threading

        canal = socket.socket(socket.AF_UNIX, socket.SOCK_STREAM)
        canal.connect(sys.argv[1])
        entrada = sys.stdin.buffer.raw
        saida = sys.stdout.buffer


        def subir():
            try:
                while dados := entrada.read(65536):
                    canal.sendall(dados)
            except OSError:
                pass
            finally:
                try:
                    canal.shutdown(socket.SHUT_WR)
                except OSError:
                    pass


        threading.Thread(target=subir, daemon=True).start()
        try:
            while dados := canal.recv(65536):
                saida.write(dados)
                saida.flush()
        except OSError:
            pass

        """;

    private readonly CancellationTokenSource vida = new();
    private readonly List<IDisposable> recursos = [];
    private readonly List<Task> atendimentos = [];
    private readonly List<string> caminhos = [];
    private readonly List<Process> processos = [];
    private readonly List<int> pids = [];
    private readonly Func<ServidorDeFerramentaDoSandbox, ProcessStartInfo> inicioDoServidor;
    private readonly ILogger? logger;
    private int conexoes;
    private int descartada;

    private PonteDeFerramentas(Func<ServidorDeFerramentaDoSandbox, ProcessStartInfo> inicioDoServidor, ILogger? logger)
    {
        this.inicioDoServidor = inicioDoServidor;
        this.logger = logger;
    }

    // Canais que esta ponte atende, na ordem dos sockets: a cópia fixada pelo lançamento, de onde sai o segundo sandbox de
    // cada servidor na conexão. Para evidência.
    internal IReadOnlyList<CanalDeFerramentaDoSandbox> Canais { get; private set; } = [];

    // Conexões aceitas desde o início (no máximo uma por canal).
    public int Conexoes => Volatile.Read(ref conexoes);

    // PIDs (no host) dos processos servidores abertos por esta ponte, para evidência de encerramento.
    public IReadOnlyList<int> ProcessosDosServidores
    {
        get { lock (recursos) return pids.ToArray(); }
    }

    // Comando que a CLI recebe no lugar do servidor de índice <indice> da lista de Ferramentas do pedido. Só caminhos
    // fixos do sandbox: nada do host, nenhum segredo, nenhum nome de pipe. O lançador (mcp.sh) é gravado por sessão com o
    // Python que o host conferiu (OpcoesSandboxDeSo.Python).
    public static (string Comando, IReadOnlyList<string> Argumentos) Comando(int indice)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(indice);
        return (Bash, [Lancador, AmbienteDoSandbox.DiretorioDasFerramentas + "/" + indice + ".sock"]);
    }

    // Conteúdo do mcp.sh: env -i e o Python efetivamente conferido, sem interpolação de nada que venha da sessão.
    internal static string ScriptDoLancador(string python)
    {
        if (!PythonSeguro().IsMatch(python))
            throw new AgentProcessStartException("Python da ponte de ferramentas fora de /usr ou com caracteres não aceitos.");
        return "exec /usr/bin/env -i " + python + " -I -B " + AmbienteDoSandbox.DiretorioDaPonte + "/mcp.py \"$1\"\n";
    }

    [GeneratedRegex("^/usr/[A-Za-z0-9._/+-]+$")]
    private static partial Regex PythonSeguro();

    [System.Runtime.Versioning.SupportedOSPlatform("linux")]
    internal static PonteDeFerramentas Iniciar(string diretorio, IReadOnlyList<CanalDeFerramentaDoSandbox> canais,
        Func<ServidorDeFerramentaDoSandbox, ProcessStartInfo> inicioDoServidor, ILogger? logger = null)
    {
        var ponte = new PonteDeFerramentas(inicioDoServidor, logger) { Canais = canais };
        try
        {
            for (var indice = 0; indice < canais.Count; indice++)
            {
                var canal = canais[indice];
                var caminho = Path.Combine(diretorio, indice + ".sock");
                if (File.Exists(caminho) || Directory.Exists(caminho))
                    throw new IOException("O socket da ponte de ferramentas já existe; estado do sandbox reaproveitado.");
                var escuta = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
                lock (ponte.recursos) ponte.recursos.Add(escuta);
                escuta.Bind(new UnixDomainSocketEndPoint(caminho));
                ponte.caminhos.Add(caminho);
                File.SetUnixFileMode(caminho, UnixFileMode.UserRead | UnixFileMode.UserWrite);
                escuta.Listen(1);
                ponte.atendimentos.Add(ponte.AtenderAsync(escuta, caminho, canal));
            }
            return ponte;
        }
        catch
        {
            ponte.DisposeAsync().AsTask().GetAwaiter().GetResult();
            throw;
        }
    }

    private async Task AtenderAsync(Socket escuta, string caminho, CanalDeFerramentaDoSandbox canal)
    {
        Socket conexao;
        try
        {
            conexao = await escuta.AcceptAsync(vida.Token);
        }
        catch (Exception exception) when (exception is OperationCanceledException or SocketException or ObjectDisposedException)
        {
            return;
        }
        finally
        {
            // Uma conexão por canal: depois da primeira, o socket deixa de existir.
            escuta.Dispose();
            ApagarSocket(caminho);
        }
        Process? processo = null;
        try
        {
            lock (recursos)
            {
                if (vida.IsCancellationRequested) return;
                recursos.Add(conexao);
                Interlocked.Increment(ref conexoes);
                // O processo servidor nasce dentro do lock: um encerramento concorrente o encontra e o mata.
                processo = Process.Start(inicioDoServidor(canal.Servidor))
                    ?? throw new InvalidOperationException("Processo servidor não iniciou.");
                processos.Add(processo);
                pids.Add(processo.Id);
            }
            await using var fluxo = new NetworkStream(conexao, ownsSocket: false);
            _ = DescartarErroAsync(processo.StandardError, canal.Nome);
            _ = CopiarAsync(fluxo, processo.StandardInput.BaseStream, vida.Token);
            // O canal termina quando o servidor fecha a saída: ele sai ao receber o EOF que o repassador manda ao fechar,
            // depois de responder ao que já recebeu. O encerramento da sessão cancela tudo e mata o processo.
            await CopiarAsync(processo.StandardOutput.BaseStream, fluxo, vida.Token);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            if (!vida.IsCancellationRequested)
                logger?.LogWarning("Canal de ferramenta {Servidor} do sandbox encerrado com falha ({ErrorType}).", canal.Nome,
                    exception.GetType().Name);
        }
        finally
        {
            conexao.Dispose();
            if (processo is not null) await EncerrarAsync(processo);
        }
    }

    private static async Task CopiarAsync(Stream origem, Stream destino, CancellationToken token)
    {
        var buffer = new byte[65536];
        try
        {
            int lidos;
            while ((lidos = await origem.ReadAsync(buffer, token)) > 0)
            {
                await destino.WriteAsync(buffer.AsMemory(0, lidos), token);
                await destino.FlushAsync(token);
            }
        }
        catch (Exception exception) when (exception is OperationCanceledException or IOException or ObjectDisposedException
                                              or SocketException) { }
        finally
        {
            // O fim de um sentido chega ao outro lado como EOF.
            try { if (destino is NetworkStream rede) rede.Socket.Shutdown(SocketShutdown.Send); else destino.Close(); }
            catch (Exception exception) when (exception is IOException or ObjectDisposedException or SocketException) { }
        }
    }

    // O stderr do servidor é consumido para não travar o processo; só um trecho limitado vai ao log do Worker.
    private async Task DescartarErroAsync(StreamReader erro, string nome)
    {
        try
        {
            var buffer = new char[MaximoDoErroDoServidor];
            var lidos = await erro.ReadBlockAsync(buffer, vida.Token);
            if (lidos > 0) logger?.LogDebug("Servidor de ferramenta {Servidor} do sandbox escreveu no stderr.", nome);
            while (await erro.ReadAsync(buffer, vida.Token) > 0) { }
        }
        catch (Exception exception) when (exception is OperationCanceledException or IOException or ObjectDisposedException) { }
    }

    private static async Task EncerrarAsync(Process processo)
    {
        try
        {
            if (!processo.HasExited) processo.Kill(entireProcessTree: true);
            await processo.WaitForExitAsync().WaitAsync(PrazoDoEncerramento);
        }
        catch (Exception exception) when (exception is InvalidOperationException or System.ComponentModel.Win32Exception
                                              or TimeoutException) { }
    }

    private static void ApagarSocket(string caminho)
    {
        try { File.Delete(caminho); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref descartada, 1) == 1) return;
        Process[] vivos;
        lock (recursos)
        {
            vida.Cancel();
            foreach (var recurso in recursos) recurso.Dispose();
            vivos = processos.ToArray();
        }
        foreach (var caminho in caminhos) ApagarSocket(caminho);
        await Task.WhenAll(vivos.Select(EncerrarAsync));
        try { await Task.WhenAll(atendimentos).WaitAsync(PrazoDoEncerramento); }
        catch (TimeoutException) { logger?.LogWarning("Atendimento de ferramenta do sandbox não terminou no prazo do encerramento."); }
        catch (Exception exception) when (exception is OperationCanceledException or SocketException or IOException) { }
        foreach (var processo in vivos) processo.Dispose();
    }
}
