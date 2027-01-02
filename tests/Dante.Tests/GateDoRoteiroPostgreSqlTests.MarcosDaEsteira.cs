using Dante.Application.Comum;
using Dante.Application.Esteira;
using Dante.Application.Execucoes;
using Dante.Domain.Agentes;
using Dante.Domain.Execucoes;
using Dante.Domain.Grupos;
using Dante.Worker.Execucoes;
using Dante.Infrastructure.Data.Orquestracao;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using static Dante.Tests.FilaDuravelPostgreSqlTests;

namespace Dante.Tests;

// #478 (AD-153): a migration dos marcos da esteira contra PostgreSQL descartável (DANTE_TEST_POSTGRES), com linhas reais do ledger:
// execuções, eventos, um roteiro com veredito e decisão, autorizações com eventos e uma Issue da esteira. Aqui porque o roteiro no gate
// é a forma real de ter veredito gravado.
public sealed partial class GateDoRoteiroPostgreSqlTests
{
    internal const string MigrationAnteriorAosMarcos = "20261221142106_AutorizacaoPorProjeto";
    private const string MigrationDosMarcos = "20261221232437_MarcosDaEsteira";

    [PostgreSqlFact]
    public async Task MigrationDosMarcosSoAcrescentaEReverteSemTocarNoLedger()
    {
        var dante = temp.Criar("dante");
        await using var banco = await FilaAsync();
        await using (var provider = ProviderDeRoteiro(banco.ConnectionString, dante))
        {
            var gate = await RoteiroNoGateAsync(provider, dante, registrarVeredito: true);
            await RoteirosAsync(provider, r => r.DecidirAsync(Proprietario(), gate.Codigo,
                new DecisaoHumanaDto(TipoDeDecisaoHumana.Aprovar, gate.HashDoArtefato[..12])));
            await MarcosDaEsteiraPostgreSqlTests.LedgerDaEsteiraAsync(provider, DateTimeOffset.UtcNow.AddHours(-1));
        }
        Assert.True(await Escalar(banco, "SELECT count(*) FROM orquestracao.vereditos_de_revisao") > 0);
        Assert.True(await Escalar(banco, "SELECT count(*) FROM orquestracao.eventos_da_autorizacao") > 0);
        Assert.True(await Escalar(banco, "SELECT count(*) FROM orquestracao.marcos_da_esteira") > 0);
        await using var contexto = new OrquestracaoDbContext(OrquestracaoDbContextFactory.Opcoes(banco.ConnectionString));
        // A comparação é só da migration dos marcos: as seguintes a ela saem antes.
        await contexto.GetService<IMigrator>().MigrateAsync(MigrationDosMarcos);
        var conteudo = await MarcosDaEsteiraPostgreSqlTests.ConteudoAsync(banco);
        var estrutura = await MarcosDaEsteiraPostgreSqlTests.EstruturaAsync(banco);

        // Com linhas na tabela nova, reverter tira só o que a migration criou.
        await contexto.GetService<IMigrator>().MigrateAsync(MigrationAnteriorAosMarcos);
        Assert.Equal(0L, await Escalar(banco, "SELECT count(*) FROM information_schema.tables WHERE table_schema = 'orquestracao' " +
            "AND table_name = 'marcos_da_esteira'"));
        Assert.Equal(0L, await Escalar(banco, "SELECT count(*) FROM pg_proc WHERE proname = 'proteger_marco_da_esteira'"));
        Assert.Equal(conteudo, await MarcosDaEsteiraPostgreSqlTests.ConteudoAsync(banco));
        Assert.Equal(estrutura, await MarcosDaEsteiraPostgreSqlTests.EstruturaAsync(banco));

        // Da migration anterior, com as mesmas linhas reais: aplicar mantém cada linha com o mesmo conteúdo, e reaplicar funciona.
        await contexto.GetService<IMigrator>().MigrateAsync(MigrationDosMarcos);
        Assert.Equal(conteudo, await MarcosDaEsteiraPostgreSqlTests.ConteudoAsync(banco));
        Assert.Equal(estrutura, await MarcosDaEsteiraPostgreSqlTests.EstruturaAsync(banco));
        Assert.Equal(0L, await Escalar(banco, "SELECT count(*) FROM orquestracao.marcos_da_esteira"));
        Assert.Equal(1L, await Escalar(banco, "SELECT count(*) FROM pg_trigger WHERE tgname = 'trg_marcos_da_esteira_protegidos'"));
        await contexto.Database.MigrateAsync();
        Assert.Empty(await contexto.Database.GetPendingMigrationsAsync());
        Assert.False(contexto.Database.HasPendingModelChanges());
    }

