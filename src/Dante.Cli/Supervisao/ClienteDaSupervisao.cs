using System.Net.Sockets;
using System.Runtime.Versioning;
using System.Text.Json;
using Dante.Application.Supervisao;
using static Dante.Infrastructure.Supervisao.IdentidadeDoSocketLocal;

namespace Dante.Cli.Supervisao;

internal static class ClienteDaSupervisao
{
    internal const string Ajuda = """
        dante supervisionar - opera o Worker local pela conta dedicada (Linux)

        plano <@repo> <grupo> <issue>
        preparar <@repo> <grupo> <issue> <uuid-do-pedido> <hash-do-plano> '<tarefa>'
        claim <E…> <@repo> <issue>
        iniciar <E…> <uuid-do-claim-executado>
        execucoes
        estado <E…>
        cancelar <E…>
        artefato-aprovar <E…> <hash-do-artefato>
        artefato-corrigir <E…> <hash-do-artefato> '<instrução>'
        artefato-recusar <E…>
        artefato-revisar <E…>
        revisao-refazer <E…> <hash-completo-do-artefato>
        entrega <E…>
        publicar <E…> <@repo> <issue> <branch>
        pr <E…> <@repo> <issue> <branch>
        acoes
        acao <uuid>
        aprovar <uuid> <hash-da-acao>
        recusar <uuid>
        executar <uuid>
        ci <@repo> <pr> <sha-esperado>
        autorizacao-propor <@repo> <grupos> <paralelismo> <max-issues> <dias> <ações|todas> [issues]
        autorizacao-substituir <uuid-em-vigor> <grupos> <paralelismo> <max-issues> <dias> <ações|todas> <issues, n:refazer>
        autorizacao-confirmar <uuid> <hash>
        autorizacao-pausar | autorizacao-retomar | autorizacao-revogar <uuid>
        autorizacoes
        esteira
        esteira-retomar <E…>
        projetos
        grupos
        grupo-criar '<json>' | grupo-ativar <nome> <versão> <hash> | grupo-desativar | grupo-reativar <nome>
        agentes
        agente-criar '<json>' | agente-desativar | agente-reativar <handle>

        dante tui abre o painel interativo sobre os mesmos comandos.

        Use um UUID novo para preparar um roteiro. Reutilize-o se precisar repetir o mesmo pedido.
        Cada ação protegida exige solicitação, aprovação humana do hash e execução explícita. Uma autorização prévia
        confirmada pelo hash responde por você, só para o projeto, as ações e os limites dela. Listas separadas por vírgula.
        A saída de dados é JSON. 0: sucesso, 2: uso/protocolo inválido, 3: recusa ou pendência,
        4: configuração indisponível, 6: falha de comunicação, 130: Ctrl+C.
        """;

    internal static async Task<int> ExecutarAsync(string[] args, TextWriter saida, TextWriter erros,
        CancellationToken cancellationToken)
    {
        if (args is [] or ["--help"] or ["-h"])
        {
            await saida.WriteLineAsync(Ajuda);
            return 0;
        }
        if (!OperatingSystem.IsLinux() ||
            Environment.GetEnvironmentVariable("DANTE_MODO") is { Length: > 0 } modo &&
            !modo.Equals("local", StringComparison.OrdinalIgnoreCase))
        {
            await erros.WriteLineAsync("A supervisão exige o modo local no host Linux do Worker.");
            return 4;
        }
        try
        {
            var resposta = await EnviarAoWorkerAsync(args, cancellationToken);
            if (resposta.Dados is { } dados) await saida.WriteLineAsync(dados.GetRawText());
            if (resposta.Erro is { } erro) await erros.WriteLineAsync(erro);
            return resposta.Codigo;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            await erros.WriteLineAsync("Consulta interrompida. Confira o estado antes de repetir uma operação.");
            return 130;
        }
        catch (Exception erro) when (erro is IOException or SocketException or UnauthorizedAccessException or
                                     JsonException or OperationCanceledException)
        {
            await erros.WriteLineAsync("Canal local indisponível. Confira a conta e o Worker. Se enviou uma operação, consulte o seu estado.");
            return 6;
        }
    }

    [SupportedOSPlatform("linux")]
    internal static async Task<RespostaDaSupervisao> EnviarAoWorkerAsync(string[] args, CancellationToken token)
    {
        var uid = UidAtual;
        var runtime = DiretorioDoRuntime(uid);
        Exigir(runtime, uid, Diretorio, ModoPrivadoDiretorio);
        return await EnviarAsync(Path.Combine(runtime, Subdiretorio), uid, args, token);
    }

    [SupportedOSPlatform("linux")]
    internal static Task<RespostaDaSupervisao> EnviarAsync(string pasta, uint uid, string[] args,
        CancellationToken token) => EnviarAsync(pasta, uid, args, null, token);

    // antesDoPedido só existe para os testes simularem um cliente lento entre a conexão e o envio.
    [SupportedOSPlatform("linux")]
    internal static async Task<RespostaDaSupervisao> EnviarAsync(string pasta, uint uid, string[] args,
        Func<CancellationToken, Task>? antesDoPedido, CancellationToken token)
    {
        Exigir(pasta, uid, Diretorio, ModoPrivadoDiretorio);
        var caminho = Path.Combine(pasta, NomeDoSocket);
        Exigir(caminho, uid, SocketUnix, ModoPrivadoArquivo);
        using var prazo = CancellationTokenSource.CreateLinkedTokenSource(token);
        using var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        prazo.CancelAfter(TimeSpan.FromSeconds(5));
        await socket.ConnectAsync(new UnixDomainSocketEndPoint(caminho), prazo.Token);
        if (!PeerAutorizado(socket, uid))
            throw new IOException("Identidade do Worker local recusada.");
        using var canal = new NetworkStream(socket);
        if (antesDoPedido is not null) await antesDoPedido(prazo.Token);
        try
        {
            await ProtocoloDaSupervisao.EscreverAsync(canal, new PedidoDaSupervisao(ProtocoloDaSupervisao.Versao, args),
                ProtocoloDaSupervisao.MaximoPedido, prazo.Token);
        }
        catch (Exception erro) when (erro is IOException or SocketException)
        {
            // AD-104: com as conexões esgotadas, o Worker escreve a recusa logo ao aceitar e pode encerrar a conexão
            // antes de o pedido chegar. A recusa já entregue vale; o pedido não é reenviado, e sem ela a falha segue.
            if (await RecusaJaEntregueAsync(canal, prazo.Token) is { } recusa) return recusa;
            throw;
        }
        prazo.CancelAfter(TimeSpan.FromMinutes(4) + TimeSpan.FromSeconds(15));
        return await ProtocoloDaSupervisao.LerAsync<RespostaDaSupervisao>(canal, ProtocoloDaSupervisao.MaximoResposta,
            prazo.Token);
    }

    // Só a recusa enviada antes do pedido (código 3) é aceita; qualquer outra coisa mantém a falha de escrita.
    private static async Task<RespostaDaSupervisao?> RecusaJaEntregueAsync(Stream canal, CancellationToken token)
    {
        try
        {
            var resposta = await ProtocoloDaSupervisao.LerAsync<RespostaDaSupervisao>(canal,
                ProtocoloDaSupervisao.MaximoResposta, token);
            return resposta.Codigo == 3 ? resposta : null;
        }
        catch (Exception erro) when (erro is IOException or SocketException or JsonException or
                                     InvalidDataException)
        {
            return null;
        }
    }
}
