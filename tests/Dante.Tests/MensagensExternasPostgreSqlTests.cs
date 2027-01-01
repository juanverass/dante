using Dante.Application.Comunicacao;
using Dante.Domain.Comunicacao;
using Dante.Infrastructure.Data.Comunicacao;
using Dante.Infrastructure.Data.Modulos;
using Dante.Infrastructure.Modulos.Comunicacao;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql;

namespace Dante.Tests;

// #429 (AD-127): o livro de envios, a supressão e os limites contra PostgreSQL real e descartável (DANTE_TEST_POSTGRES), no schema
// comunicacao. Reservas simultâneas, cada uma no seu contexto, não passam do limite; o banco recusa por fora da aplicação o que
// a supressão, os limites e a reserva única proíbem. Sem a variável, os testes são pulados explicitamente.
[Collection("AdministracaoConsole")]
public sealed class MensagensExternasPostgreSqlTests
{
    private static readonly DateTimeOffset Agora = new(2027, 1, 10, 12, 0, 0, TimeSpan.Zero);

    [PostgreSqlFact]
    public async Task ReservasSimultaneasNaoPassamDoLimite()
    {
        await using var banco = await ModuloAsync();
        var projeto = Guid.NewGuid();
        await using (var contexto = Contexto(banco))
        {
            contexto.Add(new LimiteDeEnvio(projeto, 3, 2, 1, Agora));
            await contexto.SaveChangesAsync();
        }

        var tentativas = Enumerable.Range(0, 12).Select(i => Task.Run(async () =>
        {
            await using var contexto = Contexto(banco);
            // Metade para o mesmo destinatário: o limite dele (2) e o do projeto (3) valem juntos.
            var destinatario = i % 2 == 0 ? "ana@exemplo.com" : $"pessoa{i}@exemplo.com";
            return await new ReservasDeEnvio(contexto).ReservarAsync(Envio(projeto, destinatario, $"chave-{i}"));
        })).ToArray();
        var resultados = await Task.WhenAll(tentativas);

        Assert.Equal(3, resultados.Count(r => r is ReservaDeEnvio.Reservada));
        Assert.Equal(3L, await Escalar(banco, $"SELECT count(*) FROM comunicacao.envios_de_mensagem WHERE id_projeto = '{projeto}'"));
        Assert.True(await Escalar(banco,
            $"SELECT count(*) FROM comunicacao.envios_de_mensagem WHERE id_projeto = '{projeto}' AND destinatario = 'ana@exemplo.com'") <= 2);
    }

    [PostgreSqlFact]
    public async Task ReservaUnicaSupressaoEDesfechoValemNaAplicacaoENoBanco()
    {
        await using var banco = await ModuloAsync();
        var projeto = Guid.NewGuid();
        await using var contexto = Contexto(banco);
        contexto.Add(new LimiteDeEnvio(projeto, 10, 10, 1, Agora));
        contexto.Add(new SupressaoDeDestinatario("email", "bia@exemplo.com", "pediu para sair", "telegram", 1, Agora));
        await contexto.SaveChangesAsync();
        var reservas = new ReservasDeEnvio(contexto);

        var primeira = Assert.IsType<ReservaDeEnvio.Reservada>(await reservas.ReservarAsync(Envio(projeto, "ana@exemplo.com", "aviso-1")));
        // Mesma chave no mesmo canal, por outra aprovação: recusada antes da rede, e nada é gravado.
        Assert.Equal(ReservasDeEnvio.MotivoRepetido,
            Assert.IsType<ReservaDeEnvio.Recusada>(await reservas.ReservarAsync(Envio(projeto, "caio@exemplo.com", "aviso-1"))).Motivo);
        Assert.Equal(MotivosDoEnvio.Suprimido,
            Assert.IsType<ReservaDeEnvio.Recusada>(await reservas.ReservarAsync(Envio(projeto, "bia@exemplo.com", "aviso-2"))).Motivo);
        Assert.Equal(MotivosDoEnvio.SemLimite,
            Assert.IsType<ReservaDeEnvio.Recusada>(await reservas.ReservarAsync(Envio(Guid.NewGuid(), "ana@exemplo.com", "aviso-3"))).Motivo);

        primeira.Envio.RegistrarIncerto("sem prova do canal", Agora.AddSeconds(1));
        await reservas.EncerrarAsync(primeira.Envio);
        Assert.Equal(EstadoDoEnvioDeMensagem.Incerto, (await reservas.ObterDaAprovacaoAsync(primeira.Envio.IdAprovacao))!.Estado);

        // Por fora da aplicação: supressão, limite ausente, segundo desfecho, remoção e alteração da supressão são recusados.
        foreach (var sql in new[]
                 {
                     Inserir(projeto, "bia@exemplo.com", "x-1"),
                     Inserir(Guid.NewGuid(), "ana@exemplo.com", "x-2"),
                     "UPDATE comunicacao.envios_de_mensagem SET estado = 1, prova = 'id', motivo = NULL",
                     "DELETE FROM comunicacao.envios_de_mensagem",
                     "UPDATE comunicacao.supressoes_de_destinatario SET destinatario = 'outra@exemplo.com'",
                     "DELETE FROM comunicacao.supressoes_de_destinatario"
                 })
            Assert.Equal(PostgresErrorCodes.RestrictViolation, (await Assert.ThrowsAsync<PostgresException>(() => Executar(banco, sql))).SqlState);
        Assert.Equal(PostgresErrorCodes.UniqueViolation,
            (await Assert.ThrowsAsync<PostgresException>(() => Executar(banco, Inserir(projeto, "dani@exemplo.com", "aviso-1")))).SqlState);
    }