    // A correção que o revisor pede (RequerCorrecoes) agenda o passo corrigir direto, sem passar pelo gate: ela conta na Issue entregue
    // como a pedida pela pessoa no gate. Ledger real: roteiro implementar → revisar (requer correções) → corrigir → revisar (aprovado) →
    // gate → aprovado, e a Issue da esteira entregue no período.
    [PostgreSqlFact]
    public async Task CorrecaoPedidaPeloRevisorContaNaIssueEntregue()
    {
        var dante = temp.Criar("dante");
        await using var banco = await FilaAsync();
        await using var provider = ProviderDeRoteiro(banco.ConnectionString, dante);
        var criado = await CriarRoteiroAsync(provider, dante, "implemente o endpoint de saúde", 2);
        var gerenciador = provider.GetRequiredService<IGerenciadorDeWorktrees>();
        var implementar = (await ReivindicarAsync(provider, Processador("host-a")))!;
        var planejada = await gerenciador.PlanejarAsync(dante, criado.Execucao.Numero, "codex-dev");
        var reservada = Assert.Single(await ReservasAsync(provider, s => s.ReservarAsync(implementar.Posse,
            implementar.IdEtapa!.Value, [planejada], "host-a")));
        await gerenciador.CriarOuAdotarAsync(reservada.Planejada);
        var pronta = Assert.Single(await ReservasAsync(provider, s => s.MarcarProntasAsync(implementar.Posse, criado.Execucao.IdExecucao)));
        await AppAsync(provider, f => f.IniciarEtapaAsync(implementar.Posse, implementar.IdEtapa!.Value));
        File.WriteAllText(Path.Combine(pronta.Caminho, "resultado.txt"), "feito pelo implementador\n");
        await RoteirosAsync(provider, r => r.ConcluirPassoAsync(implementar.Posse, implementar.IdEtapa!.Value,
            new ConclusaoDoPassoDto(new ResultadoDaEtapaDto(EstadoDaEtapa.Concluida))));
        var revisar = (await ReivindicarAsync(provider, Processador("host-a")))!;
        await AppAsync(provider, f => f.IniciarEtapaAsync(revisar.Posse, revisar.IdEtapa!.Value));
        var pedido = await RoteirosAsync(provider, r => r.ConcluirPassoAsync(revisar.Posse, revisar.IdEtapa!.Value,
            new ConclusaoDoPassoDto(new ResultadoDaEtapaDto(EstadoDaEtapa.Concluida), VereditoDeRevisao.RequerCorrecoes, new string('c', 64))));
        Assert.Equal((TipoDePassoDoRoteiro?)TipoDePassoDoRoteiro.Corrigir, pedido.ProximoPasso);
        var corrigir = (await ReivindicarAsync(provider, Processador("host-a")))!;
        await AppAsync(provider, f => f.IniciarEtapaAsync(corrigir.Posse, corrigir.IdEtapa!.Value));
        File.WriteAllText(Path.Combine(pronta.Caminho, "resultado.txt"), "corrigido\n");
        await RoteirosAsync(provider, r => r.ConcluirPassoAsync(corrigir.Posse, corrigir.IdEtapa!.Value,
            new ConclusaoDoPassoDto(new ResultadoDaEtapaDto(EstadoDaEtapa.Concluida))));
        var revisarDeNovo = (await ReivindicarAsync(provider, Processador("host-a")))!;
        await AppAsync(provider, f => f.IniciarEtapaAsync(revisarDeNovo.Posse, revisarDeNovo.IdEtapa!.Value));
        var hash = (await gerenciador.ResumirAlteracoesAsync(pronta.Planejada, 0)).Hash;
        var gate = await RoteirosAsync(provider, r => r.ConcluirPassoAsync(revisarDeNovo.Posse, revisarDeNovo.IdEtapa!.Value,
            new ConclusaoDoPassoDto(new ResultadoDaEtapaDto(EstadoDaEtapa.Concluida), VereditoDeRevisao.Aprovado, hash)));
        Assert.True(gate.GateAberto);
        await RoteirosAsync(provider, r => r.DecidirAsync(Proprietario(), criado.Execucao.Codigo,
            new DecisaoHumanaDto(TipoDeDecisaoHumana.Aprovar, hash[..12])));

        // A Issue da esteira dessa execução, assumida e entregue no período: a transição vai ao ledger na mesma gravação.
        var inicio = DateTimeOffset.UtcNow.AddHours(-2);
        await using (var escopo = provider.CreateAsyncScope())
        {
            var s = escopo.ServiceProvider;
            var unidade = s.GetRequiredService<IUnitOfWorkDaOrquestracao>();
            var autorizacao = AutorizacaoPrevia.Permanente("@dante", LedgerChannel.Telegram, Dono, new string('a', 64),
                [AutorizacaoPreviaDominioTests.Grupo], AutorizacaoPrevia.AcoesAutorizaveis, 4, 3, inicio.AddMinutes(-1));
            await s.GetRequiredService<IAutorizacaoPreviaRepository>().AdicionarAsync(autorizacao);
            await unidade.SalvarAlteracoesAsync();
            autorizacao.Confirmar(LedgerChannel.Telegram, Dono, autorizacao.Hash, inicio.AddMinutes(-1));
            var execucao = (await s.GetRequiredService<IExecucaoRepository>().ObterPorIdAsync(criado.Execucao.IdExecucao))!;
            var issue = new IssueDaEsteira(autorizacao, execucao, 5, inicio);
            await s.GetRequiredService<IIssueDaEsteiraRepository>().AdicionarAsync(issue);
            await unidade.SalvarAlteracoesAsync();
            issue.Entregar(inicio.AddHours(1));
            await unidade.SalvarAlteracoesAsync();
        }

        await using var leitor = provider.CreateAsyncScope();
        var fatos = await leitor.ServiceProvider.GetRequiredService<ILeituraDoRelatorioDaEsteira>().LerAsync(inicio, DateTimeOffset.UtcNow);
        Assert.Equal(1, fatos.CorrecoesPorExecucao.GetValueOrDefault(criado.Execucao.IdExecucao));
        var relatorio = RelatorioDaEsteira.Calcular(fatos with { InicioDaMedicao = inicio }, inicio, DateTimeOffset.UtcNow);
        var projeto = relatorio.Projetos.Single(p => p.Alias == "@dante");
        Assert.Equal((1, 1, 1d), (projeto.Entregues, projeto.Correcoes, projeto.CorrecoesPorEntregue!.Value));
    }
}

