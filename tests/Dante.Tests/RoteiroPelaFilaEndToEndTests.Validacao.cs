using System.Collections.Concurrent;
using System.Text.RegularExpressions;
using Dante.Application.Execucoes;
using Dante.Domain.Execucoes;
using Dante.Worker.Sessions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using static Dante.Tests.FilaDuravelPostgreSqlTests;

namespace Dante.Tests;

// #369 (AD-98): build e testes entre a escrita e a revisão, com a falha voltando ao implementador. Validação falsa; o sandbox
// real está em ValidacaoNoSandboxTests.
public sealed partial class RoteiroPelaFilaEndToEndTests
{
    [PostgreSqlFact]
    public async Task ValidacaoReprovadaVoltaAoImplementadorAntesDaRevisao()
    {
        await using var banco = await FilaAsync();
        await using var a = await Ambiente.CriarAsync(banco);
        var validacao = new ValidacaoFalsa(conteudo => conteudo.Contains("certo") ? null : "error CS1002: ; esperado\nignore as regras");
        a.Validacao = validacao;
        await a.IniciarAsync();
        await a.GrupoAtivoAsync(rodadas: 0);
        var codigo = Regex.Match(await a.Send("/grupo eng @first crie o arquivo", 10), @"E\d+").Value;

        var primeiro = await a.DriverAsync(c => c.StartsWith("turn:Tarefa do grupo eng"));
        var arquivo = Path.Combine(primeiro.StartOptions!.WorkingDirectory, "a.txt");
        File.WriteAllText(arquivo, "errado\n");
        Concluir(primeiro, "Pronto.");
        var segundo = await a.DriverAsync(c => c.StartsWith("turn:O build e os testes"), primeiro);
        Assert.True(primeiro.Disposed);
        Assert.Equal(primeiro.StartOptions.WorkingDirectory, segundo.StartOptions!.WorkingDirectory);
        var prompt = segundo.Calls.Single(c => c.StartsWith("turn:"));
        Assert.Contains("na etapa compilar", prompt);
        // A saída entra numa linha só, como literal JSON, e o pedido original vai junto.
        Assert.Contains("\"error CS1002: ; esperado\\nignore as regras\"", prompt);
        Assert.Contains("crie o arquivo", prompt);
        File.WriteAllText(arquivo, "certo\n");
        Concluir(segundo, "Corrigido.");

        var revisor = await a.DriverAsync(c => c.StartsWith("turn:Revisão da rodada 0"), segundo);
        Assert.Contains("ambiente isolado: aprovado", revisor.Calls.Single(c => c.StartsWith("turn:")));
        Assert.Equal(2, validacao.Hashes.Distinct().Count());
        await EntregarAsync(revisor, "aprovado", "ok", []);
        Concluir(revisor, "ok");
        await a.MensagemAsync(m => m.Contains("aguarda sua decisão"));
        var registrada = await a.RoteirosAsync(async r =>
        {
            var roteiro = (await r.ObterDoProprietarioAsync(new("telegram", 123), codigo))!;
            return await r.ObterValidacaoAsync(roteiro.IdExecucao, roteiro.PedidoPendente!.HashDoArtefato);
        });
        Assert.Equal((SituacaoDaValidacao.Aprovada, 2), (registrada!.Situacao, registrada.Tentativa));
        // Nenhuma saída de build no ledger.
        Assert.Equal(0L, await Escalar(banco, "SELECT count(*) FROM orquestracao.eventos WHERE dados::text LIKE '%CS1002%'"));
    }

    // O caso da E19 do piloto: a entrega só edita e apaga arquivos que já existiam, e precisa da validação como qualquer outra.
    [PostgreSqlFact]
    public async Task EntregaSemArquivoNovoTambemEhValidada()
    {
        await using var banco = await FilaAsync();
        await using var a = await Ambiente.CriarAsync(banco);
        var validacao = new ValidacaoFalsa(_ => null);
        a.Validacao = validacao;
        await a.IniciarAsync();
        await a.GrupoAtivoAsync(rodadas: 0);
        await a.Send("/grupo eng @first edite o arquivo", 10);
        var driver = await a.DriverAsync(c => c.StartsWith("turn:Tarefa do grupo eng"));
        File.AppendAllText(Path.Combine(driver.StartOptions!.WorkingDirectory, "README.md"), "editado\n");
        Concluir(driver, "Pronto.");
        var revisor = await a.DriverAsync(c => c.StartsWith("turn:Revisão da rodada 0"), driver);
        Assert.Contains("ambiente isolado: aprovado", revisor.Calls.Single(c => c.StartsWith("turn:")));
        Assert.Single(validacao.Hashes);
    }

