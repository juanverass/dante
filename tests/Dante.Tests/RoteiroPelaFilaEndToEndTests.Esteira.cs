using System.Text.Json.Nodes;
using Dante.Application.Esteira;
using Dante.Application.Execucoes;
using Dante.Application.IntegracaoDeCi;
using Dante.Application.IntegracaoDeCodigo;
using Dante.Application.Uso;
using Dante.Domain.Agentes;
using Dante.Domain.Execucoes;
using Dante.Infrastructure.IntegracaoDeCi;
using Dante.Infrastructure.IntegracaoDeCodigo;
using Dante.Worker.Execucoes;
using Dante.Worker.Sessions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging.Abstractions;
using static Dante.Tests.FilaDuravelPostgreSqlTests;

namespace Dante.Tests;

// #369 (AD-99) de ponta a ponta: seleção, claim, agentes, validação, decisão, commit, push e PR sob uma autorização prévia, sem
// nenhum comando humano depois dela. PostgreSQL descartável, Git real com remoto local, GitHub simulado com estado; agentes,
// cotas, validação e CI falsos.
public sealed partial class RoteiroPelaFilaEndToEndTests
{
    private static readonly ProprietarioDaExecucao DonoDaEsteira = new("telegram", 123);

    [PostgreSqlFact]
    public async Task EsteiraConduzDuasIssuesEmParaleloAteAPrSemComandoHumano()
    {
        await using var banco = await FilaAsync();
        await using var e = await EsteiraDeTeste.CriarAsync(banco);
        e.Issue(7, "Segunda", "prioridade:media");
        e.Issue(9, "Primeira", "prioridade:alta");
        e.Issue(11, "Sem vaga");
        var autorizacao = await e.AutorizarAsync(paralelismo: 2, maximo: 2);

        // A prioridade vem antes do número, e o paralelismo é o da autorização.
        await e.AteAsync(() => e.Implementando().Length == 2);
        Assert.Equal([9, 7], (await e.IssuesAsync(autorizacao)).Select(i => i.Issue));
        Assert.Equal(["status:in-progress"], e.GitHub.Issues[9].Labels.Where(l => l.StartsWith("status:")));
        Assert.Contains("status:ready", e.GitHub.Issues[11].Labels);
        foreach (var claude in e.Implementando())
        {
            var prompt = claude.Calls.Single(c => c.StartsWith("turn:"));
            Assert.Contains("<<<ISSUE", prompt);
            Assert.Same(AgentDriverCapabilities.Claude, claude.Capabilities);
            // A worktree parte do commit lido no provedor, que o checkout cadastrado ainda não tinha.
            Assert.Equal(e.Ponta, RepositorioGitDeTeste.Git(claude.StartOptions!.WorkingDirectory, "rev-parse", "HEAD"));
            File.WriteAllText(Path.Combine(claude.StartOptions.WorkingDirectory, "a.txt"), prompt.Contains("#9") ? "nove\n" : "sete\n");
            Concluir(claude, "Feito.");
        }
        for (var i = 0; i < 2; i++)
        {
            await e.AteAsync(() => e.Revisando().Length == 1);
            var revisor = e.Revisando().Single();
            Assert.Contains("ambiente isolado: aprovado", revisor.Calls.Single(c => c.StartsWith("turn:")));
            await EntregarAsync(revisor, "aprovado", "ok", []);
            Concluir(revisor, "ok");
            await e.AteAsync(() => revisor.Disposed);
        }
        await e.AteAsync(() => e.GitHub.Prs.Count == 2);
        // #497 (AD-163): o CI continua rodando (o falso fica em andamento) e não segura a entrega.
        Assert.Equal(EstadoDoCheckDeCi.EmAndamento, e.Ci.Estado);
        await e.AteAsync(async () => (await e.IssuesAsync(autorizacao)).All(i => i.Estado == EstadoDaIssueDaEsteira.Entregue));

        Assert.Equal(["status:review"], e.GitHub.Issues[9].Labels.Where(l => l.StartsWith("status:")));
        // #500 (AD-166): a posição da Issue na política (alta: 0, media: 1) fica no evento de criação da execução e em todo passo dela.
        Assert.Equal(2L, await Escalar(banco, "SELECT count(*) FROM orquestracao.eventos ev JOIN orquestracao.issues_da_esteira i " +
            $"ON i.id_execucao = ev.id_execucao WHERE ev.tipo = {(int)TipoDeEventoDeOrquestracao.ExecucaoCriada} " +
            $"AND ev.dados ->> '{PrioridadeDaIssue.Chave}' = CASE i.issue WHEN 9 THEN '0' ELSE '1' END"));
        Assert.True(await Escalar(banco, "SELECT count(*) FROM orquestracao.trabalhos_da_fila t JOIN orquestracao.issues_da_esteira i " +
            $"ON i.id_execucao = t.id_execucao WHERE t.tipo = {(int)TipoDeTrabalho.AvancarExecucao}") > 2);
        Assert.Equal(0L, await Escalar(banco, "SELECT count(*) FROM orquestracao.trabalhos_da_fila t JOIN orquestracao.issues_da_esteira i " +
            $"ON i.id_execucao = t.id_execucao WHERE t.tipo = {(int)TipoDeTrabalho.AvancarExecucao} " +
            "AND t.prioridade <> CASE i.issue WHEN 9 THEN 0 ELSE 1 END"));
        // Toda mutação passou pelo gateway, aprovada pela autorização, e nenhuma é merge.
        Assert.Equal(10L, await Escalar(banco, "SELECT count(*) FROM orquestracao.aprovacoes_de_acao WHERE " +
            $"estado = {(int)EstadoDaAprovacaoDeAcao.Executada} AND id_autorizacao_previa = '{autorizacao}'"));
        Assert.DoesNotContain(e.GitHub.Escritas, w => w.Caminho.Contains("merge"));
        // #518 (AD-173): a PR e o encaminhamento dizem o provider e o agente que revisaram.
        Assert.All(e.GitHub.Prs, pr => Assert.Contains("Revisão automática: provider Codex, agente ", pr.Corpo));
        Assert.Contains(e.GitHub.Issues[9].Comentarios, c => c.Corpo.Contains("Revisão automática: provider Codex, agente "));
        Assert.Equal(2L, await Escalar(banco, "SELECT count(*) FROM orquestracao.eventos WHERE dados::text LIKE '%autorizacaoPrevia%'"));
        // O máximo da autorização acabou: a terceira Issue fica onde estava.
        await e.VoltaAsync();
        Assert.Contains("limite de 2 Issues", e.Servico.Selecoes.Single().Motivo);
        Assert.Contains("status:ready", e.GitHub.Issues[11].Labels);
    }

