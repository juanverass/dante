using System.Collections.Concurrent;
using System.Text.RegularExpressions;
using Dante.Application.Execucoes;
using Dante.Domain.Agentes;
using Dante.Domain.Execucoes;
using Dante.Domain.Grupos;
using Dante.Worker.Sessions;
using static Dante.Tests.FilaDuravelPostgreSqlTests;

namespace Dante.Tests;

// #496 (AD-162) de ponta a ponta: o passo de escrita que termina sem alterar a worktree não vai ao revisor. Uma sessão nova do mesmo
// agente ouve que nada mudou, uma vez por passo; ainda sem alteração, a execução para com o motivo, sem etapa de revisão, e a esteira
// a recupera como retomada da escrita.
public sealed partial class RoteiroPelaFilaEndToEndTests
{
    private const string SemAlteracaoNaImplementacao = "turn:A sessão anterior deste passo terminou sem nenhuma alteração na worktree";
    private const string SemAlteracaoNaCorrecao = "turn:A sessão anterior deste passo terminou sem alterar a worktree desde a revisão";
    private const string CorrecaoPelaValidacao = "turn:O build e os testes";

    [PostgreSqlFact]
    public async Task ImplementadorQueNaoAlteraNadaEhChamadoDeNovoUmaVezESegueParaValidacaoERevisao()
    {
        await using var banco = await FilaAsync();
        await using var a = await Ambiente.CriarAsync(banco);
        var validacao = new ValidacaoFalsa(_ => null);
        a.Validacao = validacao;
        await a.IniciarAsync();
        await a.GrupoAtivoAsync(rodadas: 0);
        await a.Send("/grupo eng @first crie o arquivo", 10);

        var primeiro = await a.DriverAsync(c => c.StartsWith("turn:Tarefa do grupo eng"));
        Concluir(primeiro, "Nada a fazer.");
        var segundo = await a.DriverAsync(c => c.StartsWith(SemAlteracaoNaImplementacao), primeiro);
        Assert.True(primeiro.Disposed);
        Assert.Equal(primeiro.StartOptions!.WorkingDirectory, segundo.StartOptions!.WorkingDirectory);
        Assert.Equal(primeiro.StartOptions.Profile, segundo.StartOptions.Profile);
        var prompt = segundo.Calls.Single(c => c.StartsWith("turn:"));
        // O pedido original vai junto, e a saída honesta (explicar por que nada muda) é oferecida.
        Assert.Contains("crie o arquivo", prompt);
        Assert.Contains("explique por escrito", prompt);
        // Nada foi validado enquanto a worktree estava vazia.
        Assert.Empty(validacao.Hashes);
        File.WriteAllText(Path.Combine(segundo.StartOptions.WorkingDirectory, "a.txt"), "feito\n");
        Concluir(segundo, "Feito.");

        var revisor = await a.DriverAsync(c => c.StartsWith("turn:Revisão da rodada 0"), segundo);
        Assert.Contains("a.txt", revisor.Calls.Single(c => c.StartsWith("turn:")));
        Assert.Contains("ambiente isolado: aprovado", revisor.Calls.Single(c => c.StartsWith("turn:")));
        Assert.Single(validacao.Hashes);
        Assert.Equal(3, a.Drivers.Created.Count);
    }