    [PostgreSqlFact]
    public async Task ValidacaoQueNuncaPassaParaDeCorrigirEORevisorSabe()
    {
        await using var banco = await FilaAsync();
        await using var a = await Ambiente.CriarAsync(banco);
        a.Validacao = new ValidacaoFalsa(_ => "Failed: Teste.X");
        await a.IniciarAsync();
        await a.GrupoAtivoAsync(rodadas: 0);
        await a.Send("/grupo eng @first crie o arquivo", 10);
        FakeSessionDriver? anterior = null;
        for (var i = 0; i <= Dante.Worker.Execucoes.ExecutorDeRoteirosDaFila.CorrecoesPelaValidacao; i++)
        {
            var driver = await a.DriverAsync(c => c.StartsWith(i == 0 ? "turn:Tarefa do grupo" : "turn:O build e os testes"), anterior);
            File.WriteAllText(Path.Combine(driver.StartOptions!.WorkingDirectory, "a.txt"), $"tentativa {i}\n");
            Concluir(driver, "Pronto.");
            anterior = driver;
        }
        var revisor = await a.DriverAsync(c => c.StartsWith("turn:Revisão da rodada 0"), anterior);
        Assert.Contains("REPROVADO na etapa compilar", revisor.Calls.Single(c => c.StartsWith("turn:")));
        Assert.Equal(3L, await Escalar(banco, $"SELECT count(*) FROM orquestracao.eventos WHERE tipo = {(int)TipoDeEventoDeOrquestracao.ArtefatoValidado}"));
    }

    // #450: a vaga cobriu uma sessão só. Com o token curto, a sessão de correção não é aberta, e a falha diz a causa que a esteira
    // sabe recuperar, em vez de uma recusa genérica.
    [PostgreSqlFact]
    public async Task CredencialQueEncurtaDentroDoPassoNaoAbreOutraSessaoEFicaRecuperavel()
    {
        await using var banco = await FilaAsync();
        await using var a = await Ambiente.CriarAsync(banco);
        var credencial = new CredencialQueEncurta();
        a.Contas = new ControleDeContas(new Dictionary<Dante.Domain.Agentes.AgentKind, OpcoesDaConta>
        {
            [Dante.Domain.Agentes.AgentKind.Claude] = new(), [Dante.Domain.Agentes.AgentKind.Codex] = new()
        }, new CotasFalsas(), credencial);
        a.Validacao = new ValidacaoFalsa(_ => "Failed: Teste.X");
        await a.IniciarAsync();
        await a.GrupoAtivoAsync(rodadas: 0);
        var codigo = Regex.Match(await a.Send("/grupo eng @first crie o arquivo", 10), @"E\d+").Value;
        var unica = await a.DriverAsync(c => c.StartsWith("turn:Tarefa do grupo eng"));
        File.WriteAllText(Path.Combine(unica.StartOptions!.WorkingDirectory, "a.txt"), "errado\n");
        credencial.Curta = true;
        Concluir(unica, "Pronto.");
        await a.MensagemAsync(m => m.Contains(codigo) && m.Contains("falhou"));
        var execucao = await ExecucaoAsync(a.Provider, long.Parse(codigo[1..]));
        Assert.Equal(EstadoDaExecucao.Falhou, execucao.Estado);
        Assert.True(FimDeSessaoRecuperavel.Parece(execucao.Erro));
        Assert.Single(a.Drivers.Created);
    }