    // Reinício no meio: outra instância, nada em memória, continua do ledger sem repetir claim nem execução.
    [PostgreSqlFact]
    public async Task EsteiraRetomaDoLedgerDepoisDeReinicioSemRepetirEfeito()
    {
        await using var banco = await FilaAsync();
        await using var e = await EsteiraDeTeste.CriarAsync(banco);
        e.Issue(7, "Única");
        var autorizacao = await e.AutorizarAsync();
        await e.AteAsync(() => e.Implementando().Length == 1);
        await e.ReiniciarAsync();
        var claude = e.Implementando().Single();
        File.WriteAllText(Path.Combine(claude.StartOptions!.WorkingDirectory, "a.txt"), "x\n");
        Concluir(claude, "Feito.");
        await e.AteAsync(() => e.Revisando().Length == 1);
        await EntregarAsync(e.Revisando().Single(), "aprovado", "ok", []);
        Concluir(e.Revisando().Single(), "ok");
        // CI que falha não é corrigido às cegas nem segura a Issue (#497, AD-163). Uma pendência que só a pessoa resolve, sim: para e
        // chama o dono.
        e.Ci.Estado = EstadoDoCheckDeCi.Falha;
        e.SegurarEncaminhamento(7);
        await e.AteAsync(() => e.GitHub.Prs.Count == 1);
        await e.AteAsync(async () => (await e.IssuesAsync(autorizacao)).Single().Estado == EstadoDaIssueDaEsteira.AguardandoPessoa);
        Assert.Contains("status:in-progress", (await e.IssuesAsync(autorizacao)).Single().Motivo);
        Assert.Equal(1L, await Escalar(banco, "SELECT count(*) FROM orquestracao.execucoes"));
        Assert.Single(e.GitHub.Issues[7].Comentarios);
        // Resolvida pelo dono, continua a mesma execução e vai à revisão com o CI ainda vermelho.
        e.LiberarEncaminhamento(7);
        await e.ServicoAsync(s => s.RetomarAsync(DonoDaEsteira, e.Implementados.First()));
        await e.AteAsync(async () => (await e.IssuesAsync(autorizacao)).Single().Estado == EstadoDaIssueDaEsteira.Entregue);
        Assert.Single(e.GitHub.Prs);
        Assert.Equal(["status:review"], e.GitHub.Issues[7].Labels.Where(l => l.StartsWith("status:")));
    }

