using Dante.Application.Execucoes;
using Dante.Application.Uso;
using Dante.Domain.Agentes;
using Dante.Worker;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Dante.Tests;

// #490 (AD-157): distribuição justa dos trabalhos prontos na reivindicação, sem banco. A fila simulada reivindica como a do
// PostgreSQL (retrato com vagas provisórias, DistribuicaoDaFila e a vaga da conta mantida pelo trabalho escolhido); a ordem de chegada
// é dada por instantes explícitos, nunca por milissegundos do relógio.
public sealed class DistribuicaoDaFilaTests
{
    private static readonly DateTimeOffset Inicio = new(2026, 12, 20, 12, 0, 0, TimeSpan.Zero);
    private readonly FilaDuravelPostgreSqlTests.RelogioManual relogio = new(Inicio);

    private enum Sessao { Curta, Longa, DevolucaoLenta }

    // Uma vaga, dois projetos de fila cheia, e todos os trabalhos de @a chegaram antes dos de @b: mesmo assim os dois alternam, com
    // sessões curtas, longas (outra reivindicação no meio, que não acha vaga) e devoluções lentas (o trabalho volta com a mesma ordem
    // de chegada depois de segurar a vaga).
    [Fact]
    public void ComUmaVagaDoisProjetosAvancamAlternadamente()
    {
        var contas = Contas(claude: 1);
        var fila = new FilaSimulada(contas);
        for (var i = 0; i < 6; i++) fila.Chegar(AgentKind.Claude, "@a");
        for (var i = 0; i < 6; i++) fila.Chegar(AgentKind.Claude, "@b");
        Sessao[] roteiro = [Sessao.Curta, Sessao.Longa, Sessao.DevolucaoLenta, Sessao.Longa, Sessao.Curta, Sessao.DevolucaoLenta,
            Sessao.DevolucaoLenta, Sessao.Curta, Sessao.Longa, Sessao.Curta];
        var ordem = new List<string>();
        foreach (var sessao in roteiro)
        {
            var (trabalho, vaga) = fila.Reivindicar();
            ordem.Add(trabalho!.Projeto);
            if (sessao != Sessao.Curta)
            {
                // Com a vaga ocupada, ninguém da conta é reivindicado, e todos os que esperam veem o motivo.
                Assert.Null(fila.Reivindicar().Trabalho);
                Assert.Equal(fila.Prontos.Count, fila.Esperando.Count);
                Assert.All(fila.Esperando, e => Assert.StartsWith(ControleDeContas.AguardandoVaga, e.Motivo));
            }
            vaga!.Dispose();
            if (sessao == Sessao.DevolucaoLenta) fila.Prontos.Add(trabalho);
            else fila.Chegar(AgentKind.Claude, trabalho.Projeto);
        }
        Assert.Equal(["@a", "@b", "@a", "@b", "@a", "@b", "@a", "@b", "@a", "@b"], ordem);
        Assert.Equal(0, Ativas(contas, AgentKind.Claude));
    }

    // Com mais vagas, o projeto com menos vagas em uso na conta vem antes, ainda que tenha chegado depois.
    [Fact]
    public void ProjetoComMenosVagasEmUsoNaContaVemAntes()
    {
        var contas = Contas(claude: 3);
        var fila = new FilaSimulada(contas);
        for (var i = 0; i < 3; i++) fila.Chegar(AgentKind.Claude, "@a");
        fila.Chegar(AgentKind.Claude, "@b");
        fila.Chegar(AgentKind.Claude, "@c");
        var vagas = Enumerable.Range(0, 3).Select(_ => fila.Reivindicar()).ToArray();
        Assert.Equal(["@a", "@b", "@c"], vagas.Select(v => v.Trabalho!.Projeto));
        Assert.Null(fila.Reivindicar().Trabalho);
        foreach (var (_, vaga) in vagas) vaga!.Dispose();
    }