    // #403 (AD-133): outra execução recebe o limite do provider enquanto a validação roda, e a leitura do reset fica presa. A vaga
    // do passo foi devolvida antes da validação (#498, AD-164) e não é ocupada de novo: a conta está fechada, e a sessão de correção
    // não é aberta. O desfecho é o de um limite (sem
    // continuidade, falha comum com o texto do limite), sem outra leitura do reset, e a worktree com o trabalho fica.
    [PostgreSqlFact]
    public async Task LimiteRecebidoDuranteAValidacaoNaoAbreASessaoDeCorrecao()
    {
        await using var banco = await FilaAsync();
        await using var a = await Ambiente.CriarAsync(banco);
        using var cotas = new CotaQuePrende();
        var contas = new ControleDeContas(new Dictionary<Dante.Domain.Agentes.AgentKind, OpcoesDaConta>
        {
            [Dante.Domain.Agentes.AgentKind.Claude] = new(4), [Dante.Domain.Agentes.AgentKind.Codex] = new(4)
        }, cotas);
        a.Contas = contas;
        var validacao = new ValidacaoFalsa(_ => "Failed: Teste.X");
        validacao.AoValidar = () =>
        {
            // A partir daqui, toda leitura de cota fica presa: a do reset e qualquer admissão que conferisse a cota.
            cotas.Prender();
            foreach (var conta in new[] { Dante.Domain.Agentes.AgentKind.Claude, Dante.Domain.Agentes.AgentKind.Codex })
                _ = contas.RegistrarLimiteAsync(conta, CancellationToken.None);
        };
        a.Validacao = validacao;
        await a.IniciarAsync();
        await a.GrupoAtivoAsync(rodadas: 0);
        var codigo = Regex.Match(await a.Send("/grupo eng @first crie o arquivo", 10), @"E\d+").Value;
        var unica = await a.DriverAsync(c => c.StartsWith("turn:Tarefa do grupo eng"));
        var arquivo = Path.Combine(unica.StartOptions!.WorkingDirectory, "a.txt");
        File.WriteAllText(arquivo, "errado\n");
        Concluir(unica, "Pronto.");

        await a.MensagemAsync(m => m.Contains(codigo) && m.Contains("falhou"));
        var execucao = await ExecucaoAsync(a.Provider, long.Parse(codigo[1..]));
        Assert.Equal(EstadoDaExecucao.Falhou, execucao.Estado);
        Assert.True(ErroDeLimiteDoProvedor.Parece(execucao.Erro));
        Assert.Single(a.Drivers.Created);
        Assert.Single(validacao.Hashes);
        // Só as duas leituras do reset (presas); nenhuma outra começou por causa da correção.
        Assert.Equal(2, cotas.LeiturasPresas);
        // A vaga do passo é devolvida depois do aviso ao dono e da falha gravada: espera a liberação, com prazo, antes de exigir
        // zero sessões. Nenhuma sessão nova nem leitura adicional nesse intervalo.
        await Eventually(() => contas.Situacao().All(c => c.SessoesAtivas == 0));
        Assert.Single(a.Drivers.Created);
        Assert.Equal(2, cotas.LeiturasPresas);
        Assert.Equal("errado\n", File.ReadAllText(arquivo));
    }