    // #497 (AD-163): CI vermelho, cancelado, na fila sem job ou que nem começou não muda o desfecho: a PR vai à revisão humana, a vaga fica
    // livre para a próxima Issue, e o sinal do CI aparece na Issue da esteira.
    [PostgreSqlTheory]
    [InlineData(EstadoDoCheckDeCi.Falha)]
    [InlineData(EstadoDoCheckDeCi.Cancelado)]
    [InlineData(EstadoDoCheckDeCi.NaFila)]
    [InlineData(EstadoDoCheckDeCi.SemExecucao)]
    public async Task EsteiraEntregaSemEsperarOCiEMostraOSinal(EstadoDoCheckDeCi estado)
    {
        await using var banco = await FilaAsync();
        await using var e = await EsteiraDeTeste.CriarAsync(banco);
        e.Ci.Estado = estado;
        e.Issue(7, "Primeira", "prioridade:alta");
        e.Issue(8, "Segunda");
        var autorizacao = await e.AutorizarAsync(paralelismo: 1, maximo: 2);
        await e.EscreverAsync("turn:Tarefa do grupo", "a\n");
        await e.RevisarAsync("aprovado", "ok");
        await e.AteAsync(async () => (await e.IssuesAsync(autorizacao)).Single(i => i.Issue == 7).Estado == EstadoDaIssueDaEsteira.Entregue);
        Assert.Equal(["status:review"], e.GitHub.Issues[7].Labels.Where(l => l.StartsWith("status:")));
        // A vaga é da próxima Issue elegível.
        await e.AteAsync(() => e.Implementando().Length == 1);
        Assert.Contains("#8", e.Implementando().Single().Calls.Single(c => c.StartsWith("turn:")));
        await e.AteAsync(async () => (await e.IssuesAsync(autorizacao)).Single(i => i.Issue == 7).Ci is not null);
        Assert.Equal(ClassificacaoDoCi.De(estado, false), (await e.IssuesAsync(autorizacao)).Single(i => i.Issue == 7).Ci!.Sinal);
        Assert.DoesNotContain(e.GitHub.Escritas, w => w.Caminho.Contains("merge"));
    }