    // #496 com #498 (AD-162, AD-164): a sessão que pede o trabalho não alterado ocupa a vaga como a de correção e a devolve ao terminar.
    // Com uma vaga Codex, outro passo da mesma conta a ocupa durante a validação no host que vem depois dela.
    [PostgreSqlFact]
    public async Task SessaoQuePedeOTrabalhoDevolveAVagaAntesDaValidacao()
    {
        await using var banco = await FilaAsync();
        await using var a = await Ambiente.CriarAsync(banco);
        var contas = new ControleDeContas(new Dictionary<AgentKind, OpcoesDaConta>
        {
            [AgentKind.Claude] = new(), [AgentKind.Codex] = new()
        }, new CotasFalsas());
        a.Contas = contas;
        var durante = new ConcurrentQueue<(int Ativas, bool Ocupou)>();
        var validacao = new ValidacaoFalsa(_ => null);
        validacao.AoValidar = () =>
        {
            var ativas = contas.Situacao().Single(c => c.Conta == AgentKind.Codex).SessoesAtivas;
            var outro = OcuparDeOutroPasso(contas, AgentKind.Codex);
            outro?.Dispose();
            durante.Enqueue((ativas, outro is not null));
        };
        a.Validacao = validacao;
        await a.IniciarAsync();
        await a.GrupoAtivoAsync(rodadas: 0);
        await a.Send("/grupo eng @first crie o arquivo", 10);

        var primeiro = await a.DriverAsync(c => c.StartsWith("turn:Tarefa do grupo eng"));
        Concluir(primeiro, "Nada a fazer.");
        var segundo = await a.DriverAsync(c => c.StartsWith(SemAlteracaoNaImplementacao), primeiro);
        File.WriteAllText(Path.Combine(segundo.StartOptions!.WorkingDirectory, "a.txt"), "feito\n");
        Concluir(segundo, "Feito.");

        var revisor = await a.DriverAsync(c => c.StartsWith("turn:Revisão da rodada 0"), segundo);
        Assert.Equal([(0, true)], durante);
        Assert.Contains("ambiente isolado: aprovado", revisor.Calls.Single(c => c.StartsWith("turn:")));
    }

    [PostgreSqlFact]
    public async Task ImplementadorQueNaoAlteraNadaDuasVezesNaoVaiAoRevisorEParaComOMotivo()
    {
        await using var banco = await FilaAsync();
        await using var a = await Ambiente.CriarAsync(banco);
        await a.IniciarAsync();
        await a.GrupoAtivoAsync(rodadas: 1);
        var codigo = Regex.Match(await a.Send("/grupo eng @first crie o arquivo", 10), @"E\d+").Value;

        var primeiro = await a.DriverAsync(c => c.StartsWith("turn:Tarefa do grupo eng"));
        var pasta = primeiro.StartOptions!.WorkingDirectory;
        Concluir(primeiro, "Nada a fazer.");
        var segundo = await a.DriverAsync(c => c.StartsWith(SemAlteracaoNaImplementacao), primeiro);
        Concluir(segundo, "Continuo achando que nada precisa mudar.");

        var aviso = await a.MensagemAsync(m => m.Contains(codigo) && m.Contains("falhou"));
        Assert.Contains(RoteirosAppService.ErroSemAlteracao, aviso);
        var execucao = await ExecucaoAsync(a.Provider, long.Parse(codigo[1..]));
        Assert.Equal(EstadoDaExecucao.Falhou, execucao.Estado);
        Assert.Contains(RoteirosAppService.ErroSemAlteracao, execucao.Erro);
        Assert.True(RoteirosAppService.FalhaDeEscritaRecuperavel(execucao.Erro));
        // Nenhuma etapa de revisão, nenhum veredito, nenhuma terceira sessão.
        Assert.Equal(0L, await Escalar(banco,
            $"SELECT count(*) FROM orquestracao.etapas_da_execucao WHERE passo = {(int)TipoDePassoDoRoteiro.Revisar}"));
        Assert.Empty(await a.VereditosAsync(codigo));
        Assert.Equal(2, a.Drivers.Created.Count);
        Assert.All(a.Drivers.Created, d => Assert.True(d.Disposed));
        // A limpeza preserva a worktree vazia: é dela que a retomada da escrita continua.
        await EsperarAsync(banco, "SELECT count(*) FROM orquestracao.reservas_de_worktree " +
            $"WHERE estado = {(int)EstadoDaReservaDeWorktree.Preservada}", 1);
        Assert.True(Directory.Exists(pasta));
    }