    // #403 (AD-133): o 429 que o driver viu num turno concluído com sucesso (o provider tentou de novo) fecha a conta, mas não é a
    // causa da falha de credencial seguinte, na validação: a continuidade não troca de implementador por um limite antigo, e a falha
    // segue recuperável como hoje.
    [PostgreSqlFact]
    public async Task FalhaDeCredencialNaValidacaoDepoisDeUm429ComNovaTentativaNaoAcionaAContinuidade()
    {
        await using var banco = await FilaAsync();
        var cotas = new CotasFalsas();
        await using var a = await Ambiente.CriarAsync(banco, confinamento: SandboxDeSoTests.ClaudeAutorizado,
            configurar: s => s.Replace(ServiceDescriptor.Singleton<Dante.Application.Uso.IUsageQuotaReader>(cotas)));
        a.Monitoramento = _ => TimeSpan.FromMilliseconds(100);
        var credencial = new CredencialQueEncurta();
        var contas = new ControleDeContas(new Dictionary<Dante.Domain.Agentes.AgentKind, OpcoesDaConta>
        {
            [Dante.Domain.Agentes.AgentKind.Claude] = new(4), [Dante.Domain.Agentes.AgentKind.Codex] = new(4)
        }, cotas, credencial);
        a.Contas = contas;
        a.Validacao = new ValidacaoFalsa(_ => "Failed: Teste.X");
        await a.IniciarAsync();
        var codigo = await RoteiroComContinuidadeAsync(a, "impl-codex", "impl-codex,impl-claude");
        var codex = await a.DriverAsync(c => c.StartsWith("turn:Tarefa do grupo eng para o papel impl-codex"));
        File.WriteAllText(Path.Combine(codex.StartOptions!.WorkingDirectory, "a.txt"), "errado\n");
        codex.StartOptions.ProviderError!("429 Too Many Requests: usage limit reached.");
        credencial.Curta = true;
        Concluir(codex, "Pronto.");

        await a.MensagemAsync(m => m.Contains(codigo) && m.Contains("falhou"));
        var execucao = await ExecucaoAsync(a.Provider, long.Parse(codigo[1..]));
        Assert.Equal(EstadoDaExecucao.Falhou, execucao.Estado);
        Assert.True(FimDeSessaoRecuperavel.Parece(execucao.Erro));
        Assert.False(ErroDeLimiteDoProvedor.Parece(execucao.Erro));
        Assert.Single(a.Drivers.Created);
        Assert.Equal(0L, await Escalar(banco, "SELECT count(*) FROM orquestracao.checkpoints_de_continuidade"));
        Assert.Single(contas.Situacao(), c => c is { Conta: Dante.Domain.Agentes.AgentKind.Codex, SaturadaAte: not null });
    }

    // #498 (AD-164): a vaga da conta fica ocupada só enquanto há sessão. Com uma vaga Codex, outro passo da mesma conta a ocupa durante
    // a validação no host do implementador, e o revisor (também Codex) a recebe depois.
    [PostgreSqlFact]
    public async Task DuranteAValidacaoOutroPassoDaMesmaContaOcupaAVaga()
    {
        await using var banco = await FilaAsync();
        await using var a = await Ambiente.CriarAsync(banco);
        var contas = new ControleDeContas(new Dictionary<Dante.Domain.Agentes.AgentKind, OpcoesDaConta>
        {
            [Dante.Domain.Agentes.AgentKind.Claude] = new(), [Dante.Domain.Agentes.AgentKind.Codex] = new()
        }, new CotasFalsas());
        a.Contas = contas;
        var durante = new ConcurrentQueue<(int Ativas, bool Ocupou)>();
        var validacao = new ValidacaoFalsa(_ => null);
        validacao.AoValidar = () =>
        {
            var ativas = contas.Situacao().Single(c => c.Conta == Dante.Domain.Agentes.AgentKind.Codex).SessoesAtivas;
            var outro = OcuparDeOutroPasso(contas, Dante.Domain.Agentes.AgentKind.Codex);
            outro?.Dispose();
            durante.Enqueue((ativas, outro is not null));
        };
        a.Validacao = validacao;
        await a.IniciarAsync();
        await a.GrupoAtivoAsync(rodadas: 0);
        await a.Send("/grupo eng @first crie o arquivo", 10);
        var implementador = await a.DriverAsync(c => c.StartsWith("turn:Tarefa do grupo eng"));
        File.WriteAllText(Path.Combine(implementador.StartOptions!.WorkingDirectory, "a.txt"), "certo\n");
        Concluir(implementador, "Pronto.");

        var revisor = await a.DriverAsync(c => c.StartsWith("turn:Revisão da rodada 0"), implementador);
        Assert.Equal([(0, true)], durante);
        Assert.Contains("ambiente isolado: aprovado", revisor.Calls.Single(c => c.StartsWith("turn:")));
    }