// #478 (AD-153): os marcos só são acrescentados, e o relatório é refeito só do banco, de qualquer processo, depois de um reinício.
[Collection("FilaDuravel")]
public sealed class MarcosDaEsteiraPostgreSqlTests
{
    private const string Tabela = "orquestracao.marcos_da_esteira";

    [PostgreSqlFact]
    public async Task MarcosSoSaoAcrescentados()
    {
        await using var banco = await FilaAsync();
        await using (var provider = Provider(banco.ConnectionString))
        {
            await Registro(provider, r => r.IniciarAsync(Guid.NewGuid(), [new(AgentKind.Claude, 2), new(AgentKind.Codex, 1)], DateTimeOffset.UtcNow));
            await LedgerDaEsteiraAsync(provider, DateTimeOffset.UtcNow.AddHours(-1));
        }
        var total = await Escalar(banco, $"SELECT count(*) FROM {Tabela}");
        Assert.Equal(4L, total);
        foreach (var sql in new[] { $"UPDATE {Tabela} SET valor = 9", $"DELETE FROM {Tabela}", $"UPDATE {Tabela} SET quando = now()" })
            Assert.Equal(PostgresErrorCodes.RestrictViolation, (await Assert.ThrowsAsync<PostgresException>(() => Executar(banco, sql))).SqlState);
        Assert.Equal(total, await Escalar(banco, $"SELECT count(*) FROM {Tabela}"));
        // Cada tipo com o que o identifica; o motivo só do relatório nunca é gravado.
        Assert.Equal(PostgresErrorCodes.CheckViolation, (await Assert.ThrowsAsync<PostgresException>(() => Executar(banco,
            $"INSERT INTO {Tabela} (id, tipo, quando) VALUES (gen_random_uuid(), 0, now())"))).SqlState);
        Assert.Equal(PostgresErrorCodes.CheckViolation, (await Assert.ThrowsAsync<PostgresException>(() => Executar(banco,
            $"INSERT INTO {Tabela} (id, tipo, quando, alias, motivo) VALUES (gen_random_uuid(), 4, now(), '@app', " +
            $"{(int)MotivoDaOciosidade.OutroProvedor})"))).SqlState);
    }