    // Um pedido de pessoa pronto antes de a vaga abrir passa à frente de todo contínuo da mesma conta, ainda que tenha chegado por
    // último. Com uma vaga só.
    [Fact]
    public void PedidoDePessoaPassaAFrenteDosContinuosComUmaVaga()
    {
        var contas = Contas(claude: 1);
        var fila = new FilaSimulada(contas);
        fila.Chegar(AgentKind.Claude, "@a", ClasseDoTrabalho.Continuo);
        fila.Chegar(AgentKind.Claude, "@b", ClasseDoTrabalho.Continuo);
        fila.Chegar(AgentKind.Claude, "@a", ClasseDoTrabalho.Continuo);
        var (continuo, vaga) = fila.Reivindicar();
        Assert.Equal(ClasseDoTrabalho.Continuo, continuo!.Classe);
        var pessoa = fila.Chegar(AgentKind.Claude, "@c");
        Assert.Null(fila.Reivindicar().Trabalho);
        vaga!.Dispose();
        var (proximo, outra) = fila.Reivindicar();
        Assert.Equal(pessoa, proximo);
        outra!.Dispose();
        // Sem pedido de pessoa, os contínuos voltam a progredir.
        var (seguinte, ultima) = fila.Reivindicar();
        Assert.Equal(ClasseDoTrabalho.Continuo, seguinte!.Classe);
        ultima!.Dispose();
    }

    // Com duas contas: o pedido de pessoa espera a sua conta, e o contínuo da outra conta segue enquanto isso.
    [Fact]
    public void PedidoDePessoaPassaAFrenteDosContinuosDaMesmaContaComDuasContas()
    {
        var contas = Contas(claude: 1, codex: 1);
        var fila = new FilaSimulada(contas);
        fila.Chegar(AgentKind.Claude, "@a", ClasseDoTrabalho.Continuo);
        var (rodando, vagaClaude) = fila.Reivindicar();
        Assert.Equal(AgentKind.Claude, rodando!.Conta);
        var continuoClaude = fila.Chegar(AgentKind.Claude, "@b", ClasseDoTrabalho.Continuo);
        var continuoCodex = fila.Chegar(AgentKind.Codex, "@b", ClasseDoTrabalho.Continuo);
        var pessoa = fila.Chegar(AgentKind.Claude, "@c");

        var (codex, vagaCodex) = fila.Reivindicar();
        Assert.Equal(continuoCodex, codex);
        Assert.Null(fila.Reivindicar().Trabalho);
        Assert.Contains(fila.Esperando, e => e.Id == pessoa.Id && e.Motivo.Contains("Claude"));
        vagaClaude!.Dispose();
        var (proximo, vaga) = fila.Reivindicar();
        Assert.Equal(pessoa, proximo);
        vaga!.Dispose();
        Assert.Equal(continuoClaude, fila.Reivindicar().Trabalho);
        vagaCodex!.Dispose();
    }

    // A reserva mantém vagas livres para pedidos de pessoas: o contínuo usa as demais e espera com motivo visível; sem pedido de pessoa
    // ele segue progredindo, nunca com a conta parada sem motivo.
    [Fact]
    public void ReservaGuardaVagaParaPessoasSemPararOsContinuos()
    {
        var contas = Contas(claude: 2, reservaClaude: 1);
        var fila = new FilaSimulada(contas);
        for (var i = 0; i < 3; i++) fila.Chegar(AgentKind.Claude, i % 2 == 0 ? "@a" : "@b", ClasseDoTrabalho.Continuo);
        var concluidos = 0;
        for (var volta = 0; volta < 3; volta++)
        {
            var (continuo, vaga) = fila.Reivindicar();
            Assert.Equal(ClasseDoTrabalho.Continuo, continuo!.Classe);
            Assert.Null(fila.Reivindicar().Trabalho);
            Assert.Equal(fila.Prontos.Count, fila.Esperando.Count);
            Assert.All(fila.Esperando, e => Assert.Contains("reservada(s) para pedidos de pessoas", e.Motivo));
            if (volta == 1)
            {
                // O pedido de pessoa usa a vaga reservada enquanto o contínuo roda.
                var pessoa = fila.Chegar(AgentKind.Claude, "@c");
                var (atendido, vagaDaPessoa) = fila.Reivindicar();
                Assert.Equal(pessoa, atendido);
                Assert.Null(fila.Reivindicar().Trabalho);
                Assert.Contains("vaga(s) da conta Claude estão ocupadas", Assert.Single(fila.Esperando).Motivo);
                vagaDaPessoa!.Dispose();
            }
            vaga!.Dispose();
            concluidos++;
        }
        Assert.Equal((3, 0), (concluidos, Ativas(contas, AgentKind.Claude)));
    }