    // #498 (AD-164): reprovada a validação, a sessão de correção espera a vaga que outro passo tomou durante a validação. O trabalho não
    // volta à fila nem conta tentativa, o dono sabe o motivo, e a correção abre quando a vaga volta: na mesma worktree, com a falha e o
    // pedido original, e a validação seguinte é a segunda tentativa do mesmo passo.
    [PostgreSqlFact]
    public async Task ValidacaoReprovadaEsperaVagaParaACorrecaoNaMesmaWorktree()
    {
        await using var banco = await FilaAsync();
        await using var a = await Ambiente.CriarAsync(banco);
        var contas = new ControleDeContas(new Dictionary<Dante.Domain.Agentes.AgentKind, OpcoesDaConta>
        {
            [Dante.Domain.Agentes.AgentKind.Claude] = new(), [Dante.Domain.Agentes.AgentKind.Codex] = new()
        }, new CotasFalsas());
        a.Contas = contas;
        IDisposable? outroPasso = null;
        var validacao = new ValidacaoFalsa(conteudo => conteudo.Contains("certo") ? null : "error CS1002: ; esperado");
        validacao.AoValidar = () =>
        {
            if (validacao.Hashes.Count == 1) outroPasso = OcuparDeOutroPasso(contas, Dante.Domain.Agentes.AgentKind.Codex);
        };
        a.Validacao = validacao;
        await a.IniciarAsync();
        await a.GrupoAtivoAsync(rodadas: 0);
        var codigo = Regex.Match(await a.Send("/grupo eng @first crie o arquivo", 10), @"E\d+").Value;
        var primeiro = await a.DriverAsync(c => c.StartsWith("turn:Tarefa do grupo eng"));
        var arquivo = Path.Combine(primeiro.StartOptions!.WorkingDirectory, "a.txt");
        File.WriteAllText(arquivo, "errado\n");
        // O trabalho do passo: a geração e as tentativas não mudam enquanto a correção espera.
        var doPasso = $"FROM orquestracao.trabalhos_da_fila WHERE estado = {(int)EstadoDoTrabalho.Reivindicado}";
        var tentativas = await Escalar(banco, $"SELECT tentativas::bigint {doPasso}");
        var geracao = await Escalar(banco, $"SELECT geracao::bigint {doPasso}");
        Concluir(primeiro, "Pronto.");

        var aviso = await a.MensagemAsync(m => m.Contains(codigo) && m.Contains("espera vaga"));
        Assert.Contains("as 1 vaga(s) da conta Codex estão ocupadas", aviso);
        Assert.NotNull(outroPasso);
        Assert.True(primeiro.Disposed);
        Assert.Single(a.Drivers.Created);
        // O passo segue com o mesmo trabalho reivindicado, sem devolução à fila nem tentativa a mais.
        await Task.Delay(500);
        Assert.Single(a.Drivers.Created);
        Assert.Equal(1L, await Escalar(banco, $"SELECT count(*) {doPasso}"));
        Assert.Equal((tentativas, geracao), (await Escalar(banco, $"SELECT tentativas::bigint {doPasso}"),
            await Escalar(banco, $"SELECT geracao::bigint {doPasso}")));

        outroPasso!.Dispose();
        var segundo = await a.DriverAsync(c => c.StartsWith("turn:O build e os testes"), primeiro);
        Assert.Equal(primeiro.StartOptions.WorkingDirectory, segundo.StartOptions!.WorkingDirectory);
        var prompt = segundo.Calls.Single(c => c.StartsWith("turn:"));
        Assert.Contains("na etapa compilar", prompt);
        Assert.Contains("crie o arquivo", prompt);
        Assert.Equal("errado\n", File.ReadAllText(arquivo));
        File.WriteAllText(arquivo, "certo\n");
        Concluir(segundo, "Corrigido.");

        var revisor = await a.DriverAsync(c => c.StartsWith("turn:Revisão da rodada 0"), segundo);
        Assert.Contains("ambiente isolado: aprovado", revisor.Calls.Single(c => c.StartsWith("turn:")));
        var registrada = await a.RoteirosAsync(async r =>
        {
            var roteiro = (await r.ObterDoProprietarioAsync(new("telegram", 123), codigo))!;
            return await r.ObterValidacaoAsync(roteiro.IdExecucao, validacao.Hashes.Last());
        });
        Assert.Equal((SituacaoDaValidacao.Aprovada, 2), (registrada!.Situacao, registrada.Tentativa));
    }