    // A correção pedida pelo revisor recebe o mesmo tratamento: sem alteração desde o que o revisor leu, não volta à revisão.
    [PostgreSqlFact]
    public async Task CorrecaoQueNaoAlteraNadaDuasVezesNaoVoltaAoRevisor()
    {
        await using var banco = await FilaAsync();
        await using var a = await Ambiente.CriarAsync(banco);
        await a.IniciarAsync();
        await a.GrupoAtivoAsync(rodadas: 2);
        var codigo = Regex.Match(await a.Send("/grupo eng @first crie o arquivo", 10), @"E\d+").Value;
        var implementador = await a.DriverAsync(c => c.StartsWith("turn:Tarefa do grupo eng"));
        var arquivo = Path.Combine(implementador.StartOptions!.WorkingDirectory, "a.txt");
        File.WriteAllText(arquivo, "a\n");
        Concluir(implementador, "Feito.");
        var revisor = await a.DriverAsync(c => c.StartsWith("turn:Revisão da rodada 0"), implementador);
        await EntregarAsync(revisor, "requer_correcoes", "falta b", ["acrescente b"]);
        Concluir(revisor, "ok");

        var corretor = await a.DriverAsync(c => c.StartsWith("turn:Rodada de correção 1"), revisor);
        // Reescrever o mesmo conteúdo não é alteração: o hash é o que o revisor leu.
        File.WriteAllText(arquivo, "a\n");
        Concluir(corretor, "Feito.");
        var outra = await a.DriverAsync(c => c.StartsWith(SemAlteracaoNaCorrecao), corretor);
        Assert.Equal(corretor.StartOptions!.WorkingDirectory, outra.StartOptions!.WorkingDirectory);
        Assert.Contains("acrescente b", outra.Calls.Single(c => c.StartsWith("turn:")));
        Concluir(outra, "Feito.");

        Assert.Contains(RoteirosAppService.ErroSemAlteracao, await a.MensagemAsync(m => m.Contains(codigo) && m.Contains("falhou")));
        var execucao = await ExecucaoAsync(a.Provider, long.Parse(codigo[1..]));
        Assert.Equal(EstadoDaExecucao.Falhou, execucao.Estado);
        Assert.Contains("desde a revisão", execucao.Erro);
        Assert.Equal(1L, await Escalar(banco,
            $"SELECT count(*) FROM orquestracao.etapas_da_execucao WHERE passo = {(int)TipoDePassoDoRoteiro.Revisar}"));
        Assert.Single(await a.VereditosAsync(codigo));
        Assert.Equal(4, a.Drivers.Created.Count);
        Assert.Equal("a\n", File.ReadAllText(arquivo));
    }

    // Corrigir que apaga todo o diff não passa por ter mudado o hash: a worktree vazia não tem o que revisar, em qualquer passo.
    [PostgreSqlFact]
    public async Task CorrecaoQueApagaTodoODiffDuasVezesNaoVoltaAoRevisor()
    {
        await using var banco = await FilaAsync();
        await using var a = await Ambiente.CriarAsync(banco);
        await a.IniciarAsync();
        await a.GrupoAtivoAsync(rodadas: 2);
        var codigo = Regex.Match(await a.Send("/grupo eng @first crie o arquivo", 10), @"E\d+").Value;
        var implementador = await a.DriverAsync(c => c.StartsWith("turn:Tarefa do grupo eng"));
        var arquivo = Path.Combine(implementador.StartOptions!.WorkingDirectory, "a.txt");
        File.WriteAllText(arquivo, "a\n");
        Concluir(implementador, "Feito.");
        var revisor = await a.DriverAsync(c => c.StartsWith("turn:Revisão da rodada 0"), implementador);
        await EntregarAsync(revisor, "requer_correcoes", "falta b", ["acrescente b"]);
        Concluir(revisor, "ok");

        var corretor = await a.DriverAsync(c => c.StartsWith("turn:Rodada de correção 1"), revisor);
        File.Delete(arquivo);
        Concluir(corretor, "Apaguei.");
        var outra = await a.DriverAsync(c => c.StartsWith(SemAlteracaoNaImplementacao), corretor);
        var prompt = outra.Calls.Single(c => c.StartsWith("turn:"));
        Assert.Contains("Faça agora a correção pedida abaixo", prompt);
        Assert.Contains("acrescente b", prompt);
        Concluir(outra, "Nada a entregar.");

        Assert.Contains(RoteirosAppService.ErroSemAlteracao, await a.MensagemAsync(m => m.Contains(codigo) && m.Contains("falhou")));
        var execucao = await ExecucaoAsync(a.Provider, long.Parse(codigo[1..]));
        Assert.Equal(EstadoDaExecucao.Falhou, execucao.Estado);
        Assert.True(RoteirosAppService.FalhaDeEscritaRecuperavel(execucao.Erro));
        Assert.Equal(1L, await Escalar(banco,
            $"SELECT count(*) FROM orquestracao.etapas_da_execucao WHERE passo = {(int)TipoDePassoDoRoteiro.Revisar}"));
        Assert.Single(await a.VereditosAsync(codigo));
        Assert.Equal(4, a.Drivers.Created.Count);
    }