    // Reivindicações concorrentes, em memória: nunca passam do limite da conta, e toda vaga provisória volta (falha, nenhum trabalho ou
    // outro trabalho escolhido).
    [Fact]
    public async Task ReivindicacoesConcorrentesNaoPassamDoLimiteNemPrendemVaga()
    {
        var contas = Contas(claude: 3, codex: 2);
        var emUso = new Dictionary<AgentKind, int> { [AgentKind.Claude] = 0, [AgentKind.Codex] = 0 };
        var maximo = new Dictionary<AgentKind, int> { [AgentKind.Claude] = 0, [AgentKind.Codex] = 0 };
        var gate = new object();
        var largada = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var tarefas = Enumerable.Range(0, 16).Select(i => Task.Run(async () =>
        {
            await largada.Task;
            for (var volta = 0; volta < 200; volta++)
            {
                using var reserva = contas.ReservarParaReivindicacao();
                Assert.All(reserva.Retrato.Contas, c => Assert.True(c.AdmitePessoa || c.Motivo is not null));
                var escolha = (i + volta) % 4;
                if (escolha == 3) continue; // nenhum trabalho
                if (escolha == 2)
                {
                    try { throw new InvalidOperationException("banco fora"); }
                    catch (InvalidOperationException) { continue; } // falha na reivindicação
                }
                var conta = escolha == 0 ? AgentKind.Claude : AgentKind.Codex;
                using var vaga = reserva.Manter(conta, $"@p{i % 3}");
                if (vaga is null) continue;
                lock (gate)
                {
                    emUso[conta]++;
                    maximo[conta] = Math.Max(maximo[conta], emUso[conta]);
                }
                await Task.Yield();
                lock (gate) emUso[conta]--;
            }
        })).ToArray();
        largada.SetResult();
        await Task.WhenAll(tarefas);
        Assert.InRange(maximo[AgentKind.Claude], 1, 3);
        Assert.InRange(maximo[AgentKind.Codex], 1, 2);
        Assert.All(contas.Situacao(), c => Assert.Equal(0, c.SessoesAtivas));
        Assert.All(contas.ReservarParaReivindicacao().Retrato.Projetos, p => Assert.Equal(0, p.EmUso));
    }

    // O executor adota a vaga reservada pela reivindicação na OcuparAsync da mesma conta: não conta duas vezes e a guarda continua.
    // Numa troca de agente (outra conta), a reservada volta na hora e a guarda ocupa a outra conta.
    [Fact]
    public async Task ExecutorAdotaAVagaReservadaETrocaDeAgenteADevolve()
    {
        var contas = Contas(claude: 1, codex: 1);
        await NoTrabalhoAsync(contas, AgentKind.Claude, async () =>
        {
            var vaga = await contas.OcuparAsync(AgentKind.Claude, false, false, default);
            Assert.Equal(1, Ativas(contas, AgentKind.Claude));
            // A segunda sessão do mesmo trabalho não tem outra vaga reservada.
            await Assert.ThrowsAsync<ContaIndisponivelException>(() => contas.OcuparAsync(AgentKind.Claude, false, false, default));
            vaga.Dispose();
            Assert.Equal(0, Ativas(contas, AgentKind.Claude));
            using var nova = await contas.OcuparAsync(AgentKind.Claude, false, false, default);
            Assert.Equal(1, Ativas(contas, AgentKind.Claude));
        });
        Assert.Equal(0, Ativas(contas, AgentKind.Claude));

        await NoTrabalhoAsync(contas, AgentKind.Claude, async () =>
        {
            using var outra = await contas.OcuparAsync(AgentKind.Codex, false, false, default);
            Assert.Equal((0, 1), (Ativas(contas, AgentKind.Claude), Ativas(contas, AgentKind.Codex)));
        });

        // A guarda vale também com a vaga reservada: limite do provider recebido depois da reivindicação recusa e devolve a vaga.
        await NoTrabalhoAsync(contas, AgentKind.Claude, async () =>
        {
            await contas.RegistrarLimiteAsync(AgentKind.Claude, default);
            await Assert.ThrowsAsync<ContaIndisponivelException>(() => contas.OcuparAsync(AgentKind.Claude, false, false, default));
            Assert.Equal(0, Ativas(contas, AgentKind.Claude));
        });
    }

