using Dante.Application;
using Dante.Application.Catalogo;
using Dante.Domain.Catalogo;
using Dante.Infrastructure;
using Dante.Infrastructure.Data.Modulos;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Dante.Tests;

// #408 (AD-115): skills contra PostgreSQL real e descartável (DANTE_TEST_POSTGRES), no schema catalogo. Cada teste cria e
// remove um banco aleatório; sem a variável, os testes são pulados explicitamente.
[Collection("AdministracaoConsole")]
public sealed class SkillsPostgreSqlTests : IDisposable
{
    private readonly DirectoryInfo temporario = Directory.CreateTempSubdirectory("dante-skills-pg-");

    public void Dispose() => temporario.Delete(recursive: true);

    [PostgreSqlFact]
    public async Task VersoesPersistemIntegrasEReimportarNaoCriaVersao()
    {
        await using var banco = await ModuloAsync();
        await using var provider = Provider(banco.ConnectionString);
        var pasta = Pasta(("SKILL.md", SkillsDominioTests.SkillMd), ("roteiros/perguntas.md", "- Qual o cargo? Ação: ç"));
        ImportacaoDeSkillDto v1;
        await using (var escopo = provider.CreateAsyncScope())
            v1 = await Catalogo(escopo).ImportarAsync(pasta, 41);
        await using (var escopo = provider.CreateAsyncScope())
        {
            Assert.False((await Catalogo(escopo).ImportarAsync(pasta, 42)).VersaoCriada);
            await Catalogo(escopo).AtivarAsync("qualificar-contato", 1, v1.HashDoConteudo[..12], 43);
        }
        await using (var escopo = provider.CreateAsyncScope())
        {
            var lida = (await Catalogo(escopo).ObterAsync("qualificar-contato"))!;
            Assert.Equal((1, (int?)1, EstadoDaSkill.Ativa), (lida.NumeroDaVersaoAtual, lida.NumeroDaVersaoAtiva, lida.Estado));
            Assert.True(Assert.Single(lida.Versoes).Integra);
            var concessao = new ConcessaoDeSkill("qualificar-contato", v1.HashDoConteudo);
            var entrega = escopo.ServiceProvider.GetRequiredService<IEntregaDeSkillsAppService>();
            Assert.Single(await entrega.ListarParaSessaoAsync([concessao]));
            Assert.Equal("- Qual o cargo? Ação: ç", await entrega.LerAsync([concessao], "qualificar-contato", "roteiros/perguntas.md"));
        }
        Assert.Equal(1L, await Escalar(banco, "SELECT count(*) FROM catalogo.versoes_de_skill"));
        // O mesmo hash nunca vira duas versões da mesma skill, nem por fora do caso de uso.
        Assert.Equal(PostgresErrorCodes.UniqueViolation, (await Assert.ThrowsAsync<PostgresException>(() => Executar(banco,
            """
            INSERT INTO catalogo.versoes_de_skill (id, id_skill, numero, descricao, conteudo, hash_do_conteudo, id_do_autor, criada_em)
            SELECT gen_random_uuid(), id_skill, 2, descricao, conteudo, hash_do_conteudo, 1, now() FROM catalogo.versoes_de_skill
            """))).SqlState);
    }