    // A correção pela validação também é conferida: a sessão que apaga o diff ainda tem a repetição do passo, se não foi usada, e o
    // trabalho que ela entrega volta a ser validado antes da revisão.
    [PostgreSqlFact]
    public async Task CorrecaoPelaValidacaoQueApagaODiffPedeOTrabalhoDeNovoAntesDaRevisao()
    {
        await using var banco = await FilaAsync();
        await using var a = await Ambiente.CriarAsync(banco);
        var validacao = new ValidacaoFalsa(conteudo => conteudo.Contains("certo") ? null : "error CS1002");
        a.Validacao = validacao;
        await a.IniciarAsync();
        await a.GrupoAtivoAsync(rodadas: 0);
        await a.Send("/grupo eng @first crie o arquivo", 10);

        var primeiro = await a.DriverAsync(c => c.StartsWith("turn:Tarefa do grupo eng"));
        var arquivo = Path.Combine(primeiro.StartOptions!.WorkingDirectory, "a.txt");
        File.WriteAllText(arquivo, "errado\n");
        Concluir(primeiro, "Pronto.");
        var segundo = await a.DriverAsync(c => c.StartsWith(CorrecaoPelaValidacao), primeiro);
        File.Delete(arquivo);
        Concluir(segundo, "Apaguei.");
        var terceiro = await a.DriverAsync(c => c.StartsWith(SemAlteracaoNaImplementacao), segundo);
        Assert.Single(validacao.Hashes);
        File.WriteAllText(arquivo, "certo\n");
        Concluir(terceiro, "Feito.");

        var revisor = await a.DriverAsync(c => c.StartsWith("turn:Revisão da rodada 0"), terceiro);
        Assert.Contains("ambiente isolado: aprovado", revisor.Calls.Single(c => c.StartsWith("turn:")));
        Assert.Equal(2, validacao.Hashes.Count);
        Assert.Equal(4, a.Drivers.Created.Count);
    }

    // Com a repetição já usada no passo, a correção pela validação que apaga o diff encerra o passo antes do revisor.
    [PostgreSqlFact]
    public async Task CorrecaoPelaValidacaoQueApagaODiffComARepeticaoUsadaNaoVaiAoRevisor()
    {
        await using var banco = await FilaAsync();
        await using var a = await Ambiente.CriarAsync(banco);
        a.Validacao = new ValidacaoFalsa(conteudo => conteudo.Contains("certo") ? null : "error CS1002");
        await a.IniciarAsync();
        await a.GrupoAtivoAsync(rodadas: 1);
        var codigo = Regex.Match(await a.Send("/grupo eng @first crie o arquivo", 10), @"E\d+").Value;

        var primeiro = await a.DriverAsync(c => c.StartsWith("turn:Tarefa do grupo eng"));
        var arquivo = Path.Combine(primeiro.StartOptions!.WorkingDirectory, "a.txt");
        Concluir(primeiro, "Nada a fazer.");
        var segundo = await a.DriverAsync(c => c.StartsWith(SemAlteracaoNaImplementacao), primeiro);
        File.WriteAllText(arquivo, "errado\n");
        Concluir(segundo, "Pronto.");
        var terceiro = await a.DriverAsync(c => c.StartsWith(CorrecaoPelaValidacao), segundo);
        File.Delete(arquivo);
        Concluir(terceiro, "Apaguei.");

        Assert.Contains(RoteirosAppService.ErroSemAlteracao, await a.MensagemAsync(m => m.Contains(codigo) && m.Contains("falhou")));
        var execucao = await ExecucaoAsync(a.Provider, long.Parse(codigo[1..]));
        Assert.Equal(EstadoDaExecucao.Falhou, execucao.Estado);
        Assert.True(RoteirosAppService.FalhaDeEscritaRecuperavel(execucao.Erro));
        Assert.Equal(0L, await Escalar(banco,
            $"SELECT count(*) FROM orquestracao.etapas_da_execucao WHERE passo = {(int)TipoDePassoDoRoteiro.Revisar}"));
        Assert.Empty(await a.VereditosAsync(codigo));
        Assert.Equal(3, a.Drivers.Created.Count);
    }