    // Conta saturada não recebe vaga provisória: o trabalho dela espera com o motivo, e a abertura entra no retrato para acordar a
    // fila quando o limite vencer. Trabalho que não abre sessão não espera vaga.
    [Fact]
    public async Task ContaSaturadaEsperaComMotivoETrabalhoSemSessaoSegue()
    {
        var contas = Contas(claude: 2);
        var ate = await contas.RegistrarLimiteAsync(AgentKind.Claude, default);
        var fila = new FilaSimulada(contas);
        var bloqueado = fila.Chegar(AgentKind.Claude, "@a");
        var semSessao = fila.Chegar(null, "@a");
        using (var reserva = contas.ReservarParaReivindicacao())
        {
            Assert.Equal(ate, reserva.Retrato.ProximaAbertura);
            Assert.Equal(0, Ativas(contas, AgentKind.Claude));
            Assert.Equal(1, Ativas(contas, AgentKind.Codex));
        }
        var (trabalho, vaga) = fila.Reivindicar();
        Assert.Equal((semSessao, (IDisposable?)null), (trabalho, vaga));
        Assert.Null(fila.Reivindicar().Trabalho);
        Assert.Contains("limite do provider", Assert.Single(fila.Esperando, e => e.Id == bloqueado.Id).Motivo);

        relogio.Avancar(ate - relogio.GetUtcNow() + TimeSpan.FromSeconds(1));
        Assert.Equal(bloqueado, fila.Reivindicar().Trabalho);
    }

    // Vaga liberada acorda a fila; a vaga provisória devolvida dentro da própria reivindicação não.
    [Fact]
    public async Task VagaLiberadaAcordaAFilaEAProvisoriaNao()
    {
        var avisos = 0;
        var contas = new ControleDeContas(Opcoes(1, 1), new SemCota(), null, relogio) { AoLiberarVaga = () => avisos++ };
        contas.ReservarParaReivindicacao().Dispose();
        Assert.Equal(0, avisos);
        using (var reserva = contas.ReservarParaReivindicacao()) reserva.Manter(AgentKind.Claude, "@a")!.Dispose();
        Assert.Equal(1, avisos);
        (await contas.OcuparAsync(AgentKind.Codex, false, false, default)).Dispose();
        Assert.Equal(2, avisos);
    }

    // Sem a configuração nova, nada muda: a fila não distribui, e a reserva para pessoas é recusada em vez de ignorada.
    [Fact]
    public void ConfiguracaoNovaEhOptInEValidada()
    {
        Assert.False(WorkerComposition.OpcoesDaFila(new ConfigurationBuilder().Build()).DistribuicaoJusta);
        Assert.True(WorkerComposition.OpcoesDaFila(Configuracao(("Orquestracao:Fila:DistribuicaoJusta", "true"))).DistribuicaoJusta);
        Assert.Equal(new OpcoesDaConta(3, 95, 1), WorkerComposition.OpcoesDasContas(Configuracao(
            ("Orquestracao:Contas:Claude:SessoesSimultaneas", "3"), ("Orquestracao:Contas:Claude:ReservaParaPessoas", "1")))[AgentKind.Claude]);
        foreach (var (sessoes, reserva) in new[] { ("1", "1"), ("2", "3"), ("2", "-1") })
            Assert.Throws<ArgumentException>(() => WorkerComposition.OpcoesDasContas(Configuracao(
                ("Orquestracao:Contas:Claude:SessoesSimultaneas", sessoes), ("Orquestracao:Contas:Claude:ReservaParaPessoas", reserva))));
        Assert.Contains("DistribuicaoJusta", Assert.Throws<ArgumentException>(() => new ServiceCollection().AddFilaDuravel(Configuracao(
            ("Orquestracao:Contas:Claude:SessoesSimultaneas", "2"), ("Orquestracao:Contas:Claude:ReservaParaPessoas", "1")))).Message);
        new ServiceCollection().AddFilaDuravel(Configuracao(("Orquestracao:Fila:DistribuicaoJusta", "true"),
            ("Orquestracao:Contas:Claude:SessoesSimultaneas", "2"), ("Orquestracao:Contas:Claude:ReservaParaPessoas", "1")));
    }

