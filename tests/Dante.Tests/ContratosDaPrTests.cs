using System.Text.Json;
using Dante.Application.Execucoes;
using Dante.Domain.Execucoes;
using Dante.Infrastructure.Data.Orquestracao;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using static Dante.Tests.FilaDuravelPostgreSqlTests;

namespace Dante.Tests;

// #473 (AD-151): as ações que a esteira precisa para cuidar da PR já aberta existem como contrato; só a que ganhou executor (o disparo
// do CI, #417) é executada.
public sealed class ContratosDaPrTests
{
    private const string Canal = "telegram";
    private const long Dono = AprovacaoDeAcaoDominioTests.Dono;

    private static Dictionary<string, string> Ci() => new()
    {
        ["branch"] = "dante/claude/e1", ["head"] = new('a', 40), ["pull_request"] = "7", ["pull_request_id"] = "70",
        ["repositorio_id"] = "42", ["workflow"] = "dante-ci.yml"
    };

    private static Dictionary<string, string> Branch() => new()
    {
        ["arquivos"] = "3", ["base"] = new('b', 40), ["base_branch"] = "main", ["branch"] = "dante/claude/e1", ["commit"] = new('c', 40),
        ["commits"] = "1", ["head"] = new('a', 40), ["issue"] = "9", ["pull_request"] = "7", ["pull_request_id"] = "70", ["repositorio_id"] = "42"
    };

    private static PayloadDaAcao Montar(DefinicaoDeAcao acao, Dictionary<string, string> parametros, Guid? raiz = null, string? alvo = "@dante") =>
        PayloadDaAcao.Montar(acao, raiz ?? Guid.NewGuid(), null, alvo, [], SolicitanteDaAcao.Dono(Canal, Dono), JsonSerializer.Serialize(parametros));

    private static IEnumerable<(DefinicaoDeAcao Acao, Func<Dictionary<string, string>> Validos)> Contratos() =>
        [(CatalogoDeAcoes.DispararCi, Ci), (CatalogoDeAcoes.AtualizarBranch, Branch)];

    [Fact]
    public void PayloadExigeExatamenteOsParametrosEORepositorio()
    {
        foreach (var (acao, validos) in Contratos())
        {
            Assert.Equal(acao.Parametros.Select(p => p.Nome), validos().Keys.Order(StringComparer.Ordinal));
            var raiz = Guid.NewGuid();
            var hash = Montar(acao, validos(), raiz).Hash;
            Assert.Equal(hash, Montar(acao, validos(), raiz).Hash);
            Assert.ThrowsAny<ArgumentException>(() => Montar(acao, validos(), alvo: null));
            Assert.ThrowsAny<ArgumentException>(() => Montar(acao, new(validos()) { ["force"] = "true" }));
            foreach (var nome in validos().Keys)
            {
                var falta = validos();
                falta.Remove(nome);
                Assert.ThrowsAny<ArgumentException>(() => Montar(acao, falta));
            }
            // O head esperado prende o pedido: outro head é outro pedido.
            Assert.NotEqual(hash, Montar(acao, new(validos()) { ["head"] = new('d', 40) }, raiz).Hash);
        }
    }

    [Theory]
    [InlineData("ci.yml", true)]
    [InlineData("dante-ci.yaml", true)]
    [InlineData("../ci.yml", false)]
    [InlineData(".github/workflows/ci.yml", false)]
    [InlineData(".yml", false)]
    [InlineData("ci.yml.sh", false)]
    [InlineData("ci", false)]
    [InlineData("12345", false)]
    [InlineData("c i.yml", false)]
    public void WorkflowEhSoNomeDeArquivo(string workflow, bool aceito)
    {
        void Pedir() => Montar(CatalogoDeAcoes.DispararCi, new(Ci()) { ["workflow"] = workflow });
        if (aceito) Pedir();
        else Assert.ThrowsAny<ArgumentException>(Pedir);
    }