    // Na correção pedida pelo revisor, voltar pela validação ao conteúdo exato que o revisor leu também é sem alteração; com a
    // repetição usada, o passo falha sem voltar à revisão.
    [PostgreSqlFact]
    public async Task CorrecaoQueVoltaAoConteudoRevisadoPelaValidacaoNaoVoltaAoRevisor()
    {
        await using var banco = await FilaAsync();
        await using var a = await Ambiente.CriarAsync(banco);
        a.Validacao = new ValidacaoFalsa(conteudo => conteudo.Contains("errado") ? "error CS1002" : null);
        await a.IniciarAsync();
        await a.GrupoAtivoAsync(rodadas: 2);
        var codigo = Regex.Match(await a.Send("/grupo eng @first crie o arquivo", 10), @"E\d+").Value;
        var implementador = await a.DriverAsync(c => c.StartsWith("turn:Tarefa do grupo eng"));
        var arquivo = Path.Combine(implementador.StartOptions!.WorkingDirectory, "a.txt");
        File.WriteAllText(arquivo, "a\n");
        Concluir(implementador, "Feito.");
        var revisor = await a.DriverAsync(c => c.StartsWith("turn:Revisão da rodada 0"), implementador);
        await EntregarAsync(revisor, "requer_correcoes", "falta b", ["acrescente b"]);
        Concluir(revisor, "ok");

        var corretor = await a.DriverAsync(c => c.StartsWith("turn:Rodada de correção 1"), revisor);
        Concluir(corretor, "Nada a corrigir.");
        var outra = await a.DriverAsync(c => c.StartsWith(SemAlteracaoNaCorrecao), corretor);
        File.WriteAllText(arquivo, "errado\n");
        Concluir(outra, "Feito.");
        var pelaValidacao = await a.DriverAsync(c => c.StartsWith(CorrecaoPelaValidacao), outra);
        File.WriteAllText(arquivo, "a\n");
        Concluir(pelaValidacao, "Voltei.");

        Assert.Contains(RoteirosAppService.ErroSemAlteracao, await a.MensagemAsync(m => m.Contains(codigo) && m.Contains("falhou")));
        var execucao = await ExecucaoAsync(a.Provider, long.Parse(codigo[1..]));
        Assert.Equal(EstadoDaExecucao.Falhou, execucao.Estado);
        Assert.Contains("desde a revisão", execucao.Erro);
        Assert.Equal(1L, await Escalar(banco,
            $"SELECT count(*) FROM orquestracao.etapas_da_execucao WHERE passo = {(int)TipoDePassoDoRoteiro.Revisar}"));
        Assert.Single(await a.VereditosAsync(codigo));
        Assert.Equal(5, a.Drivers.Created.Count);
    }