    // A ordem pura: classe, vagas do projeto na conta, vez do projeto na conta e chegada; conta fora do retrato não é barrada (a
    // guarda decide). Nada passa por cima da distribuição entre projetos: o projeto que já ocupa vaga fica atrás do que não ocupa,
    // mesmo com todos os seus trabalhos chegados antes.
    [Fact]
    public void OrdemEntreOsProntos()
    {
        CandidatoDaFila Novo(AgentKind? conta, string projeto, ClasseDoTrabalho classe, int minuto) =>
            new(Guid.NewGuid(), conta, projeto, classe, Inicio.AddMinutes(minuto));
        var continuoAntigo = Novo(AgentKind.Claude, "@a", ClasseDoTrabalho.Continuo, 0);
        var pessoaDoProjetoOcupado = Novo(AgentKind.Claude, "@a", ClasseDoTrabalho.PedidoDePessoa, 1);
        var pessoaDoProjetoAtendido = Novo(AgentKind.Claude, "@b", ClasseDoTrabalho.PedidoDePessoa, 2);
        var pessoaNova = Novo(AgentKind.Claude, "@c", ClasseDoTrabalho.PedidoDePessoa, 3);
        var pessoaTardiaDoProjetoOcupado = Novo(AgentKind.Claude, "@a", ClasseDoTrabalho.PedidoDePessoa, 9);
        var foraDoRetrato = Novo((AgentKind)99, "@x", ClasseDoTrabalho.Continuo, 4);
        var retrato = new RetratoDasContas([new ContaNoRetrato(AgentKind.Claude, true, true, null)],
            [new ProjetoNaConta(AgentKind.Claude, "@a", 1, 5), new ProjetoNaConta(AgentKind.Claude, "@b", 0, 7)], null);
        var (elegiveis, esperando) = DistribuicaoDaFila.Ordenar(
            [continuoAntigo, foraDoRetrato, pessoaTardiaDoProjetoOcupado, pessoaDoProjetoOcupado, pessoaDoProjetoAtendido, pessoaNova],
            retrato);
        Assert.Empty(esperando);
        Assert.Equal([pessoaNova, pessoaDoProjetoAtendido, pessoaDoProjetoOcupado, pessoaTardiaDoProjetoOcupado, foraDoRetrato,
            continuoAntigo], elegiveis);
    }

    // Troca de agente pela continuidade: a vaga que a guarda ocupa na outra conta conta para o projeto do trabalho ali, inclusive as
    // ocupações seguintes, e sai quando é liberada. Com duas vagas no Codex e @a rodando nele por troca, @b (sem sessão no Codex)
    // passa à frente de outro @a chegado antes.
    [Fact]
    public async Task TrocaDeAgenteContaParaOProjetoNaContaEfetiva()
    {
        var contas = Contas(claude: 1, codex: 2);
        var fila = new FilaSimulada(contas);
        fila.Chegar(AgentKind.Codex, "@a");
        var b = fila.Chegar(AgentKind.Codex, "@b");
        await NoTrabalhoAsync(contas, AgentKind.Claude, async () =>
        {
            using var troca = await contas.OcuparAsync(AgentKind.Codex, false, false, default);
            Assert.Equal((0, 1), (Ativas(contas, AgentKind.Claude), Ativas(contas, AgentKind.Codex)));
            Assert.Equal((0, 1), (EmUso(contas, AgentKind.Claude, "@a"), EmUso(contas, AgentKind.Codex, "@a")));
            var segunda = await contas.OcuparAsync(AgentKind.Codex, false, false, default);
            Assert.Equal(2, EmUso(contas, AgentKind.Codex, "@a"));
            segunda.Dispose();
            Assert.Equal(1, EmUso(contas, AgentKind.Codex, "@a"));
            var (primeiro, vaga) = fila.Reivindicar();
            Assert.Equal(b, primeiro);
            vaga!.Dispose();
        }, "@a");
        Assert.All(contas.Retratar().Projetos, p => Assert.Equal(0, p.EmUso));
        Assert.All(contas.Situacao(), c => Assert.Equal(0, c.SessoesAtivas));
    }