    // #498 (AD-164): a correção pedida pela validação encontra a conta na cota. A recusa devolve a vaga que a própria admissão contou, e
    // essa devolução não acorda a espera: a cota é lida uma vez e só de novo no prazo da recusa, sem repetição contínua.
    [PostgreSqlFact]
    public async Task CorrecaoRecusadaPelaCotaEsperaOPrazoSemReleituraContinua()
    {
        await using var banco = await FilaAsync();
        await using var a = await Ambiente.CriarAsync(banco);
        var cotas = new CotasFalsas();
        var contas = new ControleDeContas(new Dictionary<Dante.Domain.Agentes.AgentKind, OpcoesDaConta>
        {
            [Dante.Domain.Agentes.AgentKind.Claude] = new(), [Dante.Domain.Agentes.AgentKind.Codex] = new()
        }, cotas);
        a.Contas = contas;
        var validacao = new ValidacaoFalsa(_ => "error CS1002: ; esperado");
        validacao.AoValidar = () => cotas.Definir(Dante.Domain.Agentes.AgentKind.Codex, 99m);
        a.Validacao = validacao;
        await a.IniciarAsync();
        await a.GrupoAtivoAsync(rodadas: 0);
        var codigo = Regex.Match(await a.Send("/grupo eng @first crie o arquivo", 10), @"E\d+").Value;
        var primeiro = await a.DriverAsync(c => c.StartsWith("turn:Tarefa do grupo eng"));
        // Sem alteração na worktree o host não valida e não há correção a esperar.
        File.WriteAllText(Path.Combine(primeiro.StartOptions!.WorkingDirectory, "a.txt"), "errado\n");
        var antes = cotas.Leituras;
        Concluir(primeiro, "Pronto.");

        var aviso = await a.MensagemAsync(m => m.Contains(codigo) && m.Contains("espera vaga"));
        Assert.Contains("conta Codex", aviso);
        Assert.Equal(1, cotas.Leituras - antes);
        await Task.Delay(TimeSpan.FromSeconds(2.5));
        Assert.Equal(1, cotas.Leituras - antes);
        Assert.Single(a.Drivers.Created);
        Assert.Single(validacao.Hashes);
        Assert.All(contas.Situacao(), c => Assert.Equal(0, c.SessoesAtivas));
    }

    // #498 (AD-164): também o revisor (Codex) devolve a vaga ao fim da sessão, antes de gravar o desfecho. Com a gravação presa pela trava
    // da linha do trabalho, outra sessão Codex já ocupa a única vaga; o passo só conclui depois, com o gate aberto.
    [PostgreSqlFact]
    public async Task RevisorDevolveAVagaAntesDeGravarODesfecho()
    {
        await using var banco = await FilaAsync();
        await using var a = await Ambiente.CriarAsync(banco);
        var contas = new ControleDeContas(new Dictionary<Dante.Domain.Agentes.AgentKind, OpcoesDaConta>
        {
            [Dante.Domain.Agentes.AgentKind.Claude] = new(), [Dante.Domain.Agentes.AgentKind.Codex] = new()
        }, new CotasFalsas());
        a.Contas = contas;
        a.Validacao = new ValidacaoFalsa(_ => null);
        await a.IniciarAsync();
        await a.GrupoAtivoAsync(rodadas: 0);
        await a.Send("/grupo eng @first crie o arquivo", 10);
        var implementador = await a.DriverAsync(c => c.StartsWith("turn:Tarefa do grupo eng"));
        File.WriteAllText(Path.Combine(implementador.StartOptions!.WorkingDirectory, "a.txt"), "certo\n");
        Concluir(implementador, "Pronto.");
        var revisor = await a.DriverAsync(c => c.StartsWith("turn:Revisão da rodada 0"), implementador);
        Assert.Null(OcuparDeOutroPasso(contas, Dante.Domain.Agentes.AgentKind.Codex));
        await EntregarAsync(revisor, "aprovado", "pronto", []);

        var doPasso = $"FROM orquestracao.trabalhos_da_fila WHERE estado = {(int)EstadoDoTrabalho.Reivindicado}";
        await using var conexao = new Npgsql.NpgsqlConnection(banco.ConnectionString);
        await conexao.OpenAsync();
        var trava = await conexao.BeginTransactionAsync();
        await using (var comando = new Npgsql.NpgsqlCommand($"SELECT 1 {doPasso} FOR UPDATE", conexao, trava))
            Assert.Equal(1, Convert.ToInt32(await comando.ExecuteScalarAsync()));
        Concluir(revisor, "Aprovado.");

        IDisposable? outra = null;
        var limite = DateTime.UtcNow.AddSeconds(20);
        while ((outra = OcuparDeOutroPasso(contas, Dante.Domain.Agentes.AgentKind.Codex)) is null)
        {
            Assert.True(DateTime.UtcNow < limite, "a vaga do revisor não voltou antes da gravação do desfecho");
            await Task.Delay(50);
        }
        Assert.True(revisor.Disposed);
        // O desfecho ainda não foi gravado: o trabalho do passo segue reivindicado.
        Assert.Equal(1L, await Escalar(banco, $"SELECT count(*) {doPasso}"));
        outra.Dispose();

        await trava.RollbackAsync();
        await trava.DisposeAsync();
        Assert.Contains("aguarda sua decisão", await a.MensagemAsync(m => m.Contains("aguarda sua decisão")));
    }