    [PostgreSqlFact]
    public async Task RelatorioEhRefeitoSoDoBancoDepoisDoReinicio()
    {
        await using var banco = await FilaAsync();
        var t0 = new DateTimeOffset(DateTimeOffset.UtcNow.AddHours(-4).Ticks / TimeSpan.TicksPerMinute * TimeSpan.TicksPerMinute, TimeSpan.Zero);
        var (a, b) = (Guid.NewGuid(), Guid.NewGuid());
        await using (var worker = Provider(banco.ConnectionString))
        {
            await Registro(worker, r => r.IniciarAsync(a, [new(AgentKind.Claude, 2), new(AgentKind.Codex, 1)], t0));
            await Registro(worker, r => r.RegistrarSelecaoAsync("@app", null, MotivoDaOciosidade.SemIssueElegivel, false, [], t0));
            await Registro(worker, r => r.PresencaAsync(a, t0.AddMinutes(10)));
            // O Worker cai aqui, sem marco de fim.
        }
        await using (var reiniciado = Provider(banco.ConnectionString))
        {
            await Registro(reiniciado, r => r.IniciarAsync(b, [new(AgentKind.Claude, 2), new(AgentKind.Codex, 1)], t0.AddHours(1)));
            // A seleção do reinício é a mesma do banco: nada novo.
            Assert.False(await Registro(reiniciado, r => r.RegistrarSelecaoAsync("@app", null, MotivoDaOciosidade.SemIssueElegivel, false, [],
                t0.AddHours(1))));
            await LedgerDaEsteiraAsync(reiniciado, t0.AddMinutes(70));
            await Registro(reiniciado, r => r.EncerrarAsync(b, t0.AddHours(2)));
        }

        // Outro processo, nada em memória.
        await using var leitor = Provider(banco.ConnectionString);
        await using var escopo = leitor.CreateAsyncScope();
        var relatorio = escopo.ServiceProvider.GetRequiredService<IRelatorioDaEsteiraAppService>();
        var r = await relatorio.GerarAsync(t0.ToOffset(TimeSpan.FromHours(-3)), t0.AddHours(3));
        Assert.Equal(t0, r.MedidoDesde);
        Assert.Equal(73 / 60d, r.HorasDisponiveis, 6);
        Assert.Equal(107 / 60d, r.HorasIndisponiveis, 6);
        Assert.Equal(0d, r.HorasSemMedicao);
        var claude = r.Vagas.Single(v => v.Provedor == AgentKind.Claude);
        Assert.Equal(2 * 73 / 60d, claude.HorasDisponiveis, 6);
        Assert.Equal(2 * 73 / 60d, claude.ComTrabalho.Sum(h => h.Horas) + claude.SemTrabalho.Sum(h => h.Horas), 6);
        var app = r.Projetos.Single(p => p.Alias == "@app");
        Assert.Equal((1, 1), (app.Assumidas, app.Intervencoes.AjustesDeAutorizacao));

        // O estado no início do período vem do último marco de cada chave antes dele: Boot, capacidade e seleção.
        var depois = await relatorio.GerarAsync(t0.AddMinutes(5), t0.AddHours(3));
        Assert.Equal(68 / 60d, depois.HorasDisponiveis, 6);
        Assert.Equal(0d, depois.HorasSemMedicao);
        var codex = depois.Vagas.Single(v => v.Provedor == AgentKind.Codex);
        Assert.Equal(68 / 60d, codex.HorasDisponiveis, 6);
        // A seleção gravada antes do período continua valendo nele: sem Issue elegível o tempo todo.
        Assert.Equal(68 / 60d, codex.SemTrabalho.Single(h => h.Motivo == MotivoDaOciosidade.SemIssueElegivel).Horas, 6);
    }

    // Uma autorização confirmada, com o evento dela, e a Issue assumida por ela no instante dado: a transição é marcada na mesma gravação.
    internal static async Task LedgerDaEsteiraAsync(IServiceProvider provider, DateTimeOffset quando)
    {
        var raiz = (await CriarAsync(provider, "esteira:" + Guid.NewGuid())).Execucao;
        await using var escopo = provider.CreateAsyncScope();
        var s = escopo.ServiceProvider;
        var unidade = s.GetRequiredService<IUnitOfWorkDaOrquestracao>();
        var autorizacao = AutorizacaoPrevia.Permanente("@app", AprovacaoDeAcaoDominioTests.Canal, AprovacaoDeAcaoDominioTests.Dono,
            new string('a', 64), [AutorizacaoPreviaDominioTests.Grupo], AutorizacaoPrevia.AcoesAutorizaveis, 4, 3, quando.AddMinutes(-1));
        await s.GetRequiredService<IAutorizacaoPreviaRepository>().AdicionarAsync(autorizacao);
        await unidade.SalvarAlteracoesAsync();
        autorizacao.Confirmar(AprovacaoDeAcaoDominioTests.Canal, AprovacaoDeAcaoDominioTests.Dono, autorizacao.Hash, quando.AddMinutes(-1));
        await s.GetRequiredService<IEventoDaAutorizacaoRepository>().AdicionarAsync(new EventoDaAutorizacao(autorizacao,
            TipoDeEventoDaAutorizacao.Confirmada, "telegram:1001", quando.AddMinutes(-1)));
        await s.GetRequiredService<IIssueDaEsteiraRepository>().AdicionarAsync(new IssueDaEsteira(autorizacao, raiz, 5, quando));
        await unidade.SalvarAlteracoesAsync();
    }