    // A reserva para pessoas vale também fora da reivindicação: com duas vagas no Codex, uma reservada e a outra ocupada, o contínuo
    // reivindicado no Claude que troca para o Codex é recusado com o motivo da reserva, a vaga do Claude volta na hora, e a última vaga
    // do Codex segue livre para o pedido de pessoa, que troca do mesmo jeito. A segunda sessão do contínuo na mesma conta também
    // respeita a reserva. Sem classe (distribuição desligada), a guarda é a de sempre.
    [Fact]
    public async Task ReservaParaPessoasValeNaTrocaENasOcupacoesSeguintes()
    {
        var contas = new ControleDeContas(Opcoes(claude: 2, codex: 2, reservaClaude: 1, reservaCodex: 1), new SemCota(), null, relogio);
        using var outra = await contas.OcuparAsync(AgentKind.Codex, false, false, default);
        var reserva = $"{ControleDeContas.AguardandoVaga}: 1 vaga(s) da conta Codex reservada(s) para pedidos de pessoas";

        await NoTrabalhoAsync(contas, AgentKind.Claude, async () =>
        {
            var recusa = await Assert.ThrowsAsync<ContaIndisponivelException>(
                () => contas.OcuparAsync(AgentKind.Codex, false, false, default));
            Assert.Contains(reserva, recusa.Message);
            Assert.Equal((0, 1), (Ativas(contas, AgentKind.Claude), Ativas(contas, AgentKind.Codex)));
        }, "@c", ClasseDoTrabalho.Continuo);
        Assert.Equal((0, 1), (Ativas(contas, AgentKind.Claude), Ativas(contas, AgentKind.Codex)));

        await NoTrabalhoAsync(contas, AgentKind.Claude, async () =>
        {
            using var troca = await contas.OcuparAsync(AgentKind.Codex, false, false, default);
            Assert.Equal((0, 2), (Ativas(contas, AgentKind.Claude), Ativas(contas, AgentKind.Codex)));
        }, "@p", ClasseDoTrabalho.PedidoDePessoa);

        // Ocupação seguinte na mesma conta: a primeira adota a vaga da reivindicação; a segunda tomaria a reservada.
        await NoTrabalhoAsync(contas, AgentKind.Claude, async () =>
        {
            using var primeira = await contas.OcuparAsync(AgentKind.Claude, false, false, default);
            var recusa = await Assert.ThrowsAsync<ContaIndisponivelException>(
                () => contas.OcuparAsync(AgentKind.Claude, false, false, default));
            Assert.Contains("reservada(s) para pedidos de pessoas", recusa.Message);
            Assert.Equal(1, Ativas(contas, AgentKind.Claude));
        }, "@c", ClasseDoTrabalho.Continuo);

        await NoTrabalhoAsync(contas, AgentKind.Claude, async () =>
        {
            using var troca = await contas.OcuparAsync(AgentKind.Codex, false, false, default);
            Assert.Equal(2, Ativas(contas, AgentKind.Codex));
        }, "@c", classe: null);
        Assert.Equal((0, 1), (Ativas(contas, AgentKind.Claude), Ativas(contas, AgentKind.Codex)));
    }