    // A conta fechada antes da repetição pedida depois de uma correção pela validação também segura a sessão.
    [PostgreSqlFact]
    public async Task CorrecaoPelaValidacaoQueApagaODiffComCredencialCurtaNaoAbreOutraSessao()
    {
        await using var banco = await FilaAsync();
        await using var a = await Ambiente.CriarAsync(banco);
        var credencial = new CredencialQueEncurta();
        a.Contas = new ControleDeContas(new Dictionary<AgentKind, OpcoesDaConta>
        {
            [AgentKind.Claude] = new(), [AgentKind.Codex] = new()
        }, new CotasFalsas(), credencial);
        a.Validacao = new ValidacaoFalsa(conteudo => conteudo.Contains("certo") ? null : "error CS1002");
        await a.IniciarAsync();
        await a.GrupoAtivoAsync(rodadas: 0);
        var codigo = Regex.Match(await a.Send("/grupo eng @first crie o arquivo", 10), @"E\d+").Value;
        var primeiro = await a.DriverAsync(c => c.StartsWith("turn:Tarefa do grupo eng"));
        var arquivo = Path.Combine(primeiro.StartOptions!.WorkingDirectory, "a.txt");
        File.WriteAllText(arquivo, "errado\n");
        Concluir(primeiro, "Pronto.");
        var segundo = await a.DriverAsync(c => c.StartsWith(CorrecaoPelaValidacao), primeiro);
        File.Delete(arquivo);
        credencial.Curta = true;
        Concluir(segundo, "Apaguei.");

        await a.MensagemAsync(m => m.Contains(codigo) && m.Contains("falhou"));
        var execucao = await ExecucaoAsync(a.Provider, long.Parse(codigo[1..]));
        Assert.Equal(EstadoDaExecucao.Falhou, execucao.Estado);
        Assert.True(FimDeSessaoRecuperavel.Parece(execucao.Erro));
        Assert.Equal(2, a.Drivers.Created.Count);
    }

    // As regras de conta do laço valem para a sessão que pediria o trabalho: com a credencial curta, ela não é aberta.
    [PostgreSqlFact]
    public async Task SemAlteracaoComCredencialCurtaNaoAbreOutraSessao()
    {
        await using var banco = await FilaAsync();
        await using var a = await Ambiente.CriarAsync(banco);
        var credencial = new CredencialQueEncurta();
        a.Contas = new ControleDeContas(new Dictionary<AgentKind, OpcoesDaConta>
        {
            [AgentKind.Claude] = new(), [AgentKind.Codex] = new()
        }, new CotasFalsas(), credencial);
        await a.IniciarAsync();
        await a.GrupoAtivoAsync(rodadas: 0);
        var codigo = Regex.Match(await a.Send("/grupo eng @first crie o arquivo", 10), @"E\d+").Value;
        var unica = await a.DriverAsync(c => c.StartsWith("turn:Tarefa do grupo eng"));
        credencial.Curta = true;
        Concluir(unica, "Nada a fazer.");

        await a.MensagemAsync(m => m.Contains(codigo) && m.Contains("falhou"));
        var execucao = await ExecucaoAsync(a.Provider, long.Parse(codigo[1..]));
        Assert.Equal(EstadoDaExecucao.Falhou, execucao.Estado);
        Assert.True(FimDeSessaoRecuperavel.Parece(execucao.Erro));
        Assert.Single(a.Drivers.Created);
    }

    // E com a conta fechada pelo limite do provider, recebido por qualquer execução durante o turno.
    [PostgreSqlFact]
    public async Task SemAlteracaoComAContaSaturadaNaoAbreOutraSessao()
    {
        await using var banco = await FilaAsync();
        await using var a = await Ambiente.CriarAsync(banco);
        var contas = new ControleDeContas(new Dictionary<AgentKind, OpcoesDaConta>
        {
            [AgentKind.Claude] = new(4), [AgentKind.Codex] = new(4)
        }, new CotasFalsas());
        a.Contas = contas;
        await a.IniciarAsync();
        await a.GrupoAtivoAsync(rodadas: 0);
        var codigo = Regex.Match(await a.Send("/grupo eng @first crie o arquivo", 10), @"E\d+").Value;
        var unica = await a.DriverAsync(c => c.StartsWith("turn:Tarefa do grupo eng"));
        foreach (var conta in new[] { AgentKind.Claude, AgentKind.Codex }) _ = contas.RegistrarLimiteAsync(conta, CancellationToken.None);
        Concluir(unica, "Nada a fazer.");

        await a.MensagemAsync(m => m.Contains(codigo) && m.Contains("falhou"));
        var execucao = await ExecucaoAsync(a.Provider, long.Parse(codigo[1..]));
        Assert.Equal(EstadoDaExecucao.Falhou, execucao.Estado);
        Assert.True(ErroDeLimiteDoProvedor.Parece(execucao.Erro));
        Assert.Single(a.Drivers.Created);
    }