    [PostgreSqlFact]
    public async Task EsteiraNaoAssumeSemGarantiasEParaQuandoODonoPausa()
    {
        await using var banco = await FilaAsync();
        await using var e = await EsteiraDeTeste.CriarAsync(banco);
        // A descrição de quem não autoriza nunca vira tarefa, mesmo com as labels certas.
        e.Issue(7, "De outra pessoa").Autor = 5;
        var autorizacao = await e.AutorizarAsync();
        await e.VoltaAsync();
        Assert.Contains("não é de quem pode autorizar", e.Servico.Selecoes.Single().Motivo);
        e.GitHub.Issues[7].Autor = GitHubSimulado.Autorizador;

        e.Cotas.Definir(AgentKind.Claude, 99);
        await e.VoltaAsync();
        Assert.Contains("eng:", e.Servico.Selecoes.Single().Motivo);
        e.Cotas.Definir(AgentKind.Claude, 10);

        e.Validacao.Declarada = false;
        await e.VoltaAsync();
        Assert.Contains("não declara validação", e.Servico.Selecoes.Single().Motivo);
        e.Validacao.Declarada = true;
        Assert.Empty(e.GitHub.Escritas);

        await e.AteAsync(() => e.Implementando().Length == 1);
        await e.AutorizacoesAsync(s => s.PausarAsync(DonoDaEsteira, autorizacao, null));
        var claude = e.Implementando().Single();
        File.WriteAllText(Path.Combine(claude.StartOptions!.WorkingDirectory, "a.txt"), "x\n");
        Concluir(claude, "Feito.");
        await e.AteAsync(() => claude.Disposed);
        // Pausada, o passo em curso termina e o revisor não começa (#480); retomada, sim.
        for (var i = 0; i < 3; i++) await e.VoltaAsync();
        Assert.Empty(e.Revisando());
        await e.AutorizacoesAsync(s => s.RetomarAsync(DonoDaEsteira, autorizacao));
        await e.AteAsync(() => e.Revisando().Length == 1);
        await e.AutorizacoesAsync(s => s.PausarAsync(DonoDaEsteira, autorizacao, null));
        await EntregarAsync(e.Revisando().Single(), "aprovado", "ok", []);
        Concluir(e.Revisando().Single(), "ok");
        await e.AteAsync(async () => await Escalar(banco, "SELECT count(*) FROM orquestracao.pedidos_de_aprovacao") == 1);
        for (var i = 0; i < 3; i++) await e.VoltaAsync();
        Assert.Equal(1L, await Escalar(banco, "SELECT count(*) FROM orquestracao.pedidos_de_aprovacao WHERE estado = 0"));
        // O CI não segura a Issue (#497, AD-163): para a revogação achá-la em andamento, o provedor não responde a leitura da PR.
        e.SegurarLeituraDaPr();
        await e.AutorizacoesAsync(s => s.RetomarAsync(DonoDaEsteira, autorizacao));
        await e.AteAsync(() => e.GitHub.Prs.Count == 1);
        Assert.Equal(EstadoDaIssueDaEsteira.EmAndamento, (await e.IssuesAsync(autorizacao)).Single().Estado);

        // Política trocada: nada novo é assumido até outra autorização.
        e.Politica(versao: 2);
        e.Issue(12, "Nova");
        await e.AutorizacoesAsync(s => s.RevogarAsync(DonoDaEsteira, autorizacao, null));
        await e.AteAsync(async () => (await e.IssuesAsync(autorizacao)).Single().Estado == EstadoDaIssueDaEsteira.AguardandoPessoa);
        Assert.Contains("revogada", (await e.IssuesAsync(autorizacao)).Single().Motivo);
        Assert.Contains("status:ready", e.GitHub.Issues[12].Labels);
    }

    private sealed class EsteiraDeTeste : IAsyncDisposable
    {
        private readonly string pasta = Directory.CreateTempSubdirectory("dante-esteira-").FullName;
        private Banco banco = null!;

        public Ambiente A { get; private set; } = null!;
        public GitHubSimulado GitHub { get; } = new();
        public CotasFalsas Cotas { get; }
        public CiFalso Ci { get; } = new();
        public ValidacaoDeclarada Validacao { get; } = new();
        public EspacoFalso Espaco { get; } = new();
        public EsteiraContinua Servico { get; private set; } = null!;
        public string Ponta { get; private set; } = "";
        public IEnumerable<string> Implementados => A.Drivers.Created.Where(d => d.Calls.Any(c => c.StartsWith("turn:Tarefa do grupo")))
            .Select(d => Path.GetFileName(d.StartOptions!.WorkingDirectory));

        // A cota é lida no relógio do ledger: fixá-lo adiante não a torna velha.
        public EsteiraDeTeste() => Cotas = new(Ledger);

        // Lidos a cada escopo, como numa troca de configuração com reinício.
        public LimitesDeRecuperacao Limites { get; set; } = new();

        public static async Task<EsteiraDeTeste> CriarAsync(Banco banco, int rodadas = 0)
        {
            var e = new EsteiraDeTeste { banco = banco };
            e.Politica();
            e.A = await Ambiente.CriarAsync(banco, confinamento: SandboxDeSoTests.ClaudeAutorizado, slots: 6, limitesDeWorktree: (4, 4),
                gitHub: "dono/app", configurar: e.Compor);
            e.Remoto();
            e.A.Contas = new ControleDeContas(new Dictionary<AgentKind, OpcoesDaConta>
            {
                [AgentKind.Claude] = new(2), [AgentKind.Codex] = new(1)
            }, e.Cotas);
            e.A.Validacao = e.Validacao;
            e.A.Espaco = e.Espaco;
            await e.A.IniciarAsync();
            await e.A.GrupoComClaudeAsync(ativar: true, rodadas);
            await e.ReiniciarAsync();
            return e;
        }

