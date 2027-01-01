using System.Collections.Concurrent;
using System.Net.Sockets;
using System.Runtime.Versioning;
using Dante.Application.Supervisao;
using Dante.Cli.Supervisao;
using Dante.Worker.Supervisao;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using static Dante.Infrastructure.Supervisao.IdentidadeDoSocketLocal;
using static Dante.Worker.Supervisao.TipoDeComandoDaSupervisao;

namespace Dante.Tests;

// AD-104: comandos registrados por módulo, leituras em paralelo com limite e alterações uma por vez, na ordem de chegada.
[SupportedOSPlatform("linux")]
public sealed class ConcorrenciaDaSupervisaoTests
{
    private static readonly TimeSpan Prazo = TimeSpan.FromSeconds(20);

    [Fact]
    public void NomeRepetidoEntreModulosImpedeAPartida()
    {
        var erro = Assert.Throws<InvalidOperationException>(() => Catalogo(
            new Modulo(Comando("execucoes", Leitura)), new Modulo(Comando("execucoes", Alteracao))));
        Assert.Contains("execucoes", erro.Message);
        Assert.Throws<InvalidOperationException>(() => Catalogo(new Modulo(Comando("a", Leitura), Comando("a", Leitura))));
    }

    [Theory]
    [InlineData("", 0, 0)]
    [InlineData("dois nomes", 0, 0)]
    [InlineData("x", -1, 0)]
    [InlineData("x", 2, 1)]
    [InlineData("x", 0, 8)]
    public void DeclaracaoInvalidaImpedeAPartida(string nome, int minimo, int maximo) =>
        Assert.Throws<InvalidOperationException>(() => Catalogo(new Modulo(
            new ComandoDaSupervisao(nome, Leitura, minimo, maximo, (_, _) => Task.FromResult(new RespostaDaSupervisao(0))))));

    // A migração mantém todos os nomes e a aridade de antes; leitura e alteração ficam declaradas no comando.
    [Fact]
    public void ComandosAtuaisFicamRegistradosComTipoEAridade()
    {
        var comandos = new ComandosDaSupervisao(Escopos(), null!, null!, null!).Registrados
            .ToDictionary(c => c.Nome, c => (c.Tipo, c.MinimoDeArgumentos, c.MaximoDeArgumentos));
        var esperado = new Dictionary<string, (TipoDeComandoDaSupervisao, int, int)>
        {
            ["plano"] = (Leitura, 3, 3), ["preparar"] = (Alteracao, 6, 6), ["iniciar"] = (Alteracao, 2, 2),
            ["execucoes"] = (Leitura, 0, 0), ["estado"] = (Leitura, 1, 1), ["cancelar"] = (Alteracao, 1, 1),
            ["artefato-aprovar"] = (Alteracao, 2, 2), ["artefato-corrigir"] = (Alteracao, 3, 3),
            ["artefato-recusar"] = (Alteracao, 1, 1), ["artefato-revisar"] = (Alteracao, 1, 1),
            ["revisao-refazer"] = (Alteracao, 2, 2), ["entrega"] = (Alteracao, 1, 1),
            ["claim"] = (Alteracao, 3, 3), ["publicar"] = (Alteracao, 4, 4), ["pr"] = (Alteracao, 4, 4),
            ["acoes"] = (Leitura, 0, 0), ["acao"] = (Leitura, 1, 1), ["aprovar"] = (Alteracao, 2, 2),
            ["recusar"] = (Alteracao, 1, 1), ["executar"] = (Alteracao, 1, 1), ["ci"] = (Leitura, 3, 3), ["ci-diagnostico"] = (Leitura, 2, 2),
            ["autorizacoes"] = (Leitura, 0, 0), ["autorizacao-propor"] = (Alteracao, 6, 7),
            ["autorizacao-substituir"] = (Alteracao, 7, 7), ["operacao-propor"] = (Alteracao, 5, 5), ["operacao-capacidade"] = (Alteracao, 3, 3),
            ["autorizacao-confirmar"] = (Alteracao, 2, 2), ["autorizacao-pausar"] = (Alteracao, 1, 1),
            ["autorizacao-retomar"] = (Alteracao, 1, 1), ["autorizacao-revogar"] = (Alteracao, 1, 1),
            ["esteira"] = (Leitura, 0, 0), ["esteira-relatorio"] = (Leitura, 0, 2), ["esteira-retomar"] = (Alteracao, 1, 1), ["projetos"] = (Leitura, 0, 0),
            ["grupos"] = (Leitura, 0, 0), ["grupo-criar"] = (Alteracao, 1, 1), ["grupo-ativar"] = (Alteracao, 3, 3),
            ["grupo-desativar"] = (Alteracao, 1, 1), ["grupo-reativar"] = (Alteracao, 1, 1),
            ["agentes"] = (Leitura, 0, 0), ["agente-criar"] = (Alteracao, 1, 1), ["agente-desativar"] = (Alteracao, 1, 1),
            ["agente-reativar"] = (Alteracao, 1, 1)
        };
        Assert.Equal(esperado.OrderBy(p => p.Key), comandos.OrderBy(p => p.Key));
        // Todo comando registrado está na ajuda da CLI.
        Assert.All(comandos.Keys, nome => Assert.Contains(nome, ClienteDaSupervisao.Ajuda));
    }