    [Fact]
    public void AutorizacaoPreviaAceitaAsDuasEONovoTetoNaoMudaOHashDeQuemNaoAsPede()
    {
        Assert.All(CatalogoDeAcoes.SemConsumidor, a => Assert.Contains(a.Nome, AutorizacaoPrevia.AcoesAutorizaveis));
        var quando = new DateTimeOffset(2026, 12, 19, 12, 0, 0, TimeSpan.Zero);
        AutorizacaoPrevia Com(params string[] acoes)
        {
            var nova = new AutorizacaoPrevia("@app", Canal, Dono, new string('b', 64), [new GrupoAutorizado("eng", new string('c', 64))], acoes,
                [7], 1, 1, quando, quando.AddDays(1));
            nova.Confirmar(Canal, Dono, nova.Hash, quando);
            return nova;
        }
        Assert.DoesNotContain("disparar_ci", Com(CatalogoDeAcoes.PublicarBranch.Nome).Conteudo);
        Assert.True(Com(CatalogoDeAcoes.DispararCi.Nome).Cobre(CatalogoDeAcoes.DispararCi.Nome, "@app", quando));
        Assert.False(Com(CatalogoDeAcoes.PublicarBranch.Nome).Cobre(CatalogoDeAcoes.AtualizarBranch.Nome, "@app", quando));
    }

    [PostgreSqlFact]
    public async Task BancoAceitaOsContratosNinguemOsExecutaEAMigrationEhReversivel()
    {
        await using var banco = await FilaAsync();
        await using var provider = Provider(banco.ConnectionString);
        foreach (var (acao, validos) in Contratos())
        {
            var raiz = (await CriarAsync(provider, "raiz:" + Guid.NewGuid())).Execucao;
            var pedido = AprovacaoDeAcao.Solicitar(Montar(acao, validos(), raiz.Id), raiz, raiz, null, DateTimeOffset.UtcNow, null);
            await using var escopo = provider.CreateAsyncScope();
            var s = escopo.ServiceProvider;
            await s.GetRequiredService<IAprovacaoDeAcaoRepository>().AdicionarAsync(pedido);
            await s.GetRequiredService<IUnitOfWorkDaOrquestracao>().SalvarAlteracoesAsync();
            pedido.Aprovar(Canal, Dono, pedido.Hash, DateTimeOffset.UtcNow);
            await s.GetRequiredService<IUnitOfWorkDaOrquestracao>().SalvarAlteracoesAsync();
            var resultado = await s.GetRequiredService<IConsumidorDeAcoesAprovadas>().ExecutarAsync(new(Canal, Dono), pedido.Id);
            if (!CatalogoDeAcoes.SemConsumidor.Contains(acao))
            {
                // #417 (AD-132): o disparo do CI ganhou o executor do provedor de código; o contrato e o check do banco são os mesmos.
                Assert.Contains(acao, CatalogoDeAcoes.DoProvedorDeCodigo);
                Assert.NotEqual(ResultadoDaExecucaoDeAcao.SemExecutor, resultado!.Resultado);
                continue;
            }
            Assert.Equal(ResultadoDaExecucaoDeAcao.SemExecutor, resultado!.Resultado);
            Assert.Contains("não tem executor", Dante.Worker.Telegram.TelegramAprovacoesDeAcao.Execucao(resultado));
            Assert.Equal(1L, await Escalar(banco, "SELECT count(*) FROM orquestracao.aprovacoes_de_acao WHERE " +
                $"id = '{pedido.Id}' AND estado = {(int)EstadoDaAprovacaoDeAcao.Aprovada} AND iniciada_em IS NULL"));
        }
        var fora = await Assert.ThrowsAsync<PostgresException>(() => Executar(banco, "ALTER TABLE orquestracao.aprovacoes_de_acao DISABLE TRIGGER USER; " +
            "ALTER TABLE orquestracao.aprovacoes_de_acao DROP CONSTRAINT ck_aprovacoes_de_acao_payload; UPDATE orquestracao.aprovacoes_de_acao SET acao = 'github.merge'"));
        Assert.Equal("ck_aprovacoes_de_acao_acao", fora.ConstraintName);

        await using var limpo = await FilaAsync();
        await using var contexto = new OrquestracaoDbContext(OrquestracaoDbContextFactory.Opcoes(limpo.ConnectionString));
        const string novas = "SELECT count(*) FROM pg_constraint WHERE pg_get_constraintdef(oid) LIKE '%github.disparar_ci%'";
        Assert.Equal(2L, await Escalar(limpo, novas));
        await contexto.GetService<IMigrator>().MigrateAsync("20261218213159_TrocaDeAutorizacao");
        Assert.Equal(0L, await Escalar(limpo, novas));
        await contexto.Database.MigrateAsync();
        Assert.Equal(2L, await Escalar(limpo, novas));
        Assert.False(contexto.Database.HasPendingModelChanges());
    }
}