    // A entrega confere o estado gravado a cada lista e leitura: um escopo que já carregou a skill ativa não continua
    // liberando o hash antigo depois que outro escopo desativa a skill ou ativa outra versão.
    [PostgreSqlFact]
    public async Task MudancaEmOutroEscopoValeNaEntregaDoEscopoJaAberto()
    {
        await using var banco = await ModuloAsync();
        await using var provider = Provider(banco.ConnectionString);
        var pasta = Pasta(("SKILL.md", SkillsDominioTests.SkillMd), ("apoio.md", "v1"));
        ImportacaoDeSkillDto v1, v2;
        await using (var escopo = provider.CreateAsyncScope())
        {
            v1 = await Catalogo(escopo).ImportarAsync(pasta, 1);
            await Catalogo(escopo).AtivarAsync("qualificar-contato", 1, v1.HashDoConteudo, 2);
            File.WriteAllText(Path.Combine(pasta, "apoio.md"), "v2");
            v2 = await Catalogo(escopo).ImportarAsync(pasta, 1);
        }
        var concessaoV1 = new ConcessaoDeSkill("qualificar-contato", v1.HashDoConteudo);
        var concessaoV2 = new ConcessaoDeSkill("qualificar-contato", v2.HashDoConteudo);

        await using var sessao = provider.CreateAsyncScope();
        var entrega = sessao.ServiceProvider.GetRequiredService<IEntregaDeSkillsAppService>();
        // O mesmo escopo também carrega a skill rastreada pelo catálogo, como faria um host que usa os dois.
        Assert.NotNull(await Catalogo(sessao).ObterAsync("qualificar-contato"));
        Assert.Single(await entrega.ListarParaSessaoAsync([concessaoV1]));
        Assert.Equal("v1", await entrega.LerAsync([concessaoV1], "qualificar-contato", "apoio.md"));

        // Outra versão ativada em outro escopo: o hash antigo deixa de valer no escopo aberto.
        await using (var outro = provider.CreateAsyncScope())
            await Catalogo(outro).AtivarAsync("qualificar-contato", 2, v2.HashDoConteudo, 3);
        Assert.Empty(await entrega.ListarParaSessaoAsync([concessaoV1]));
        Assert.Equal("", await entrega.ListaCurtaAsync([concessaoV1]));
        await Assert.ThrowsAsync<InvalidOperationException>(() => entrega.LerAsync([concessaoV1], "qualificar-contato", "apoio.md"));
        Assert.Equal("v2", await entrega.LerAsync([concessaoV2], "qualificar-contato", "apoio.md"));

        // Desativada em outro escopo: nada chega ao escopo aberto, nem lista nem leitura.
        await using (var outro = provider.CreateAsyncScope())
            await Catalogo(outro).DesativarAsync("qualificar-contato");
        Assert.Empty(await entrega.ListarParaSessaoAsync([concessaoV2]));
        Assert.Equal("", await entrega.ListaCurtaAsync([concessaoV2]));
        await Assert.ThrowsAsync<InvalidOperationException>(() => entrega.LerAsync([concessaoV2], "qualificar-contato"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => entrega.LerAsync([concessaoV2], "qualificar-contato", "apoio.md"));
    }

    [PostgreSqlFact]
    public async Task BancoRecusaAlterarVersaoDecisaoENomeEVersaoAtivaSemDecisao()
    {
        await using var banco = await ModuloAsync();
        await using var provider = Provider(banco.ConnectionString);
        var pasta = Pasta(("SKILL.md", SkillsDominioTests.SkillMd));
        await using (var escopo = provider.CreateAsyncScope())
        {
            var v1 = await Catalogo(escopo).ImportarAsync(pasta, 1);
            await Catalogo(escopo).AtivarAsync("qualificar-contato", 1, v1.HashDoConteudo, 2);
            File.WriteAllText(Path.Combine(pasta, "apoio.md"), "novo");
            await Catalogo(escopo).ImportarAsync(pasta, 1);
        }
        foreach (var sql in new[]
                 {
                     "UPDATE catalogo.versoes_de_skill SET id_do_autor = 9",
                     "DELETE FROM catalogo.versoes_de_skill",
                     "UPDATE catalogo.ativacoes_de_skill SET id_do_autor = 9",
                     "DELETE FROM catalogo.ativacoes_de_skill",
                     "UPDATE catalogo.skills SET nome = 'outra'",
                     "DELETE FROM catalogo.skills",
                     // Apontar a ativa para a v2 sem decisão: recusado no commit pela constraint trigger adiada.
                     """
                     UPDATE catalogo.skills s SET id_versao_ativa = v.id, numero_da_versao_ativa = v.numero
                     FROM catalogo.versoes_de_skill v WHERE v.id_skill = s.id AND v.numero = 2
                     """,
                     // Decisão com hash que não é o da versão: recusada na inserção.
                     """
                     INSERT INTO catalogo.ativacoes_de_skill (id, id_skill, id_versao_da_skill, numero_da_versao, hash_aprovado, id_do_autor, em)
                     SELECT gen_random_uuid(), v.id_skill, v.id, v.numero, repeat('b', 64), 1, now()
                     FROM catalogo.versoes_de_skill v WHERE v.numero = 2
                     """
                 })
            Assert.Equal(PostgresErrorCodes.RestrictViolation,
                (await Assert.ThrowsAsync<PostgresException>(() => Executar(banco, sql))).SqlState);
        Assert.Equal(PostgresErrorCodes.CheckViolation, (await Assert.ThrowsAsync<PostgresException>(() =>
            Executar(banco, "UPDATE catalogo.skills SET estado = 0"))).SqlState);
    }

    [PostgreSqlFact]
    public async Task DesfazerAMigrationRemoveAsSkillsEMantemOSchema()
    {
        await using var banco = await ModuloAsync();
        await using (var contexto = ModulosDePersistencia.Catalogo.CriarContexto(banco.ConnectionString))
            await contexto.GetService<IMigrator>().MigrateAsync("20261218045105_SchemaDeCatalogo");
        Assert.Equal(0L, await Escalar(banco,
            "SELECT count(*) FROM information_schema.tables WHERE table_schema = 'catalogo' AND table_name LIKE '%skill%'"));
        Assert.Equal(0L, await Escalar(banco,
            "SELECT count(*) FROM pg_proc p JOIN pg_namespace n ON n.oid = p.pronamespace WHERE n.nspname = 'catalogo'"));
        Assert.Equal(1L, await Escalar(banco, "SELECT count(*) FROM pg_namespace WHERE nspname = 'catalogo'"));
    }

    private string Pasta(params (string Caminho, string Conteudo)[] arquivos)
    {
        var raiz = Path.Combine(temporario.FullName, Guid.NewGuid().ToString("N"));
        foreach (var (caminho, conteudo) in arquivos)
        {
            var completo = Path.Combine(raiz, caminho);
            Directory.CreateDirectory(Path.GetDirectoryName(completo)!);
            File.WriteAllText(completo, conteudo);
        }
        return raiz;
    }

    private static ICatalogoDeSkillsAppService Catalogo(AsyncServiceScope escopo) =>
        escopo.ServiceProvider.GetRequiredService<ICatalogoDeSkillsAppService>();

    private static ServiceProvider Provider(string connectionString) =>
        new ServiceCollection().AddLogging().AddApplication().AddInfrastructure(
            new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:Dante"] = connectionString,
                ["Orquestracao:Habilitada"] = "true"
            }).Build()).BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });

    // Banco descartável da suíte: migra só o módulo, direto pelo contexto (a barreira do comando é coberta em
    // ModulosDePersistenciaTests).
    private static async Task<Banco> ModuloAsync()
    {
        var banco = await Banco.CriarAsync(migrar: false);
        await using var contexto = ModulosDePersistencia.Catalogo.CriarContexto(banco.ConnectionString);
        await contexto.Database.MigrateAsync();
        return banco;
    }

    private static async Task Executar(Banco banco, string sql)
    {
        await using var conexao = new NpgsqlConnection(banco.ConnectionString);
        await conexao.OpenAsync();
        await using var comando = new NpgsqlCommand(sql, conexao);
        await comando.ExecuteNonQueryAsync();
    }

    private static async Task<long> Escalar(Banco banco, string sql)
    {
        await using var conexao = new NpgsqlConnection(banco.ConnectionString);
        await conexao.OpenAsync();
        await using var comando = new NpgsqlCommand(sql, conexao);
        return Convert.ToInt64(await comando.ExecuteScalarAsync());
    }
}