    [Fact]
    public async Task PedidoForaDoRegistroOuDaAridadeERecusadoSemExecutar()
    {
        var executados = 0;
        var catalogo = Catalogo(new Modulo(new ComandoDaSupervisao("x", Alteracao, 1, 2, (_, _) =>
        {
            executados++;
            return Task.FromResult(new RespostaDaSupervisao(0));
        })));
        foreach (var args in new[] { new[] { "x" }, ["x", "1", "2", "3"], ["y", "1"] })
        {
            var resposta = await catalogo.AtenderAsync(1, new(ProtocoloDaSupervisao.Versao, args), CancellationToken.None);
            Assert.Equal((2, "Comando ou argumentos inválidos. Consulte dante supervisionar --help."), (resposta.Codigo, resposta.Erro));
        }
        Assert.Equal((2, "Comando local inválido."), Resumo(await catalogo.AtenderAsync(1,
            new(ProtocoloDaSupervisao.Versao + 1, ["x", "1"]), CancellationToken.None)));
        Assert.Equal((2, "Comando local inválido."), Resumo(await catalogo.AtenderAsync(1,
            new(ProtocoloDaSupervisao.Versao, ["x", " "]), CancellationToken.None)));
        Assert.Equal(0, executados);
        Assert.Equal(0, (await catalogo.AtenderAsync(1, new(ProtocoloDaSupervisao.Versao, ["x", "1", "2"]), CancellationToken.None)).Codigo);
        Assert.Equal(1, executados);

        static (int, string?) Resumo(RespostaDaSupervisao r) => (r.Codigo, r.Erro);
    }

    // Alterações rodam uma por vez, na ordem de chegada; quem desiste na fila não deixa a seguinte furar a vez.
    [Fact]
    public async Task AlteracoesRodamUmaPorVezNaOrdemDeChegada()
    {
        var ordem = new ConcurrentQueue<string>();
        var emCurso = 0;
        var maximo = 0;
        var liberar = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var catalogo = Catalogo(new Modulo(new ComandoDaSupervisao("alterar", Alteracao, 1, 1, async (c, _) =>
        {
            var agora = Interlocked.Increment(ref emCurso);
            maximo = Math.Max(maximo, agora);
            ordem.Enqueue(c.Argumentos[0]);
            if (c.Argumentos[0] == "a") await liberar.Task;
            await Task.Delay(20);
            Interlocked.Decrement(ref emCurso);
            return new RespostaDaSupervisao(0);
        })));
        using var desistencia = new CancellationTokenSource();
        var a = Pedir(catalogo, CancellationToken.None, "alterar", "a");
        await Esperar(() => ordem.Count == 1);
        var b = Pedir(catalogo, desistencia.Token, "alterar", "b");
        var c = Pedir(catalogo, CancellationToken.None, "alterar", "c");
        var d = Pedir(catalogo, CancellationToken.None, "alterar", "d");
        await desistencia.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => b);
        await Task.Delay(100);
        Assert.Equal(["a"], ordem);

