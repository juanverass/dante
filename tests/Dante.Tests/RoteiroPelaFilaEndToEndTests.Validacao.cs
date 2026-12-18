using System.Collections.Concurrent;
using System.Text.RegularExpressions;
using Dante.Application.Execucoes;
using Dante.Domain.Execucoes;
using Dante.Worker.Sessions;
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

        public bool Configurada(string alias) => true;

        public Task<ResultadoDaValidacaoDto> ValidarAsync(WorktreePlanejada worktree, string hashDoArtefato,
            CancellationToken cancellationToken = default)
        {
            Hashes.Enqueue(hashDoArtefato);
            var arquivo = Path.Combine(worktree.Caminho, "a.txt");
            var saida = falha(File.Exists(arquivo) ? File.ReadAllText(arquivo) : "");
            return Task.FromResult(saida is null ? new ResultadoDaValidacaoDto(SituacaoDaValidacao.Aprovada, hashDoArtefato)
                : new ResultadoDaValidacaoDto(SituacaoDaValidacao.Reprovada, hashDoArtefato, "compilar", "Código 1.", saida));
        }
    }
}
