using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Dante.Infrastructure.Agentes;

// Conteúdo entregue a um único bootstrap por descritor (#513, AD-170), sem nenhum arquivo: um pipe deste lançamento com as duas
// pontas em O_CLOEXEC, como a barreira da #381. O conteúdo é escrito de uma vez (menor que a capacidade do pipe) e a ponta de
// escrita é fechada na hora, então quem lê recebe o conteúdo e o EOF. Nenhum processo filho herda as pontas, nem de outro
// lançamento concorrente: o bootstrap alcança a ponta de leitura por /proc/<lançador>/fd/<n>, como a barreira, e o lançador confere
// que o bootstrap abriu este pipe (o mesmo inode) antes de liberar. Lido uma vez, o pipe fica vazio: nenhum descritor que sobre
// depois disso (o do processo monitor do bwrap, por exemplo) devolve o conteúdo de novo.
internal sealed class EntregaPorDescritor : IDisposable
{
    // Descritor que o bootstrap abre com o conteúdo e o bwrap lê (--file), fixo: o argv do bwrap só leva este número.
    internal const int DescritorNoBootstrap = 5;

    // Bem abaixo dos 64 KiB padrão de um pipe: a escrita nunca fica parcial nem bloqueia.
    internal const int TamanhoMaximo = 16 * 1024;

    private readonly SafeFileHandle leitura;

    internal int DescritorDeLeitura { get; }
    internal string Alvo { get; private set; } = "";

    private EntregaPorDescritor(int leitura)
    {
        this.leitura = new SafeFileHandle(leitura, ownsHandle: true);
        DescritorDeLeitura = leitura;
    }

    // Lança AgentProcessStartException com motivo seguro (nunca o conteúdo) quando o pipe não pode ser preparado.
    internal static EntregaPorDescritor Criar(byte[] conteudo)
    {
        if (conteudo.Length is 0 or > TamanhoMaximo)
            throw new AgentProcessStartException("conteúdo do descritor vazio ou grande demais");
        var fds = new int[2];
        if (pipe2(fds, OCloexec | ONonblock) != 0)
            throw new AgentProcessStartException("não foi possível criar o descritor");
        var escrita = new SafeFileHandle(fds[1], ownsHandle: true);
        var entrega = new EntregaPorDescritor(fds[0]);
        try
        {
            var alvo = new FileInfo($"/proc/self/fd/{fds[0]}").LinkTarget;
            if (alvo is null || !alvo.StartsWith("pipe:[", StringComparison.Ordinal))
                throw new AgentProcessStartException("o descritor não é um pipe");
            entrega.Alvo = alvo;
            if (write(escrita, conteudo, conteudo.Length) != conteudo.Length)
                throw new AgentProcessStartException("não foi possível escrever no descritor");
            return entrega;
        }
        catch (Exception exception) when (exception is not AgentProcessStartException)
        {
            entrega.Dispose();
            throw new AgentProcessStartException("não foi possível preparar o descritor");
        }
        catch
        {
            entrega.Dispose();
            throw;
        }
        finally
        {
            // Fechada antes de qualquer bootstrap existir: quem lê recebe o EOF logo depois do conteúdo.
            escrita.Dispose();
        }
    }

    // O processo tem este pipe (o mesmo inode) no descritor indicado.
    internal bool AbertaPor(int pid, int descritor = DescritorNoBootstrap)
    {
        try { return new FileInfo($"/proc/{pid}/fd/{descritor}").LinkTarget == Alvo; }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
    }

    public void Dispose() => leitura.Dispose();

    private const int OCloexec = 0x80000;
    private const int ONonblock = 0x800;
    [DllImport("libc", SetLastError = true)] private static extern int pipe2(int[] fds, int flags);
    [DllImport("libc", SetLastError = true)] private static extern nint write(SafeFileHandle fd, byte[] buffer, nint count);
}

// O bootstrap anunciado saiu antes da barreira porque não abriu o pipe da entrega (#513, AD-170). A contenção já foi encerrada e
// confirmada vazia. Não é AgentProcessStartException: quem pediu a entrega a converte na própria falha de preparo, sem confundi-la
// com as demais recusas da contenção.
internal sealed class EntregaPorDescritorNaoAbertaException(Exception falha)
    : Exception("O bootstrap não abriu o descritor da entrega; lançamento recusado.", falha);