        liberar.SetResult();
        await Task.WhenAll(a, c, d).WaitAsync(Prazo);
        Assert.Equal(["a", "c", "d"], ordem);
        Assert.Equal(1, maximo);
    }

    [Fact]
    public async Task LeiturasRodamEmParaleloAteOLimite()
    {
        var emCurso = 0;
        var liberar = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var catalogo = Catalogo(new Modulo(Comando("ler", Leitura, async () =>
        {
            Interlocked.Increment(ref emCurso);
            await liberar.Task;
        })), limiteDeLeituras: 2);
        var leituras = Enumerable.Range(0, 3).Select(_ => Pedir(catalogo, CancellationToken.None, "ler")).ToArray();
        await Esperar(() => Volatile.Read(ref emCurso) == 2);
        await Task.Delay(100);
        Assert.Equal(2, Volatile.Read(ref emCurso));
        liberar.SetResult();
        await Task.WhenAll(leituras).WaitAsync(Prazo);
        Assert.Equal(3, emCurso);
        Assert.Throws<ArgumentOutOfRangeException>(() => Catalogo(new Modulo(), limiteDeLeituras: 0));
    }

    // Critério da #400: com uma alteração demorada em curso, execucoes e esteira respondem pelo socket, e a alteração
    // seguinte espera a vez. Uma leitura lenta e um cliente parado também não seguram as outras leituras.
    [Fact]
    public async Task AlteracaoDemoradaLeituraLentaEClienteParadoNaoBloqueiamLeituras()
    {
        if (!OperatingSystem.IsLinux()) return;
        using var pasta = new Pasta();
        var ordem = new ConcurrentQueue<string>();
        var liberarAlteracao = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var liberarLeitura = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var catalogo = Catalogo(new Modulo(
            Comando("demorada", Alteracao, async () => { ordem.Enqueue("demorada"); await liberarAlteracao.Task; }),
            Comando("seguinte", Alteracao, () => { ordem.Enqueue("seguinte"); return Task.CompletedTask; }),
            Comando("lenta", Leitura, async () => { ordem.Enqueue("lenta"); await liberarLeitura.Task; }),
            Comando("execucoes", Leitura), Comando("esteira", Leitura)));
        using var worker = Servir(pasta, catalogo.AtenderAsync);
        using var prazo = new CancellationTokenSource(Prazo);
        await worker.StartAsync(prazo.Token);

        var demorada = Cli(pasta, prazo.Token, "demorada");
        var lenta = Cli(pasta, prazo.Token, "lenta");
        await Esperar(() => ordem.Contains("demorada") && ordem.Contains("lenta"));
        var seguinte = Cli(pasta, prazo.Token, "seguinte");
        using var parado = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        await parado.ConnectAsync(new UnixDomainSocketEndPoint(pasta.Socket), prazo.Token);

        // Bem abaixo do prazo de 5 s que o cliente parado ocupa.
        using var rapido = CancellationTokenSource.CreateLinkedTokenSource(prazo.Token);
        rapido.CancelAfter(TimeSpan.FromSeconds(3));
        Assert.Equal("execucoes", (await Cli(pasta, rapido.Token, "execucoes")).Dados?.GetString());
        Assert.Equal("esteira", (await Cli(pasta, rapido.Token, "esteira")).Dados?.GetString());
        Assert.False(demorada.IsCompleted);
        Assert.False(seguinte.IsCompleted);
        Assert.DoesNotContain("seguinte", ordem);

        liberarAlteracao.SetResult();
        liberarLeitura.SetResult();
        Assert.Equal(0, (await demorada).Codigo);
        Assert.Equal(0, (await seguinte).Codigo);
        Assert.Equal(0, (await lenta).Codigo);
        Assert.True(Array.IndexOf(ordem.ToArray(), "demorada") < Array.IndexOf(ordem.ToArray(), "seguinte"));
        await worker.StopAsync(prazo.Token);
    }

    [Fact]
    public async Task ExcessoDeConexoesERecusadoComMensagemSemDerrubarOWorker()
    {
        if (!OperatingSystem.IsLinux()) return;
        using var pasta = new Pasta();
        var emCurso = 0;
        var liberar = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var worker = Servir(pasta, async (_, pedido, _) =>
        {
            if (pedido.Argumentos[0] == "segurar")
            {
                Interlocked.Increment(ref emCurso);
                await liberar.Task;
            }
            return new RespostaDaSupervisao(0);
        });
        using var prazo = new CancellationTokenSource(Prazo);
        await worker.StartAsync(prazo.Token);

        var ocupadas = Enumerable.Range(0, SocketDaSupervisao.MaximoDeConexoes)
            .Select(_ => Cli(pasta, prazo.Token, "segurar")).ToArray();
        await Esperar(() => Volatile.Read(ref emCurso) == SocketDaSupervisao.MaximoDeConexoes);
        var recusa = await Cli(pasta, prazo.Token, "execucoes");
        Assert.Equal(3, recusa.Codigo);
        Assert.Equal(SocketDaSupervisao.ConexoesEsgotadas, recusa.Erro);
        Assert.Equal(SocketDaSupervisao.MaximoDeConexoes, Volatile.Read(ref emCurso));

        liberar.SetResult();
        Assert.All(await Task.WhenAll(ocupadas).WaitAsync(Prazo), r => Assert.Equal(0, r.Codigo));
        Assert.Equal(0, (await Cli(pasta, prazo.Token, "execucoes")).Codigo);
        Assert.False(worker.ExecuteTask!.IsCompleted);
        await worker.StopAsync(prazo.Token);
    }

    // Atendimentos ocupados e todas as vagas de recusa tomadas por clientes parados: o próximo pedido válido ainda
    // recebe a recusa com mensagem, e o Worker continua escutando.
    [Fact]
    public async Task RecusasEsgotadasPorClientesParadosAindaEntregamAMensagem()
    {
        if (!OperatingSystem.IsLinux()) return;
        using var pasta = new Pasta();
        var emCurso = 0;
        var liberar = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var worker = Servir(pasta, Segurar(() => Interlocked.Increment(ref emCurso), liberar.Task));
        using var prazo = new CancellationTokenSource(Prazo);
        await worker.StartAsync(prazo.Token);

        var ocupadas = Enumerable.Range(0, SocketDaSupervisao.MaximoDeConexoes)
            .Select(_ => Cli(pasta, prazo.Token, "segurar")).ToArray();
        await Esperar(() => Volatile.Read(ref emCurso) == SocketDaSupervisao.MaximoDeConexoes);
        var parados = await Parados(pasta, SocketDaSupervisao.MaximoDeRecusas, prazo.Token);
        try
        {
            using var rapido = CancellationTokenSource.CreateLinkedTokenSource(prazo.Token);
            rapido.CancelAfter(TimeSpan.FromSeconds(3));
            var recusa = await Cli(pasta, rapido.Token, "execucoes");
            Assert.Equal(3, recusa.Codigo);
            Assert.Equal(SocketDaSupervisao.ConexoesEsgotadas, recusa.Erro);
            Assert.False(worker.ExecuteTask!.IsCompleted);

            liberar.SetResult();
            Assert.All(await Task.WhenAll(ocupadas).WaitAsync(Prazo), r => Assert.Equal(0, r.Codigo));
            Assert.Equal(0, (await Cli(pasta, prazo.Token, "execucoes")).Codigo);
        }
        finally
        {
            foreach (var parado in parados) parado.Dispose();
        }
        await worker.StopAsync(prazo.Token);
    }

    // Rajada acima das vagas de recusa: o deslocamento nunca interrompe a escrita, então todas recebem código 3 e a
    // mensagem completa, e o Worker continua atendendo.
    [Fact]
    public async Task RajadaDeRecusasAcimaDoLimiteEntregaAMensagemATodas()
    {
        if (!OperatingSystem.IsLinux()) return;
        using var pasta = new Pasta();
        var emCurso = 0;
        var liberar = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var worker = Servir(pasta, Segurar(() => Interlocked.Increment(ref emCurso), liberar.Task));
        using var prazo = new CancellationTokenSource(Prazo);
        await worker.StartAsync(prazo.Token);

        var ocupadas = Enumerable.Range(0, SocketDaSupervisao.MaximoDeConexoes)
            .Select(_ => Cli(pasta, prazo.Token, "segurar")).ToArray();
        await Esperar(() => Volatile.Read(ref emCurso) == SocketDaSupervisao.MaximoDeConexoes);

        // Cada onda dispara mais recusas simultâneas que as vagas, todas ao mesmo tempo.
        for (var onda = 0; onda < 3; onda++)
        {
            var recusas = await Task.WhenAll(Enumerable.Range(0, SocketDaSupervisao.MaximoDeRecusas + 8)
                .Select(_ => Task.Run(() => Cli(pasta, prazo.Token, "execucoes")))).WaitAsync(Prazo);
            Assert.All(recusas, r =>
            {
                Assert.Equal(3, r.Codigo);
                Assert.Equal(SocketDaSupervisao.ConexoesEsgotadas, r.Erro);
            });
        }
        Assert.Equal(SocketDaSupervisao.MaximoDeConexoes, Volatile.Read(ref emCurso));
        Assert.False(worker.ExecuteTask!.IsCompleted);

        liberar.SetResult();
        Assert.All(await Task.WhenAll(ocupadas).WaitAsync(Prazo), r => Assert.Equal(0, r.Codigo));
        Assert.Equal(0, (await Cli(pasta, prazo.Token, "execucoes")).Codigo);
        await worker.StopAsync(prazo.Token);
    }

    // Recusas pendentes não ocupam vaga de atendimento: liberada uma vaga, a leitura seguinte é aceita na hora.
    [Fact]
    public async Task RecusasPendentesNaoSeguramVagaDeAtendimento()
    {
        if (!OperatingSystem.IsLinux()) return;
        using var pasta = new Pasta();
        var emCurso = 0;
        var liberar = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var worker = Servir(pasta, Segurar(() => Interlocked.Increment(ref emCurso), liberar.Task));
        using var prazo = new CancellationTokenSource(Prazo);
        await worker.StartAsync(prazo.Token);

        var ocupadas = Enumerable.Range(0, SocketDaSupervisao.MaximoDeConexoes)
            .Select(_ => Cli(pasta, prazo.Token, "segurar")).ToArray();
        await Esperar(() => Volatile.Read(ref emCurso) == SocketDaSupervisao.MaximoDeConexoes);
        var parados = await Parados(pasta, SocketDaSupervisao.MaximoDeRecusas, prazo.Token);
        try
        {
            liberar.SetResult();
            Assert.All(await Task.WhenAll(ocupadas).WaitAsync(Prazo), r => Assert.Equal(0, r.Codigo));

            // As recusas seguem pendentes (prazo de 5 s); a leitura precisa entrar bem antes disso.
            using var rapido = CancellationTokenSource.CreateLinkedTokenSource(prazo.Token);
            rapido.CancelAfter(TimeSpan.FromSeconds(3));
            Assert.Equal(0, (await Cli(pasta, rapido.Token, "execucoes")).Codigo);
        }
        finally
        {
            foreach (var parado in parados) parado.Dispose();
        }
        await worker.StopAsync(prazo.Token);
    }

    // Cliente deslocado que só envia o pedido depois do deslocamento, ainda dentro dos 5 s: a escrita falha, mas a
    // CLI devolve a recusa já entregue, sem reenviar o pedido.
    [Fact]
    public async Task ClienteDeslocadoQueEnviaDepoisAindaRecebeARecusa()
    {
        if (!OperatingSystem.IsLinux()) return;
        using var pasta = new Pasta();
        var emCurso = 0;
        var pedidos = 0;
        var liberar = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var deslocado = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var worker = Servir(pasta, async (uid, pedido, token) =>
        {
            Interlocked.Increment(ref pedidos);
            return await Segurar(() => Interlocked.Increment(ref emCurso), liberar.Task)(uid, pedido, token);
        });
        using var prazo = new CancellationTokenSource(Prazo);
        await worker.StartAsync(prazo.Token);

        var ocupadas = Enumerable.Range(0, SocketDaSupervisao.MaximoDeConexoes)
            .Select(_ => Cli(pasta, prazo.Token, "segurar")).ToArray();
        await Esperar(() => Volatile.Read(ref emCurso) == SocketDaSupervisao.MaximoDeConexoes);

        var conectou = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        // Antes da conexão: a carência conta a partir dela, e um atraso da máquina no meio só aumenta o tempo medido.
        var inicio = Environment.TickCount64;
        var lento = ClienteDaSupervisao.EnviarAsync(pasta.Canal, UidAtual, ["execucoes"], async token =>
        {
            conectou.SetResult();
            await deslocado.Task.WaitAsync(token);
        }, prazo.Token);
        await conectou.Task.WaitAsync(Prazo);
        // Garante que o cliente lento é a recusa mais antiga antes de as outras ocuparem as vagas.
        await Task.Delay(100, prazo.Token);
        var parados = await Parados(pasta, SocketDaSupervisao.MaximoDeRecusas, prazo.Token);
        try
        {
            // A última recusa só entra depois da carência, deslocando o cliente lento, que envia bem antes dos 5 s.
            Assert.True(Environment.TickCount64 - inicio >= SocketDaSupervisao.CarenciaDaRecusa.TotalMilliseconds - 150);
            await Task.Delay(200, prazo.Token);
            deslocado.SetResult();
            var recusa = await lento.WaitAsync(Prazo);
            Assert.Equal(3, recusa.Codigo);
            Assert.Equal(SocketDaSupervisao.ConexoesEsgotadas, recusa.Erro);
            Assert.Equal(SocketDaSupervisao.MaximoDeConexoes, Volatile.Read(ref pedidos));
            Assert.False(worker.ExecuteTask!.IsCompleted);

            liberar.SetResult();
            Assert.All(await Task.WhenAll(ocupadas).WaitAsync(Prazo), r => Assert.Equal(0, r.Codigo));
        }
        finally
        {
            foreach (var parado in parados) parado.Dispose();
        }
        await worker.StopAsync(prazo.Token);
    }

    // Falha de escrita sem recusa entregue continua falha de comunicação: nada é inventado nem reenviado.
    [Fact]
    public async Task FalhaDeEscritaSemRecusaContinuaFalha()
    {
        if (!OperatingSystem.IsLinux()) return;
        using var pasta = new Pasta();
        Directory.CreateDirectory(pasta.Canal, (UnixFileMode)ModoPrivadoDiretorio);
        using var servidor = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        servidor.Bind(new UnixDomainSocketEndPoint(pasta.Socket));
        File.SetUnixFileMode(pasta.Socket, (UnixFileMode)ModoPrivadoArquivo);
        servidor.Listen(1);
        using var prazo = new CancellationTokenSource(Prazo);
        var aceito = servidor.AcceptAsync(prazo.Token).AsTask();

        var cliente = ClienteDaSupervisao.EnviarAsync(pasta.Canal, UidAtual, ["execucoes"], async token =>
        {
            // O servidor fecha sem escrever nada antes de o pedido sair.
            (await aceito.WaitAsync(token)).Dispose();
            await Task.Delay(100, token);
        }, prazo.Token);
        await Assert.ThrowsAnyAsync<IOException>(() => cliente.WaitAsync(Prazo));
    }

    private static Func<uint, PedidoDaSupervisao, CancellationToken, Task<RespostaDaSupervisao>> Segurar(
        Action iniciou, Task liberar) => async (_, pedido, _) =>
    {
        if (pedido.Argumentos[0] == "segurar")
        {
            iniciou();
            await liberar;
        }
        return new RespostaDaSupervisao(0);
    };

    // Clientes que conectam e nunca enviam o pedido; cada um já recebeu a recusa, então ocupa uma vaga de recusa.
    private static async Task<List<Socket>> Parados(Pasta pasta, int quantidade, CancellationToken token)
    {
        var parados = new List<Socket>();
        try
        {
            for (var i = 0; i < quantidade; i++)
            {
                var parado = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
                parados.Add(parado);
                await parado.ConnectAsync(new UnixDomainSocketEndPoint(pasta.Socket), token);
                await using var canal = new NetworkStream(parado, ownsSocket: false);
                var recusa = await ProtocoloDaSupervisao.LerAsync<RespostaDaSupervisao>(canal,
                    ProtocoloDaSupervisao.MaximoResposta, token);
                Assert.Equal(SocketDaSupervisao.ConexoesEsgotadas, recusa.Erro);
            }
            return parados;
        }
        catch
        {
            foreach (var parado in parados) parado.Dispose();
            throw;
        }
    }

    private static Task<RespostaDaSupervisao> Cli(Pasta pasta, CancellationToken token, params string[] args) =>
        ClienteDaSupervisao.EnviarAsync(pasta.Canal, UidAtual, args, token);

    private static Task<RespostaDaSupervisao> Pedir(CatalogoDaSupervisao catalogo, CancellationToken token, params string[] args) =>
        catalogo.AtenderAsync(1, new(ProtocoloDaSupervisao.Versao, args), token);

    private static async Task Esperar(Func<bool> condicao)
    {
        using var prazo = new CancellationTokenSource(Prazo);
        while (!condicao()) await Task.Delay(10, prazo.Token);
    }

    private static CatalogoDaSupervisao Catalogo(params IModuloDaSupervisao[] modulos) => Catalogo(modulos, 4);

    private static CatalogoDaSupervisao Catalogo(IModuloDaSupervisao modulo, int limiteDeLeituras) =>
        Catalogo([modulo], limiteDeLeituras);

    private static CatalogoDaSupervisao Catalogo(IModuloDaSupervisao[] modulos, int limiteDeLeituras) =>
        new(modulos, Escopos(), limiteDeLeituras);

    private static IServiceScopeFactory Escopos() =>
        new ServiceCollection().BuildServiceProvider().GetRequiredService<IServiceScopeFactory>();

    private static ComandoDaSupervisao Comando(string nome, TipoDeComandoDaSupervisao tipo, Func<Task>? efeito = null) =>
        new(nome, tipo, 0, 0, async (c, _) =>
        {
            if (efeito is not null) await efeito();
            return new RespostaDaSupervisao(0, ProtocoloDaSupervisao.Dados(c.Nome));
        });

    private static SocketDaSupervisao Servir(Pasta pasta,
        Func<uint, PedidoDaSupervisao, CancellationToken, Task<RespostaDaSupervisao>> atender) =>
        new(UidAtual, pasta.Raiz, () => true, atender, NullLogger<SocketDaSupervisao>.Instance);

    private sealed class Modulo(params ComandoDaSupervisao[] comandos) : IModuloDaSupervisao
    {
        public IEnumerable<ComandoDaSupervisao> Comandos() => comandos;
    }

    private sealed class Pasta : IDisposable
    {
        public string Raiz { get; } = Directory.CreateTempSubdirectory("dante-sup-").FullName;
        public string Canal => Path.Combine(Raiz, Subdiretorio);
        public string Socket => Path.Combine(Canal, NomeDoSocket);
        public void Dispose() => Directory.Delete(Raiz, recursive: true);
    }
}