    [PostgreSqlFact]
    public async Task BancoContaOLimiteMesmoPorForaDaAplicacao()
    {
        await using var banco = await ModuloAsync();
        var projeto = Guid.NewGuid();
        await using (var contexto = Contexto(banco))
        {
            contexto.Add(new LimiteDeEnvio(projeto, 2, 1, 1, Agora));
            await contexto.SaveChangesAsync();
        }
        await Executar(banco, Inserir(projeto, "ana@exemplo.com", "a-1"));
        // O mesmo destinatário passa do limite dele; outro, do limite do projeto depois do segundo.
        Assert.Equal(PostgresErrorCodes.RestrictViolation,
            (await Assert.ThrowsAsync<PostgresException>(() => Executar(banco, Inserir(projeto, "ana@exemplo.com", "a-2")))).SqlState);
        await Executar(banco, Inserir(projeto, "bia@exemplo.com", "b-1"));
        Assert.Equal(PostgresErrorCodes.RestrictViolation,
            (await Assert.ThrowsAsync<PostgresException>(() => Executar(banco, Inserir(projeto, "caio@exemplo.com", "c-1")))).SqlState);
        // Fora da janela de 24 horas, cabe de novo.
        await Executar(banco, Inserir(projeto, "caio@exemplo.com", "c-2", Agora.AddHours(25)));
    }

    [PostgreSqlFact]
    public async Task VersaoImutavelEVersaoAtivaSoComOHashGravado()
    {
        await using var banco = await ModuloAsync();
        await using (var contexto = Contexto(banco))
        {
            var modelo = new ModeloDeMensagem(Guid.NewGuid(), "aviso", "email", 1, Agora);
            var versao = modelo.NovaVersao(DefinicaoDoModeloDeMensagem.Criar("Olá! Seu pedido saiu.", null, null), 1, Agora);
            contexto.AddRange(modelo, versao);
            await contexto.SaveChangesAsync();
            modelo.Ativar(versao, versao.Hash, 1, Agora);
            await contexto.SaveChangesAsync();
        }
        foreach (var sql in new[]
                 {
                     "UPDATE comunicacao.versoes_de_modelo_de_mensagem SET definicao = definicao || ' '",
                     "DELETE FROM comunicacao.versoes_de_modelo_de_mensagem",
                     $"UPDATE comunicacao.modelos_de_mensagem SET hash_ativo = '{new string('b', 64)}'",
                     "UPDATE comunicacao.modelos_de_mensagem SET canal = 'sms'",
                     "DELETE FROM comunicacao.modelos_de_mensagem"
                 })
            Assert.Equal(PostgresErrorCodes.RestrictViolation, (await Assert.ThrowsAsync<PostgresException>(() => Executar(banco, sql))).SqlState);
    }

    [PostgreSqlFact]
    public async Task ReverterComSupressaoGravadaERecusadoESemNadaVoltaAoSchema()
    {
        await using (var vazio = await ModuloAsync())
        {
            await using (var contexto = Contexto(vazio))
                await contexto.GetService<IMigrator>().MigrateAsync("20261218045107_SchemaDeComunicacao");
            Assert.Equal(0L, await Escalar(vazio,
                "SELECT count(*) FROM information_schema.tables WHERE table_schema = 'comunicacao' AND table_name <> '__historico_de_migrations'"));
            Assert.Equal(0L, await Escalar(vazio,
                "SELECT count(*) FROM pg_proc p JOIN pg_namespace n ON n.oid = p.pronamespace WHERE n.nspname = 'comunicacao'"));
        }

        await using var banco = await ModuloAsync();
        await using (var contexto = Contexto(banco))
        {
            contexto.Add(new SupressaoDeDestinatario("email", "ana@exemplo.com", null, "telegram", 1, Agora));
            await contexto.SaveChangesAsync();
        }
        await using (var contexto = Contexto(banco))
            await Assert.ThrowsAnyAsync<Exception>(() => contexto.GetService<IMigrator>().MigrateAsync("20261218045107_SchemaDeComunicacao"));
        Assert.Equal(1L, await Escalar(banco, "SELECT count(*) FROM comunicacao.supressoes_de_destinatario"));
    }

    // ---- apoio ----

    private static EnvioDeMensagem Envio(Guid projeto, string destinatario, string chave) =>
        new(Guid.NewGuid(), projeto, "email", destinatario, chave, new string('a', 64), Agora);

    private static string Inserir(Guid projeto, string destinatario, string chave, DateTimeOffset? em = null) =>
        "INSERT INTO comunicacao.envios_de_mensagem (id, id_aprovacao, id_projeto, canal, destinatario, chave_de_idempotencia, " +
        "hash_do_conteudo, estado, reservado_em) VALUES (gen_random_uuid(), gen_random_uuid(), " +
        $"'{projeto}', 'email', '{destinatario}', '{chave}', repeat('a', 64), 0, '{(em ?? Agora).UtcDateTime:yyyy-MM-dd HH:mm:ss}+00')";

    private static ComunicacaoDbContext Contexto(Banco banco) =>
        (ComunicacaoDbContext)ModulosDePersistencia.Comunicacao.CriarContexto(banco.ConnectionString);

    // Banco descartável da suíte: migra só o módulo, direto pelo contexto (a barreira do comando é coberta em
    // ModulosDePersistenciaTests).
    private static async Task<Banco> ModuloAsync()
    {
        var banco = await Banco.CriarAsync(migrar: false);
        await using var contexto = ModulosDePersistencia.Comunicacao.CriarContexto(banco.ConnectionString);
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