    // O retrato sem reserva (registro de motivos com os slots ocupados) não conta vaga e dá os mesmos motivos.
    [Fact]
    public void RetratoSemReservaNaoOcupaVaga()
    {
        var contas = Contas(claude: 1, codex: 2);
        using var rodando = contas.ReservarParaReivindicacao().Manter(AgentKind.Claude, "@a");
        var retrato = contas.Retratar();
        Assert.Equal((1, 0), (Ativas(contas, AgentKind.Claude), Ativas(contas, AgentKind.Codex)));
        var claude = retrato.Contas.Single(c => c.Conta == AgentKind.Claude);
        Assert.Equal((false, $"{ControleDeContas.AguardandoVaga}: as 1 vaga(s) da conta Claude estão ocupadas"),
            (claude.AdmitePessoa, claude.Motivo));
        Assert.True(retrato.Contas.Single(c => c.Conta == AgentKind.Codex).AdmiteContinuo);
    }

    // ---- apoio ----

    // Reivindica como a fila do PostgreSQL: retrato, ordem, e a vaga da conta do escolhido mantida; o resto volta.
    private sealed class FilaSimulada(ControleDeContas contas)
    {
        private int chegadas;
        public List<CandidatoDaFila> Prontos { get; } = [];
        public IReadOnlyList<TrabalhoEsperando> Esperando { get; private set; } = [];

        public CandidatoDaFila Chegar(AgentKind? conta, string projeto, ClasseDoTrabalho classe = ClasseDoTrabalho.PedidoDePessoa)
        {
            var candidato = new CandidatoDaFila(Guid.NewGuid(), conta, projeto, classe, Inicio.AddMinutes(++chegadas));
            Prontos.Add(candidato);
            return candidato;
        }

        public (CandidatoDaFila? Trabalho, IDisposable? Vaga) Reivindicar()
        {
            using var reserva = contas.ReservarParaReivindicacao();
            var (elegiveis, esperando) = DistribuicaoDaFila.Ordenar(Prontos, reserva.Retrato);
            Esperando = esperando;
            if (elegiveis.Count == 0) return (null, null);
            var escolhido = elegiveis[0];
            Prontos.Remove(escolhido);
            return (escolhido, escolhido.Conta is { } conta ? reserva.Manter(conta, escolhido.Projeto) : null);
        }
    }

    // O fluxo do processador: reivindica com reserva, entrega a vaga ao trabalho e a devolve no fim dele.
    private static async Task NoTrabalhoAsync(ControleDeContas contas, AgentKind conta, Func<Task> executor, string projeto = "@a",
        ClasseDoTrabalho? classe = null)
    {
        IDisposable? vaga;
        using (var reserva = contas.ReservarParaReivindicacao()) vaga = reserva.Manter(conta, projeto);
        Assert.NotNull(vaga);
        using (vaga)
        {
            contas.UsarVagaReservada(vaga, projeto, classe);
            await executor();
        }
    }

    private ControleDeContas Contas(int claude = 1, int codex = 1, int reservaClaude = 0) =>
        new(Opcoes(claude, codex, reservaClaude), new SemCota(), null, relogio);

    private static Dictionary<AgentKind, OpcoesDaConta> Opcoes(int claude, int codex, int reservaClaude = 0, int reservaCodex = 0) => new()
    {
        [AgentKind.Claude] = new OpcoesDaConta(claude, ReservaParaPessoas: reservaClaude),
        [AgentKind.Codex] = new OpcoesDaConta(codex, ReservaParaPessoas: reservaCodex)
    };

    private static int Ativas(ControleDeContas contas, AgentKind conta) =>
        contas.Situacao().Single(c => c.Conta == conta).SessoesAtivas;

    private static int EmUso(ControleDeContas contas, AgentKind conta, string projeto) =>
        contas.Retratar().Projetos.SingleOrDefault(p => p.Conta == conta && p.Projeto == projeto)?.EmUso ?? 0;

    private static IConfiguration Configuracao(params (string Chave, string Valor)[] valores) =>
        new ConfigurationBuilder().AddInMemoryCollection(valores.Select(v => new KeyValuePair<string, string?>(v.Chave, v.Valor))).Build();

    // Sem leitura de cota: o reset de um limite cai na espera sem reset.
    private sealed class SemCota : IUsageQuotaReader
    {
        public Task<UsageReport> ReadAsync(AgentKind agent, CancellationToken cancellationToken = default) =>
            throw new UsageQueryException(UsageQueryFailure.Timeout, "sem leitura");
    }
}
