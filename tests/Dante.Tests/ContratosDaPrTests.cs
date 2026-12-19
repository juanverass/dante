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

// #473 (AD-151): as ações que a esteira precisa para cuidar da PR já aberta existem como contrato. O avanço da branch ganhou
// executor na #416 (AD-131); o disparo do CI continua sem.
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
        // As duas ações dos contratos, por lista explícita (não pelo SemConsumidor, que muda conforme ganham executor).
        Assert.Equal([CatalogoDeAcoes.DispararCi, CatalogoDeAcoes.AtualizarBranch], Contratos().Select(c => c.Acao));
        Assert.Contains(CatalogoDeAcoes.DispararCi.Nome, AutorizacaoPrevia.AcoesAutorizaveis);
        Assert.Contains(CatalogoDeAcoes.AtualizarBranch.Nome, AutorizacaoPrevia.AcoesAutorizaveis);
        // As da plataforma (#407, AD-113) também ficam sem consumidor, mas esperam a autorização por projeto.
        Assert.All(CatalogoDeAcoes.SemConsumidor.Except(CatalogoDeAcoes.DaPlataforma), a => Assert.Contains(a.Nome, AutorizacaoPrevia.AcoesAutorizaveis));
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
        Assert.True(Com(CatalogoDeAcoes.AtualizarBranch.Nome).Cobre(CatalogoDeAcoes.AtualizarBranch.Nome, "@app", quando));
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
            if (CatalogoDeAcoes.SemConsumidor.Contains(acao))
            {
                Assert.Equal(ResultadoDaExecucaoDeAcao.SemExecutor, resultado!.Resultado);
                Assert.Contains("não tem executor", Dante.Worker.Telegram.TelegramAprovacoesDeAcao.Execucao(resultado));
                Assert.Equal(1L, await Escalar(banco, "SELECT count(*) FROM orquestracao.aprovacoes_de_acao WHERE " +
                    $"id = '{pedido.Id}' AND estado = {(int)EstadoDaAprovacaoDeAcao.Aprovada} AND iniciada_em IS NULL"));
                continue;
            }
            // #416 (AD-131): o avanço da branch ganhou executor. Sem o repositório cadastrado, a remontagem não reproduz o
            // payload: o gateway cancela (Revogada) com o motivo da remontagem impossível, e nada começa (fail-closed).
            Assert.Same(CatalogoDeAcoes.AtualizarBranch, acao);
            Assert.Equal(ResultadoDaExecucaoDeAcao.Revogada, resultado!.Resultado);
            Assert.Equal((EstadoDaAprovacaoDeAcao.Cancelada, AprovacoesDeAcaoAppService.MotivoDoPayloadIrreproduzivel),
                (resultado.Aprovacao!.Estado, resultado.Aprovacao.Motivo));
            Assert.Equal(1L, await Escalar(banco, "SELECT count(*) FROM orquestracao.aprovacoes_de_acao WHERE " +
                $"id = '{pedido.Id}' AND estado = {(int)EstadoDaAprovacaoDeAcao.Cancelada} AND iniciada_em IS NULL AND " +
                $"motivo = '{AprovacoesDeAcaoAppService.MotivoDoPayloadIrreproduzivel}'"));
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
