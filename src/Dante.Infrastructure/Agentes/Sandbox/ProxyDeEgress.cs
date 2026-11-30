using System.Collections.Concurrent;
using System.Globalization;
using System.Net.Sockets;
using System.Text;
using Microsoft.Extensions.Logging;

namespace Dante.Infrastructure.Agentes.Sandbox;

// Uma decisão do proxy: só destino (host:porta normalizado) e motivo. Nunca cabeçalhos, corpo, caminho nem credencial.
public sealed record DecisaoDeEgress(DateTimeOffset Quando, bool Permitido, string Destino, string Motivo);

// Proxy de saída do host para um sandbox (#341, condição 2 do spike #335). Roda no Worker, fora do sandbox, escutando
// num socket Unix 0600 montado só leitura dentro dele. Aceita apenas CONNECT para um destino exato da allowlist do
// perfil do provider; qualquer outro método, destino, porta ou pedido malformado recebe 403. O DNS é resolvido aqui, no
// host: o sandbox não tem rede nem resolvedor. A allowlist é do host; o agente não a recebe nem a altera.
[System.Runtime.Versioning.SupportedOSPlatform("linux")]
internal sealed class ProxyDeEgress : IAsyncDisposable
{
    private const int TamanhoMaximoDoPedido = 8 * 1024;
    private const int ConexoesSimultaneas = 64;
    private static readonly TimeSpan PrazoDoPedido = TimeSpan.FromSeconds(15);

    private readonly Socket escuta;
    private readonly string caminho;
    private readonly HashSet<string> permitidos;
    private readonly ILogger? logger;
    private readonly CancellationTokenSource vida = new();
    private readonly ConcurrentQueue<DecisaoDeEgress> decisoes = new();
    private readonly ConcurrentDictionary<int, Task> conexoes = new();
    private readonly SemaphoreSlim vagas = new(ConexoesSimultaneas);
    private readonly Func<string, int, CancellationToken, Task<Stream>> conectar;
    private Task aceitacao = Task.CompletedTask;
    private int proximaConexao;
    private int descartado;

    private ProxyDeEgress(Socket escuta, string caminho, IEnumerable<DestinoDeEgress> permitidos, ILogger? logger,
        Func<string, int, CancellationToken, Task<Stream>> conectar)
    {
        this.escuta = escuta;
        this.caminho = caminho;
        this.permitidos = permitidos.Select(destino => destino.ToString()).ToHashSet(StringComparer.Ordinal);
        this.logger = logger;
        this.conectar = conectar;
    }

    public IReadOnlyList<DecisaoDeEgress> Decisoes => decisoes.ToArray();