        // Só a esteira: o processador da fila e as sessões seguem como estavam.
        public Task ReiniciarAsync()
        {
            Servico = new EsteiraContinua(A.Escopos, A.Executor, A.Jobs, A.Sinal, new OpcoesDaEsteira(true, 1, 1),
                NullLogger<EsteiraContinua>.Instance, Relogio, Validacao, IdentidadeDoProcessador.DoProcessoAtual());
            return Task.CompletedTask;
        }

        // Relógio da esteira adiantado a cada volta: as esperas dela não atrasam o teste.
        private RelogioManual Relogio { get; } = new(DateTimeOffset.UtcNow);

        // Relógio do ledger: o do sistema até o teste fixar um instante.
        public RelogioDoLedger Ledger { get; } = new();

        public async Task VoltaAsync()
        {
            Relogio.Avancar(TimeSpan.FromMinutes(5));
            await Servico.VoltaAsync(CancellationToken.None);
            await Executar(banco, "UPDATE orquestracao.trabalhos_da_fila SET disponivel_em = now() WHERE " +
                $"estado = {(int)EstadoDoTrabalho.Pendente} AND disponivel_em < now() + interval '1 hour'");
            A.Sinal.Sinalizar();
        }

        public Task AteAsync(Func<bool> condicao) => AteAsync(() => Task.FromResult(condicao()));

        public async Task AteAsync(Func<Task<bool>> condicao)
        {
            // Cada volta rearma o trabalho devolvido, que é reivindicado na hora. Entre as voltas, a condição é observada por uma janela
            // crescente, sem rearmar: com a máquina lenta, um estado de passagem (devolvido à fila, com o motivo) ainda é visto.
            var limite = DateTime.UtcNow.AddSeconds(40);
            var janela = TimeSpan.FromMilliseconds(50);
            while (!await condicao())
            {
                if (DateTime.UtcNow > limite)
                    throw new TimeoutException("Esteira não chegou lá: " + string.Join(" | ", Servico.Selecoes.Select(s => s.Motivo)) + " | " +
                        await TextoAsync("SELECT coalesce(string_agg(issue || ':' || estado || ':' || coalesce(motivo, '-'), '; '), '-') FROM orquestracao.issues_da_esteira"));
                await VoltaAsync();
                for (var ate = DateTime.UtcNow + janela; DateTime.UtcNow < ate;)
                {
                    await Task.Delay(50);
                    if (await condicao()) return;
                }
                if (janela < TimeSpan.FromSeconds(3)) janela *= 1.5;
            }
        }

        private async Task<string> TextoAsync(string sql)
        {
            await using var conexao = new Npgsql.NpgsqlConnection(banco.ConnectionString);
            await conexao.OpenAsync();
            await using var comando = new Npgsql.NpgsqlCommand(sql, conexao);
            return (string)(await comando.ExecuteScalarAsync())!;
        }

        // #497 (AD-163): o CI não segura mais nada depois da PR. Para o teste ter a Issue parada com a PR aberta, uma pessoa tira a Issue
        // de status:in-progress logo depois da criação: o encaminhamento recusa e a esteira para à espera dela, por um motivo que não é o CI.
        public void SegurarEncaminhamento(int issue) => GitHub.AoCriarPr = _ => GitHub.Issues[issue].Labels.Remove("status:in-progress");

        // A pessoa devolve a label: retomada, a Issue segue para a revisão.
        public void LiberarEncaminhamento(int issue)
        {
            if (!GitHub.Issues[issue].Labels.Contains("status:in-progress")) GitHub.Issues[issue].Labels.Add("status:in-progress");
        }

        // A leitura da PR no provedor falha depois da criação: a Issue fica em andamento, antes do encaminhamento, sem chamar ninguém.
        public void SegurarLeituraDaPr() => GitHub.AoCriarPr = pr =>
            GitHub.Falhar("GET", $"{GitHubSimulado.Repo}/pulls/{pr.Numero}", System.Net.HttpStatusCode.ServiceUnavailable, vezes: int.MaxValue);

        public FakeSessionDriver[] Implementando() => Vivos("turn:Tarefa do grupo");
        public FakeSessionDriver[] Revisando() => Vivos("turn:Revisão");

