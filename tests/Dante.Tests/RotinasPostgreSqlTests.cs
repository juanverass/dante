using Dante.Application;
using Dante.Application.Automacao;
using Dante.Domain.Automacao;
using Dante.Infrastructure;
using Dante.Infrastructure.Data.Modulos;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Dante.Tests;

// #409 (AD-118): rotinas contra PostgreSQL real e descartável (DANTE_TEST_POSTGRES), no schema automacao. Cada teste cria
// e remove um banco aleatório; sem a variável, os testes são pulados explicitamente.
[Collection("AdministracaoConsole")]
public sealed class RotinasPostgreSqlTests
{
    [PostgreSqlFact]
    public async Task VersoesEDecisoesPersistemComHashIntegroDepoisDeRecarregar()
    {
        await using var banco = await ModuloAsync();
        await using var provider = Provider(banco.ConnectionString);
        string hashV1;
        await using (var escopo = provider.CreateAsyncScope())
            hashV1 = (await Rotinas(escopo).CriarAsync(new NovaRotinaDto("resumo", CadastroDeRotinasAppServiceTests.Configuracao(), 41)))
                .VersaoAtual!.HashDaConfiguracao;
        await using (var escopo = provider.CreateAsyncScope())
        {
            await Rotinas(escopo).AtivarAsync("resumo", 1, hashV1[..12], 42);
            await Rotinas(escopo).EditarAsync("resumo", CadastroDeRotinasAppServiceTests.Configuracao() with
            {
                Gatilho = GatilhoDaRotina.Continuo(30, "America/Sao_Paulo", [DayOfWeek.Monday], new TimeOnly(8, 0), TimeOnly.MinValue),
                ValidaAte = new DateTimeOffset(2100, 1, 1, 0, 0, 0, TimeSpan.Zero)
            }, 43);
        }
        await using (var escopo = provider.CreateAsyncScope())
        {
            var lida = (await Rotinas(escopo).ObterAsync("resumo"))!;
            Assert.Equal((2, (int?)1, EstadoDaRotina.Ativa), (lida.NumeroDaVersaoAtual, lida.NumeroDaVersaoAtiva, lida.Estado));
            var (v2, v1) = (lida.Versoes[0], lida.Versoes[1]);
            Assert.Equal(hashV1, v1.HashDaConfiguracao);
            Assert.True(v1.Integra && v2.Integra);
            Assert.Equal(TipoDeGatilho.Continuo, v2.Configuracao!.Gatilho.Tipo);
            Assert.Equal(TimeOnly.MinValue, v2.Configuracao.Gatilho.FimDaJanela);
            var decisao = Assert.Single(lida.Ativacoes);
            Assert.Equal((1, hashV1, 42L), (decisao.NumeroDaVersao, decisao.HashAprovado, decisao.IdDoAutor));
        }
        Assert.Equal(1L, await Escalar(banco,
            "SELECT count(*) FROM automacao.versoes_de_rotina WHERE tipo_do_gatilho = 1 AND id_projeto_operacional = '" +
            RotinasDominioTests.Projeto + "'"));
    }

    [PostgreSqlFact]
    public async Task BancoRecusaAlterarOuRemoverVersaoDecisaoENomeOuRemoverRotina()
    {
        await using var banco = await RotinaAtivadaAsync(editarDepois: false);
        foreach (var sql in new[]
                 {
                     "UPDATE automacao.versoes_de_rotina SET id_do_autor = 1",
                     "DELETE FROM automacao.versoes_de_rotina",
                     "UPDATE automacao.ativacoes_de_rotina SET id_do_autor = 1",
                     "DELETE FROM automacao.ativacoes_de_rotina",
                     "UPDATE automacao.rotinas SET nome = 'outra'",
                     "DELETE FROM automacao.rotinas"
                 })
            Assert.Equal(PostgresErrorCodes.RestrictViolation,
                (await Assert.ThrowsAsync<PostgresException>(() => Executar(banco, sql))).SqlState);
        // O gatilho por evento é reservado também no esquema.
        Assert.Equal(PostgresErrorCodes.CheckViolation, (await Assert.ThrowsAsync<PostgresException>(() => Executar(banco,
            """
            INSERT INTO automacao.versoes_de_rotina (id, id_rotina, numero, configuracao, hash_da_configuracao,
                id_projeto_operacional, tipo_do_destinatario, id_destinatario, tipo_do_gatilho, id_do_autor, criada_em)
            SELECT gen_random_uuid(), id, 9, '{}', repeat('a', 64), gen_random_uuid(), 0, gen_random_uuid(), 2, 1, now()
            FROM automacao.rotinas
            """))).SqlState);
        // Arquivada não volta.
        await Executar(banco, "UPDATE automacao.rotinas SET estado = 3");
        Assert.Equal(PostgresErrorCodes.RestrictViolation, (await Assert.ThrowsAsync<PostgresException>(() =>
            Executar(banco, "UPDATE automacao.rotinas SET estado = 1"))).SqlState);
    }