    internal static ProxyDeEgress Iniciar(string caminhoDoSocket, IReadOnlyList<DestinoDeEgress> permitidos, ILogger? logger = null,
        Func<string, int, CancellationToken, Task<Stream>>? conectar = null)
    {
        foreach (var destino in permitidos) destino.Validar();
        if (File.Exists(caminhoDoSocket) || Directory.Exists(caminhoDoSocket))
            throw new IOException("O socket do proxy de egress já existe; estado do sandbox reaproveitado.");
        var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        try
        {
            socket.Bind(new UnixDomainSocketEndPoint(caminhoDoSocket));
            File.SetUnixFileMode(caminhoDoSocket, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            socket.Listen(ConexoesSimultaneas);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
        var proxy = new ProxyDeEgress(socket, caminhoDoSocket, permitidos, logger, conectar ?? ConectarNoHostAsync);
        proxy.aceitacao = proxy.AceitarAsync();
        return proxy;
    }

    // IPv4 antes de IPv6 e prazo por endereço: o .NET tenta na ordem do DNS, sem Happy Eyeballs, e um SYN IPv6 perdido
    // prenderia a conexão por minutos.
    private static async Task<Stream> ConectarNoHostAsync(string host, int porta, CancellationToken token)
    {
        var enderecos = (await System.Net.Dns.GetHostAddressesAsync(host, token))
            .OrderBy(endereco => endereco.AddressFamily == AddressFamily.InterNetwork ? 0 : 1).ToArray();
        Exception? ultima = null;
        foreach (var endereco in enderecos)
        {
            var cliente = new TcpClient(endereco.AddressFamily);
            try
            {
                using var tentativa = CancellationTokenSource.CreateLinkedTokenSource(token);
                tentativa.CancelAfter(TimeSpan.FromSeconds(5));
                await cliente.ConnectAsync(endereco, porta, tentativa.Token);
                return new ConexaoTcp(cliente);
            }
            catch (Exception exception) when (exception is SocketException or OperationCanceledException && !token.IsCancellationRequested)
            {
                cliente.Dispose();
                ultima = exception;
            }
            catch
            {
                cliente.Dispose();
                throw;
            }
        }
        throw new IOException("Destino permitido sem endereço alcançável.", ultima);
    }

    private async Task AceitarAsync()
    {
        while (!vida.IsCancellationRequested)
        {
            Socket cliente;
            try
            {
                await vagas.WaitAsync(vida.Token);
                cliente = await escuta.AcceptAsync(vida.Token);
            }
            catch (Exception exception) when (exception is OperationCanceledException or ObjectDisposedException or SocketException)
            {
                return;
            }
            var id = Interlocked.Increment(ref proximaConexao);
            conexoes[id] = AtenderAsync(cliente).ContinueWith(_ =>
            {
                conexoes.TryRemove(id, out Task? _);
                vagas.Release();
            }, TaskScheduler.Default);
        }
    }

    private async Task AtenderAsync(Socket socket)
    {
        await using var cliente = new NetworkStream(socket, ownsSocket: true);
        var decidido = false;
        try
        {
            using var prazo = CancellationTokenSource.CreateLinkedTokenSource(vida.Token);
            prazo.CancelAfter(PrazoDoPedido);
            var pedido = await LerPedidoAsync(cliente, prazo.Token);
            // Conexão fechada sem nenhum byte (a sonda de prontidão da ponte): não há pedido a decidir.
            if (pedido.Length == 0) return;
            var (permitido, destino, motivo) = Avaliar(pedido);
            if (!permitido)
            {
                decidido = true;
                Registrar(false, destino, motivo);
                await cliente.WriteAsync("HTTP/1.1 403 Forbidden\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"u8.ToArray(), prazo.Token);
                return;
            }
            var separador = destino.LastIndexOf(':');
            await using var remoto = await conectar(destino[..separador],
                int.Parse(destino.AsSpan(separador + 1), CultureInfo.InvariantCulture), prazo.Token);
            decidido = true;
            Registrar(true, destino, "permitido");
            await cliente.WriteAsync("HTTP/1.1 200 Connection established\r\n\r\n"u8.ToArray(), prazo.Token);
            // Daqui em diante é TLS opaco, até um dos lados fechar ou o sandbox terminar.
            var ida = BombearAsync(cliente, remoto);
            var volta = BombearAsync(remoto, cliente);
            await Task.WhenAny(ida, volta);
        }
        catch (Exception exception) when (exception is IOException or SocketException or OperationCanceledException or ObjectDisposedException)
        {
            // Depois da decisão, é só uma conexão que terminou (o cliente fechou ou o sandbox acabou). Antes dela, o
            // pedido não chegou inteiro, o destino permitido não respondeu ou o proxy está fechando: nada passou.
            if (!decidido) Registrar(false, "-", "sem decisão: " + exception.GetType().Name);
        }
    }

    // Lê byte a byte até o fim dos cabeçalhos: nada além do pedido é consumido antes da resposta.
    internal static async Task<string> LerPedidoAsync(Stream cliente, CancellationToken token)
    {
        var bytes = new List<byte>(256);
        var um = new byte[1];
        while (bytes.Count < TamanhoMaximoDoPedido)
        {
            if (await cliente.ReadAsync(um, token) == 0) break;
            bytes.Add(um[0]);
            if (bytes.Count >= 4 && bytes[^4] == '\r' && bytes[^3] == '\n' && bytes[^2] == '\r' && bytes[^1] == '\n') break;
            if (bytes.Count >= 2 && bytes[^2] == '\n' && bytes[^1] == '\n') break;
        }
        return Encoding.Latin1.GetString(bytes.ToArray());
    }

    // Só a primeira linha decide; cabeçalhos são descartados sem registro.
    internal (bool Permitido, string Destino, string Motivo) Avaliar(string pedido)
    {
        var linha = pedido.Split('\n', 2)[0].TrimEnd('\r');
        var partes = linha.Split(' ');
        if (partes.Length != 3 || !partes[2].StartsWith("HTTP/1.", StringComparison.Ordinal))
            return (false, "-", "pedido malformado");
        if (partes[0] != "CONNECT") return (false, "-", "método " + Sanitizar(partes[0], 16) + " recusado");
        var alvo = partes[1].ToLowerInvariant();
        var separador = alvo.LastIndexOf(':');
        if (separador <= 0 || !int.TryParse(alvo.AsSpan(separador + 1), NumberStyles.None, CultureInfo.InvariantCulture, out var porta))
            return (false, Sanitizar(alvo, 80), "destino malformado");
        string normalizado;
        try { normalizado = new DestinoDeEgress(alvo[..separador], porta) is var d && Valido(d) ? d.ToString() : ""; }
        catch (ArgumentException) { normalizado = ""; }
        if (normalizado.Length == 0) return (false, Sanitizar(alvo, 80), "destino inválido");
        return permitidos.Contains(normalizado) ? (true, normalizado, "permitido") : (false, normalizado, "fora da allowlist");
    }

    private static bool Valido(DestinoDeEgress destino)
    {
        try { destino.Validar(); return true; }
        catch (ArgumentException) { return false; }
    }

    private static string Sanitizar(string texto, int limite)
    {
        var limpo = new string(texto.Where(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or ':' or '[' or ']').ToArray());
        return limpo.Length <= limite ? limpo : limpo[..limite];
    }

    private void Registrar(bool permitido, string destino, string motivo)
    {
        decisoes.Enqueue(new DecisaoDeEgress(DateTimeOffset.UtcNow, permitido, destino, motivo));
        logger?.LogInformation("Egress do sandbox {Decisao}: {Destino} ({Motivo})", permitido ? "permitido" : "negado", destino, motivo);
    }

    private async Task BombearAsync(Stream origem, Stream destino)
    {
        var buffer = new byte[64 * 1024];
        try
        {
            int lidos;
            while ((lidos = await origem.ReadAsync(buffer, vida.Token)) > 0)
                await destino.WriteAsync(buffer.AsMemory(0, lidos), vida.Token);
        }
        catch (Exception exception) when (exception is IOException or SocketException or OperationCanceledException or ObjectDisposedException)
        {
            // Um lado fechou ou o proxy está sendo encerrado.
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref descartado, 1) == 1) return;
        await vida.CancelAsync();
        escuta.Dispose();
        try { await aceitacao; } catch (OperationCanceledException) { }
        try { await Task.WhenAll(conexoes.Values).WaitAsync(TimeSpan.FromSeconds(5)); }
        catch (TimeoutException) { logger?.LogWarning("Conexões do proxy de egress não encerraram no prazo."); }
        try { File.Delete(caminho); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        vida.Dispose();
    }

    // TcpClient dono do próprio NetworkStream, para que o descarte feche o socket.
    private sealed class ConexaoTcp(TcpClient cliente) : Stream
    {
        private readonly NetworkStream fluxo = cliente.GetStream();
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() => fluxo.Flush();
        public override int Read(byte[] buffer, int offset, int count) => fluxo.Read(buffer, offset, count);
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) => fluxo.ReadAsync(buffer, cancellationToken);
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) => fluxo.WriteAsync(buffer, cancellationToken);
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => fluxo.Write(buffer, offset, count);
        protected override void Dispose(bool disposing)
        {
            if (disposing) { fluxo.Dispose(); cliente.Dispose(); }
            base.Dispose(disposing);
        }
    }
}