        // Um passo de escrita do começo ao fim, com o conteúdo de a.txt.
        public async Task<FakeSessionDriver> EscreverAsync(string turno, string conteudo)
        {
            await AteAsync(() => Vivos(turno).Length == 1);
            var claude = Vivos(turno).Single();
            File.WriteAllText(Path.Combine(claude.StartOptions!.WorkingDirectory, "a.txt"), conteudo);
            Concluir(claude, "Feito.");
            await AteAsync(() => claude.Disposed);
            return claude;
        }

        public async Task RevisarAsync(string veredito, string texto)
        {
            await AteAsync(() => Revisando().Length == 1);
            var revisor = Revisando().Single();
            await EntregarAsync(revisor, veredito, texto, veredito == "requer_correcoes" ? [texto] : []);
            Concluir(revisor, "ok");
            await AteAsync(() => revisor.Disposed);
        }

        private FakeSessionDriver[] Vivos(string turno) =>
            A.Drivers.Created.Where(d => !d.Disposed && d.Calls.Any(c => c.StartsWith(turno))).ToArray();

        public GitHubSimulado.IssueSimulada Issue(int numero, string _, params string[] labels)
        {
            var issue = new GitHubSimulado.IssueSimulada(numero) { Autor = GitHubSimulado.Autorizador };
            issue.Labels.AddRange(labels);
            return GitHub.Issues[numero] = issue;
        }

        public async Task<Guid> AutorizarAsync(int paralelismo = 1, int maximo = 5)
        {
            var proposta = await AutorizacoesAsync(s => s.ProporAsync(DonoDaEsteira, new NovaAutorizacaoPreviaDto("@first", ["eng"],
                AutorizacaoPrevia.AcoesAutorizaveis, paralelismo, maximo, TimeSpan.FromDays(2))));
            return (await AutorizacoesAsync(s => s.ConfirmarAsync(DonoDaEsteira, proposta.Id, proposta.HashCurto)))!.Id;
        }

        public async Task<T> AutorizacoesAsync<T>(Func<IAutorizacoesPreviasAppService, Task<T>> acao)
        {
            await using var escopo = A.Provider.CreateAsyncScope();
            return await acao(escopo.ServiceProvider.GetRequiredService<IAutorizacoesPreviasAppService>());
        }

        public async Task<T> ServicoAsync<T>(Func<IEsteiraAppService, Task<T>> acao)
        {
            await using var escopo = A.Provider.CreateAsyncScope();
            return await acao(escopo.ServiceProvider.GetRequiredService<IEsteiraAppService>());
        }

        // Uma leitura do CI das PRs, como a do host (#497, AD-163), fora da volta.
        public async Task<IReadOnlyList<Dante.Application.Esteira.MudancaDoSinalDoCi>> LerCiAsync()
        {
            await using var escopo = A.Provider.CreateAsyncScope();
            return await escopo.ServiceProvider.GetRequiredService<Dante.Application.Esteira.ILeituraDoCiDasPrs>().LerAsync();
        }

        public async Task<IReadOnlyList<IssueDaEsteiraDto>> IssuesAsync(Guid autorizacao) =>
            (await AutorizacoesAsync(s => s.ListarAsync(DonoDaEsteira))).Single(a => a.Id == autorizacao).IssuesAssumidas;

        public void Politica(int versao = 1, bool labelPorIssue = true)
        {
            Directory.CreateDirectory(Path.Combine(pasta, "politicas"));
            File.WriteAllText(Path.Combine(pasta, "politicas", "first.json"), new JsonObject
            {
                ["versao"] = versao, ["repositorio"] = "dono/app",
                ["labelsExigidas"] = labelPorIssue ? new JsonArray("status:ready", "esteira:autorizada") : new JsonArray("status:ready"), ["labelsBloqueantes"] = new JsonArray("type:epic"),
                ["autorizadores"] = new JsonArray(GitHubSimulado.Autorizador),
                ["prioridades"] = new JsonArray("prioridade:alta", "prioridade:media")
            }.ToJsonString());
        }

