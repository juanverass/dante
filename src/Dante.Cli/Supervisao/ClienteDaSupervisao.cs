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
        operacao-propor <@repo> <grupos> <demandas-em-andamento> <sessoes-simultaneas> <ações|todas>
        operacao-capacidade <uuid> <demandas-em-andamento> <sessoes-simultaneas>
        autorizacao-propor <@repo> <grupos> <paralelismo> <max-issues> <dias> <ações|todas> [issues]
        autorizacao-substituir <uuid-em-vigor> <grupos> <paralelismo> <max-issues> <dias> <ações|todas> <issues, n:refazer>
        autorizacao-confirmar <uuid> <hash>
        autorizacao-pausar | autorizacao-retomar | autorizacao-revogar <uuid>
        autorizacoes
        esteira
        esteira-relatorio [desde] [até] [--json]
        esteira-retomar <E…>
        projetos
        ci-diagnostico <@repo> <pr>
        grupos
        grupo-criar '<json>' | grupo-ativar <nome> <versão> <hash> | grupo-desativar | grupo-reativar <nome>
        agentes
        agente-criar '<json>' | agente-desativar | agente-reativar <handle>
        eventos [cursor]

        eventos mantém a conexão e escreve uma linha JSON por quadro, { cursor, eventos }, só das suas execuções; sem
        novidade, um quadro vazio a cada 10 s diz que a conexão vive. Para retomar sem perder nem repetir, passe o último
        cursor recebido.

        esteira-relatorio lê só o ledger, sem alterar nada: Issues, PRs com CI verde, validações, vagas de cada provedor
        (ocupadas e ociosas por motivo, com e sem trabalho elegível), recuperações automáticas e intervenções humanas. Sem
        período, as últimas 24 h. Datas aaaa-mm-dd ou aaaa-mm-ddThh:mm, com fuso opcional (sem fuso, a hora do host). Sai
        em texto; --json dá os mesmos dados em JSON.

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
            if (args[0] == ComandoDeEventos)
            {
                var final = await AcompanharNoWorkerAsync(args[1..], async (quadro, _) =>
                {
                    await saida.WriteLineAsync(quadro.GetRawText());
                    await saida.FlushAsync(cancellationToken);
                }, cancellationToken);
                await erros.WriteLineAsync(final.Erro ?? "O Worker encerrou o acompanhamento.");
                return final.Codigo == 0 ? 6 : final.Codigo;
            }
            if (args[0] == ComandoDoRelatorio) return await RelatorioAsync(args, saida, erros, cancellationToken);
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

    internal const string ComandoDoRelatorio = "esteira-relatorio";

    // O relatório da esteira (#478, AD-153) sai em texto; --json, em qualquer posição, dá os dados como o Worker os respondeu.
    [SupportedOSPlatform("linux")]
    private static async Task<int> RelatorioAsync(string[] args, TextWriter saida, TextWriter erros, CancellationToken cancellationToken)
    {
        var json = args.Contains("--json", StringComparer.Ordinal);
        var resposta = await EnviarAoWorkerAsync(args.Where(a => a != "--json").ToArray(), cancellationToken);
        if (resposta.Erro is { } erro) await erros.WriteLineAsync(erro);
        if (resposta is not { Codigo: 0, Dados: { } dados }) return resposta.Codigo;
        if (json) await saida.WriteLineAsync(dados.GetRawText());
        else Saida.RelatorioDaEsteiraTexto.Escrever(Saida.RelatorioDaEsteiraTexto.Ler(dados), saida);
        return 0;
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

    internal const string ComandoDeEventos = "eventos";
    // O Worker manda um quadro ao menos a cada 10 s; sem nenhum neste prazo, a conexão é dada como caída.
    internal static readonly TimeSpan SilencioMaximo = TimeSpan.FromSeconds(25);

    [SupportedOSPlatform("linux")]
    internal static Task<RespostaDaSupervisao> AcompanharNoWorkerAsync(string[] args,
        Func<JsonElement, CancellationToken, Task> aoReceber, CancellationToken token)
    {
        var uid = UidAtual;
        var runtime = DiretorioDoRuntime(uid);
        Exigir(runtime, uid, Diretorio, ModoPrivadoDiretorio);
        return AcompanharAsync(Path.Combine(runtime, Subdiretorio), uid, args, aoReceber, SilencioMaximo, token);
    }

    // Eventos ao vivo (#410, AD-135): cada quadro com sucesso vai para aoReceber, na ordem. Devolve o quadro de recusa
    // com que o Worker encerrou; conexão caída, silêncio acima do prazo ou cancelamento saem como exceção.
    [SupportedOSPlatform("linux")]
    internal static async Task<RespostaDaSupervisao> AcompanharAsync(string pasta, uint uid, string[] args,
        Func<JsonElement, CancellationToken, Task> aoReceber, TimeSpan silencioMaximo, CancellationToken token)
    {
        Exigir(pasta, uid, Diretorio, ModoPrivadoDiretorio);
        var caminho = Path.Combine(pasta, NomeDoSocket);
        Exigir(caminho, uid, SocketUnix, ModoPrivadoArquivo);
        using var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        using (var conexao = CancellationTokenSource.CreateLinkedTokenSource(token))
        {
            conexao.CancelAfter(TimeSpan.FromSeconds(5));
            await socket.ConnectAsync(new UnixDomainSocketEndPoint(caminho), conexao.Token);
            if (!PeerAutorizado(socket, uid))
                throw new IOException("Identidade do Worker local recusada.");
        }
        using var canal = new NetworkStream(socket);
        await ProtocoloDaSupervisao.EscreverAsync(canal,
            new PedidoDaSupervisao(ProtocoloDaSupervisao.Versao, [ComandoDeEventos, .. args]), ProtocoloDaSupervisao.MaximoPedido,
            token);
        while (true)
        {
            RespostaDaSupervisao quadro;
            using (var silencio = CancellationTokenSource.CreateLinkedTokenSource(token))
            {
                silencio.CancelAfter(silencioMaximo);
                try
                {
                    quadro = await ProtocoloDaSupervisao.LerAsync<RespostaDaSupervisao>(canal,
                        ProtocoloDaSupervisao.MaximoResposta, silencio.Token);
                }
                catch (OperationCanceledException) when (!token.IsCancellationRequested)
                {
                    throw new IOException("O Worker ficou em silêncio além do prazo do acompanhamento.");
                }
            }
            if (quadro.Codigo != 0 || quadro.Dados is not { } dados) return quadro;
            await aoReceber(dados, token);
        }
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