    // Na esteira: sem limite de retomadas, a Issue encerra com o motivo à vista (o que o painel mostra); com limite, a esteira a reabre
    // e a mesma execução continua na mesma worktree e rodada, e só então a revisão começa.
    [PostgreSqlFact]
    public async Task EsteiraMostraOMotivoERetomaAEscritaSemGastarRodadaDeRevisao()
    {
        await using var banco = await FilaAsync();
        await using var e = await EsteiraDeTeste.CriarAsync(banco);
        e.Issue(7, "Sem alteração");
        var autorizacao = await e.AutorizarAsync();
        async Task<IssueDaEsteiraDto> Sete() => (await e.IssuesAsync(autorizacao)).Single(i => i.Issue == 7);
        var (primeira, pasta) = await NadaDuasVezesAsync();
        await e.AteAsync(async () => (await Sete()).Estado == EstadoDaIssueDaEsteira.Encerrada);
        Assert.Contains(RoteirosAppService.ErroSemAlteracao, (await Sete()).Motivo);
        Assert.Empty(e.Revisando());
        Assert.True(Directory.Exists(pasta));

        e.Limites = new(RetomadasDeEscrita: 1);
        await e.AteAsync(() => e.Implementando().Any(d => d != primeira));
        var retomada = e.Implementando().Single(d => d != primeira);
        Assert.Equal(pasta, retomada.StartOptions!.WorkingDirectory);
        Assert.Contains("Retomada: a sessão anterior", retomada.Calls.Single(c => c.StartsWith("turn:")));
        Assert.Empty(e.Revisando());
        File.WriteAllText(Path.Combine(pasta, "a.txt"), "enfim\n");
        Concluir(retomada, "Feito.");
        await e.AteAsync(() => e.Revisando().Length == 1);
        Assert.StartsWith("turn:Revisão da rodada 0", e.Revisando().Single().Calls.Single(c => c.StartsWith("turn:")));
        await e.RevisarAsync("aprovado", "ok");
        await e.AteAsync(() => e.GitHub.Prs.Count == 1);
        await e.AteAsync(async () => (await Sete()).Estado == EstadoDaIssueDaEsteira.Entregue);
        Assert.Equal(1L, await EventosAsync(banco, TipoDeEventoDeOrquestracao.EscritaRetomada));
        Assert.Equal(1L, await Escalar(banco,
            $"SELECT count(*) FROM orquestracao.etapas_da_execucao WHERE passo = {(int)TipoDePassoDoRoteiro.Revisar}"));

        async Task<(FakeSessionDriver Primeira, string Pasta)> NadaDuasVezesAsync()
        {
            await e.AteAsync(() => e.Implementando().Length == 1);
            var inicio = e.Implementando().Single();
            Concluir(inicio, "Nada a fazer.");
            await e.AteAsync(() => SemAlteracao().Length == 1);
            var outra = SemAlteracao().Single();
            Assert.Equal(inicio.StartOptions!.WorkingDirectory, outra.StartOptions!.WorkingDirectory);
            Concluir(outra, "Nada a fazer.");
            await e.AteAsync(() => outra.Disposed);
            return (inicio, inicio.StartOptions.WorkingDirectory);
        }

        FakeSessionDriver[] SemAlteracao() => e.A.Drivers.Created
            .Where(d => !d.Disposed && d.Calls.Any(c => c.StartsWith(SemAlteracaoNaImplementacao))).ToArray();
    }
}