        // O remoto está um commit à frente do checkout cadastrado, como depois de um merge.
        private void Remoto()
        {
            var remoto = Path.Combine(pasta, "remoto.git");
            var clone = Path.Combine(pasta, "clone");
            RepositorioGitDeTeste.Git(pasta, "clone", "-q", "--bare", A.Primeiro, remoto);
            RepositorioGitDeTeste.Git(pasta, "clone", "-q", remoto, clone);
            File.WriteAllText(Path.Combine(clone, "mesclado.txt"), "antes\n");
            RepositorioGitDeTeste.Git(clone, "add", "mesclado.txt");
            RepositorioGitDeTeste.Git(clone, "-c", "user.name=t", "-c", "user.email=t@t", "commit", "-q", "-m", "PR anterior");
            RepositorioGitDeTeste.Git(clone, "push", "-q", "origin", "HEAD:refs/heads/main");
            Ponta = RepositorioGitDeTeste.Git(clone, "rev-parse", "HEAD");
            GitHub.RemotoGit = remoto;
            GitHub.Refs["main"] = Ponta;
        }

        private void Compor(IServiceCollection services)
        {
            static Dante.Infrastructure.Contextos.RepositoryRegistry Cadastro(IServiceProvider p) =>
                (Dante.Infrastructure.Contextos.RepositoryRegistry)p.GetRequiredService<Dante.Application.Contextos.ICatalogoDeRepositorios>();
            var conexoes = new ConexoesDeCodigoAutorizadas(
                [new ConexaoDeAppDoGitHub(MutacoesDeCodigoGitHubTests.Conexao, GitHubSimulado.AppId, 22, new HashSet<string> { "@first" },
                    Enum.GetValues<OperacaoDeEscritaDeCodigo>().ToHashSet())],
                nome => nome == "DANTE_GITHUB_APP_DANTE" ? MutacoesDeCodigoGitHubTests.Pem : null);
            var http = new HttpClient(GitHub);
            var api = new ClienteDaApiDoGitHub(http, PoliticaDeConsultaDeCi.Padrao, TimeProvider.System, (_, _) => Task.CompletedTask, () => 0.5);
            var tokens = new TokensDeInstalacaoDoGitHubApp(http, TimeProvider.System);
            services.AddSingleton(p => new PublicacaoDeBranchesGit(Cadastro(p),
                new TransporteDaPublicacao("file", _ => "file://" + GitHub.RemotoGit)));
            services.AddSingleton<IRepositoriosDeCodigo>(p => new RepositoriosDeCodigoConfigurados(conexoes, Cadastro(p)));
            services.AddSingleton<IPoliticasDaEsteira>(p => new PoliticasDaEsteiraEmArquivo(Path.Combine(pasta, "politicas"), Cadastro(p)));
            services.AddSingleton<IProvedorDeCodigo>(p => new ProvedorDeCodigoGitHub(conexoes, Cadastro(p), api, tokens,
                PoliticaDeLeituraDeCodigo.Padrao, TimeProvider.System));
            services.AddSingleton<IInspecaoDePublicacao>(p => p.GetRequiredService<PublicacaoDeBranchesGit>());
            services.AddSingleton<IBaseDoRepositorio>(p => new BaseDoRepositorioGitHub(conexoes, p.GetRequiredService<IRepositoriosDeCodigo>(),
                tokens, p.GetRequiredService<PublicacaoDeBranchesGit>()));
            services.AddScoped<IMutacoesDeCodigo>(p => new MutacoesDeCodigoGitHub(conexoes, Cadastro(p), api, http, tokens,
                p.GetRequiredService<PublicacaoDeBranchesGit>(), p.GetService<IConferenciaDeMutacaoAutorizada>(),
                esperar: (_, _) => Task.CompletedTask));
            services.Replace(ServiceDescriptor.Singleton<TimeProvider>(Ledger));
            services.Replace(ServiceDescriptor.Transient(_ => Limites));
            services.Replace(ServiceDescriptor.Singleton<IUsageQuotaReader>(Cotas));
            services.Replace(ServiceDescriptor.Singleton<IValidacaoDoArtefato>(Validacao));
            services.Replace(ServiceDescriptor.Singleton<IEspacoDoHost>(Espaco));
            services.Replace(ServiceDescriptor.Singleton<IRepositoriosDeCi>(Ci));
            services.Replace(ServiceDescriptor.Scoped<IAcompanhamentoDeCiAppService>(_ => Ci));
            Ci.GitHub = GitHub;
        }

        public async ValueTask DisposeAsync()
        {
            await A.DisposeAsync();
            Directory.Delete(pasta, true);
        }
    }