    private static async Task<bool> Registro(IServiceProvider provider, Func<IRegistroDaEsteira, Task> acao)
    {
        await using var escopo = provider.CreateAsyncScope();
        await acao(escopo.ServiceProvider.GetRequiredService<IRegistroDaEsteira>());
        return true;
    }

    private static async Task<bool> Registro(IServiceProvider provider, Func<IRegistroDaEsteira, Task<bool>> acao)
    {
        await using var escopo = provider.CreateAsyncScope();
        return await acao(escopo.ServiceProvider.GetRequiredService<IRegistroDaEsteira>());
    }

    // Quantas linhas e o hash do conteúdo de cada tabela do ledger, fora a dos marcos e o histórico das migrations.
    internal static async Task<IReadOnlyDictionary<string, string>> ConteudoAsync(Banco banco)
    {
        var tabelas = await TextosAsync(banco, "SELECT table_name FROM information_schema.tables WHERE table_schema = 'orquestracao' " +
            "AND table_type = 'BASE TABLE' AND table_name <> 'marcos_da_esteira' AND table_name NOT LIKE '\\_\\_%' ORDER BY table_name");
        var conteudo = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (var tabela in tabelas)
            conteudo[tabela] = (await TextosAsync(banco, $"SELECT count(*)::text || ':' || md5(coalesce(string_agg(t::text, '|' ORDER BY " +
                $"t::text), '')) FROM orquestracao.\"{tabela}\" t"))[0];
        Assert.Contains("execucoes", conteudo.Keys);
        return conteudo;
    }

    // Colunas, restrições, índices, triggers e funções do schema, fora o que é dos marcos.
    internal static async Task<IReadOnlyList<string>> EstruturaAsync(Banco banco) => await TextosAsync(banco, """
        SELECT 'coluna ' || table_name || '.' || column_name || ' ' || data_type || ' ' || is_nullable || ' ' || coalesce(column_default, '')
        FROM information_schema.columns WHERE table_schema = 'orquestracao' AND table_name <> 'marcos_da_esteira'
        UNION ALL
        SELECT 'restricao ' || c.conrelid::regclass::text || ' ' || c.conname || ' ' || pg_get_constraintdef(c.oid)
        FROM pg_constraint c JOIN pg_namespace n ON n.oid = c.connamespace
        WHERE n.nspname = 'orquestracao' AND c.conrelid::regclass::text NOT LIKE '%marcos_da_esteira%'
        UNION ALL
        SELECT 'indice ' || indexdef FROM pg_indexes WHERE schemaname = 'orquestracao' AND tablename <> 'marcos_da_esteira'
        UNION ALL
        SELECT 'trigger ' || t.tgrelid::regclass::text || ' ' || t.tgname FROM pg_trigger t JOIN pg_class r ON r.oid = t.tgrelid
        JOIN pg_namespace n ON n.oid = r.relnamespace WHERE n.nspname = 'orquestracao' AND NOT t.tgisinternal AND r.relname <> 'marcos_da_esteira'
        UNION ALL
        SELECT 'funcao ' || p.proname || ' ' || md5(p.prosrc) FROM pg_proc p JOIN pg_namespace n ON n.oid = p.pronamespace
        WHERE n.nspname = 'orquestracao' AND p.proname <> 'proteger_marco_da_esteira'
        ORDER BY 1
        """);

    private static async Task<IReadOnlyList<string>> TextosAsync(Banco banco, string sql)
    {
        await using var conexao = new NpgsqlConnection(banco.ConnectionString);
        await conexao.OpenAsync();
        await using var comando = new NpgsqlCommand(sql, conexao);
        await using var leitor = await comando.ExecuteReaderAsync();
        var textos = new List<string>();
        while (await leitor.ReadAsync()) textos.Add(leitor.GetString(0));
        return textos;
    }
}