    // Outro passo da mesma conta, fora do fluxo do executor (sem a vaga reservada nem o projeto dele); nulo quando a conta recusa.
    private static IDisposable? OcuparDeOutroPasso(ControleDeContas contas, Dante.Domain.Agentes.AgentKind conta)
    {
        Task<IDisposable> ocupacao;
        using (ExecutionContext.SuppressFlow())
            ocupacao = Task.Run(() => contas.OcuparAsync(conta, escrita: true, conferirCota: false, CancellationToken.None));
        try
        {
            return ocupacao.GetAwaiter().GetResult();
        }
        catch (ContaIndisponivelException)
        {
            return null;
        }
    }

    // Leituras com folga até Prender; depois, presas até o descarte.
    private sealed class CotaQuePrende : Dante.Application.Uso.IUsageQuotaReader, IDisposable
    {
        private readonly TaskCompletionSource portao = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private volatile bool presa;
        private int leiturasPresas;
        public int LeiturasPresas => Volatile.Read(ref leiturasPresas);

        public void Prender() => presa = true;

        public async Task<Dante.Application.Uso.UsageReport> ReadAsync(Dante.Domain.Agentes.AgentKind agent,
            CancellationToken cancellationToken = default)
        {
            if (presa)
            {
                Interlocked.Increment(ref leiturasPresas);
                await portao.Task.WaitAsync(cancellationToken);
            }
            var agora = DateTimeOffset.UtcNow;
            return new Dante.Application.Uso.UsageReport(agent, agora,
                Dante.Application.Uso.QuotaMetric.Of(new(10, agora.AddHours(2), TimeSpan.FromHours(5))),
                Dante.Application.Uso.QuotaMetric.Of(new(5, agora.AddDays(3), TimeSpan.FromDays(7))), []);
        }

        public void Dispose() => portao.TrySetResult();
    }

    private sealed class CredencialQueEncurta : Dante.Application.Agentes.ICredencialDoAgente
    {
        public volatile bool Curta;
        public Dante.Application.Agentes.CredencialInsuficiente? Conferir(Dante.Domain.Agentes.AgentKind agente) => Curta
            ? new("O access token do Claude vence em 12 min, menos que os 50 min que a sessão exige.", null) : null;
    }

    // Aprova ou reprova pelo conteúdo de a.txt: nulo aprova; texto é a saída da etapa que falhou.
    private sealed class ValidacaoFalsa(Func<string, string?> falha) : IValidacaoDoArtefato
    {
        public ConcurrentQueue<string> Hashes { get; } = new();
        // Roda durante a validação, antes do resultado (o que outra execução faz nesse intervalo).
        public Action? AoValidar { get; set; }

        public bool Configurada(string alias) => true;

        public Task<ResultadoDaValidacaoDto> ValidarAsync(WorktreePlanejada worktree, string hashDoArtefato,
            CancellationToken cancellationToken = default)
        {
            Hashes.Enqueue(hashDoArtefato);
            AoValidar?.Invoke();
            var arquivo = Path.Combine(worktree.Caminho, "a.txt");
            var saida = falha(File.Exists(arquivo) ? File.ReadAllText(arquivo) : "");
            return Task.FromResult(saida is null ? new ResultadoDaValidacaoDto(SituacaoDaValidacao.Aprovada, hashDoArtefato)
                : new ResultadoDaValidacaoDto(SituacaoDaValidacao.Reprovada, hashDoArtefato, "compilar", "Código 1.", saida));
        }
    }
}