    private sealed class RelogioDoLedger : TimeProvider
    {
        private long fixado;

        public override DateTimeOffset GetUtcNow() =>
            Interlocked.Read(ref fixado) is var ticks and > 0 ? new(ticks, TimeSpan.Zero) : base.GetUtcNow();

        public void Fixar(DateTimeOffset instante) => Interlocked.Exchange(ref fixado, instante.UtcTicks);
        public void Soltar() => Interlocked.Exchange(ref fixado, 0);
    }

    private sealed class ValidacaoDeclarada : IValidacaoDoArtefato
    {
        public bool Declarada { get; set; } = true;
        public bool Configurada(string alias) => Declarada;
        public async Task<ResultadoDaValidacaoDto> ValidarAsync(WorktreePlanejada worktree, string hashDoArtefato,
            CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref chamadas);
            AoValidar?.Invoke();
            // Segura a validação em curso até o teste soltar (o que acontece no host enquanto ela roda).
            if (Segurar is { } segurar) await segurar.Task.WaitAsync(cancellationToken);
            return new ResultadoDaValidacaoDto(Situacao, hashDoArtefato);
        }

        public volatile TaskCompletionSource? Segurar;

        private int chamadas;
        public int Chamadas => Volatile.Read(ref chamadas);
        public volatile SituacaoDaValidacao Situacao = SituacaoDaValidacao.Aprovada;
        // Chamado durante a validação: o que muda no mundo enquanto build e testes rodam.
        public volatile Action? AoValidar;
    }

    private sealed class EspacoFalso : IEspacoDoHost
    {
        public volatile bool Cheio;
        // Enche quando quem lê é a criação da worktree: o disco acaba depois da conferência do começo do passo.
        public volatile bool EncheNaCriacao;
        public string? Falta()
        {
            if (EncheNaCriacao && Environment.StackTrace.Contains("PrepararWorktreeAsync", StringComparison.Ordinal)) Cheio = true;
            return Cheio ? "Sem espaço em disco para as worktrees" : null;
        }

        public string? Esgotado() => Cheio ? "Sem espaço em disco para as worktrees" : null;
    }

    private sealed class CiFalso : IAcompanhamentoDeCiAppService, IRepositoriosDeCi
    {
        private static readonly ConexaoDeCi Conexao = new("ci-dante", "secret://host/DANTE_CI_DANTE");

        public EstadoDoCheckDeCi Estado { get; set; } = EstadoDoCheckDeCi.EmAndamento;
        public GitHubSimulado GitHub { get; set; } = null!;
        // #240 (AD-165): com o CI inacessível, toda leitura dele falha. A correção devolvida não depende dele para voltar à revisão.
        public volatile bool Inacessivel;

        public RepositorioDeCi Resolver(string alias) => new(alias, "dono/app", null, Conexao);

        public Task<SituacaoDoCiDoPullRequestDto> ConsultarPullRequestAsync(PedidoDeCiDoPullRequestDto pedido,
            CancellationToken cancellationToken = default)
        {
            if (Inacessivel) throw new HttpRequestException("CI inacessível no teste.");
            var pr = GitHub.Prs.Single(p => p.Numero == pedido.NumeroDoPr);
            var consulta = new ConsultaDeCi(new RepositorioDeCi(pedido.AliasExplicito!, "dono/app", 42, Conexao), pr.Head, pr.Numero);
            return Task.FromResult(new SituacaoDoCiDoPullRequestDto
            {
                NumeroDoPr = pr.Numero,
                // O estado é o da PR no GitHub simulado: mesclada ou fechada lá, mesclada ou fechada aqui (#497, AD-163).
                PullRequest = new PullRequestDeCiDto(consulta.Repositorio, pr.Numero, pr.Head, pr.Estado switch
                    {
                        "merged" => EstadoDoPullRequestDeCi.Mesclado,
                        "closed" => EstadoDoPullRequestDeCi.Fechado,
                        _ => EstadoDoPullRequestDeCi.Aberto
                    }, false, false, "PR",
                    new Uri($"https://github.com/dono/app/pull/{pr.Numero}")),
                Check = new CheckAgregadoDeCiDto { Consulta = consulta, Estado = Estado, ObtidoEm = DateTimeOffset.UtcNow }
            });
        }
    }
}