    [PostgreSqlFact]
    public async Task VersaoAtivaSoComDecisaoGravadaComOHashDaquelaVersao()
    {
        await using var banco = await RotinaAtivadaAsync(editarDepois: true);
        // Apontar a ativa para a v2 sem decisão: recusado no commit pela constraint trigger adiada.
        Assert.Equal(PostgresErrorCodes.RestrictViolation, (await Assert.ThrowsAsync<PostgresException>(() => Executar(banco,
            """
            UPDATE automacao.rotinas r SET id_versao_ativa = v.id, numero_da_versao_ativa = v.numero
            FROM automacao.versoes_de_rotina v WHERE v.id_rotina = r.id AND v.numero = 2
            """))).SqlState);
        // Decisão com hash que não é o da versão: recusada na inserção.
        Assert.Equal(PostgresErrorCodes.RestrictViolation, (await Assert.ThrowsAsync<PostgresException>(() => Executar(banco,
            """
            INSERT INTO automacao.ativacoes_de_rotina (id, id_rotina, id_versao_da_rotina, numero_da_versao, hash_aprovado, id_do_autor, em)
            SELECT gen_random_uuid(), v.id_rotina, v.id, v.numero, repeat('b', 64), 1, now()
            FROM automacao.versoes_de_rotina v WHERE v.numero = 2
            """))).SqlState);
        // Inativa com versão ativa (ou ativa sem ela) é recusada pelo esquema.
        Assert.Equal(PostgresErrorCodes.CheckViolation, (await Assert.ThrowsAsync<PostgresException>(() =>
            Executar(banco, "UPDATE automacao.rotinas SET estado = 0"))).SqlState);
    }

    [PostgreSqlFact]
    public async Task DesfazerAMigrationRemoveAsRotinasEMantemOSchema()
    {
        await using var banco = await RotinaAtivadaAsync(editarDepois: false);
        await using (var contexto = ModulosDePersistencia.Automacao.CriarContexto(banco.ConnectionString))
            await contexto.GetService<IMigrator>().MigrateAsync("20261218045101_SchemaDeAutomacao");
        Assert.Equal(0L, await Escalar(banco,
            "SELECT count(*) FROM information_schema.tables WHERE table_schema = 'automacao' AND table_name LIKE '%rotina%'"));
        Assert.Equal(0L, await Escalar(banco,
            "SELECT count(*) FROM pg_proc p JOIN pg_namespace n ON n.oid = p.pronamespace WHERE n.nspname = 'automacao'"));
        Assert.Equal(1L, await Escalar(banco, "SELECT count(*) FROM pg_namespace WHERE nspname = 'automacao'"));
    }

    private static async Task<Banco> RotinaAtivadaAsync(bool editarDepois)
    {
        var banco = await ModuloAsync();
        await using var provider = Provider(banco.ConnectionString);
        await using var escopo = provider.CreateAsyncScope();
        var v1 = (await Rotinas(escopo).CriarAsync(new NovaRotinaDto("resumo", CadastroDeRotinasAppServiceTests.Configuracao(), 1)))
            .VersaoAtual!;
        await Rotinas(escopo).AtivarAsync("resumo", 1, v1.HashDaConfiguracao, 2);
        if (editarDepois)
            await Rotinas(escopo).EditarAsync("resumo", CadastroDeRotinasAppServiceTests.Configuracao() with { ExecucoesPorDia = 1 }, 1);
        return banco;
    }

    private static ICadastroDeRotinasAppService Rotinas(AsyncServiceScope escopo) =>
        escopo.ServiceProvider.GetRequiredService<ICadastroDeRotinasAppService>();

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
        await using var contexto = ModulosDePersistencia.Automacao.CriarContexto(banco.ConnectionString);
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
