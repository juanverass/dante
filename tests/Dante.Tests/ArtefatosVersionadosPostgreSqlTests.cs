using Dante.Application.Artefatos;
using Dante.Application.Execucoes;
using Dante.Domain.Agentes;
using Dante.Domain.Artefatos;
using Dante.Domain.Execucoes;
using Dante.Infrastructure.Data.Orquestracao;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Dante.Tests;

// #425 (AD-109): a migration ArtefatosVersionados contra PostgreSQL real e descartável (DANTE_TEST_POSTGRES). O trigger
// recusa UPDATE e INSERT de etapa, dono ou canal que não são os da execução; os checks repetem a lista fechada de tipos e o
// formato do hash; a seleção da limpeza usa a data de encerramento da execução. Sem a variável, os testes são pulados.
[Collection("AdministracaoConsole")]
public sealed class ArtefatosVersionadosPostgreSqlTests
{
    private static readonly DateTimeOffset Agora = new(2026, 12, 26, 12, 0, 0, TimeSpan.Zero);
    private static readonly string Hash = new('a', 64);

    [PostgreSqlFact]
    public async Task BancoRecusaUpdateEInsertIncompativelComAExecucao()
    {
        await using var banco = await LedgerAsync();
        using var provider = LedgerDeExecucoesPostgreSqlTests.Provider(banco.ConnectionString);
        var (execucao, etapa, versao) = await GravarAsync(provider, Agora, Agora);
        var (_, etapaDeOutra, _) = await GravarAsync(provider, Agora, Agora);

        await using var conexao = new NpgsqlConnection(banco.ConnectionString);
        await conexao.OpenAsync();
        Task<int> Inserir(Guid? idEtapa = null, string canal = "telegram", long dono = 1001, string tipo = "text/markdown",
            string nome = "outro.md", long tamanho = 3, string? sha = null) =>
            Executar(conexao, """
                INSERT INTO orquestracao.artefatos (id, id_execucao, id_etapa, numero_da_sessao, canal_do_dono, id_do_dono, nome,
                    numero_da_versao, tipo_de_midia, tamanho, sha256, criado_em)
                VALUES (@id, @execucao, @etapa, 1, @canal, @dono, @nome, 1, @tipo, @tamanho, @sha, now())
                """, ("id", Guid.NewGuid()), ("execucao", execucao.Id), ("etapa", idEtapa ?? etapa.Id), ("canal", canal),
                ("dono", dono), ("nome", nome), ("tipo", tipo), ("tamanho", tamanho), ("sha", sha ?? Hash));

        // A linha coerente entra; dono, canal ou etapa de outra execução, não.
        Assert.Equal(1, await Inserir());
        foreach (var incompativel in new Func<Task<int>>[]
                 {
                     () => Inserir(dono: 7), () => Inserir(canal: "web"), () => Inserir(idEtapa: etapaDeOutra.Id)
                 })
            Assert.Equal(PostgresErrorCodes.RestrictViolation,
                (await Assert.ThrowsAsync<PostgresException>(incompativel)).SqlState);
        // Lista fechada de tipos e tamanhos, e o formato do hash, também no banco.
        foreach (var foraDaLista in new Func<Task<int>>[]
                 {
                     () => Inserir(tipo: "text/plain", nome: "a.md"), () => Inserir(nome: "a.pdf"),
                     () => Inserir(tamanho: TiposDeArtefato.UmMebibyte + 1), () => Inserir(sha: new string('G', 64)),
                     () => Inserir(nome: "../a.md")
                 })
            Assert.Equal(PostgresErrorCodes.CheckViolation, (await Assert.ThrowsAsync<PostgresException>(foraDaLista)).SqlState);

        // A versão é imutável: nenhum UPDATE passa, nem o de um campo só.
        foreach (var sql in new[]
                 {
                     "UPDATE orquestracao.artefatos SET sha256 = repeat('b', 64) WHERE id = @id",
                     "UPDATE orquestracao.artefatos SET id_do_dono = id_do_dono WHERE id = @id",
                     "UPDATE orquestracao.artefatos SET numero_da_versao = 2 WHERE id = @id"
                 })
            Assert.Equal(PostgresErrorCodes.RestrictViolation, (await Assert.ThrowsAsync<PostgresException>(() =>
                Executar(conexao, sql, ("id", versao.Id)))).SqlState);
        // DELETE fica para a limpeza administrativa.
        Assert.Equal(1, await Executar(conexao, "DELETE FROM orquestracao.artefatos WHERE id = @id", ("id", versao.Id)));
    }

    [PostgreSqlFact]
    public async Task LimpezaSelecionaPelaDataDeEncerramentoDaExecucao()
    {
        await using var banco = await LedgerAsync();
        using var provider = LedgerDeExecucoesPostgreSqlTests.Provider(banco.ConnectionString);
        var (_, _, deHoje) = await GravarAsync(provider, Agora.AddDays(-100), Agora);
        var (_, _, antiga) = await GravarAsync(provider, Agora.AddDays(-100), Agora.AddDays(-95));
        var (_, _, aberta) = await GravarAsync(provider, Agora.AddDays(-100), null);

        await using var escopo = provider.CreateAsyncScope();
        var repositorio = escopo.ServiceProvider.GetRequiredService<IArtefatoRepository>();
        var selecionadas = await repositorio.ListarParaLimpezaAsync("telegram", 1001, Agora.AddDays(-90));
        Assert.Equal([antiga.Id], selecionadas.Select(a => a.Id));
        Assert.Empty(await repositorio.ListarParaLimpezaAsync("telegram", 7, Agora.AddDays(1)));
        Assert.Equal(2, (await repositorio.ListarParaLimpezaAsync("telegram", 1001, Agora.AddDays(1))).Count);
        Assert.Equal([Hash], await repositorio.HashesEmUsoAsync([Hash, new string('c', 64)], [deHoje.Id, antiga.Id]));
        Assert.Empty(await repositorio.HashesEmUsoAsync([Hash], [deHoje.Id, antiga.Id, aberta.Id]));
    }

    // Uma execução do dono telegram/1001 com uma etapa em execução, a sessão vinculada e uma versão criada em criadaEm;
    // encerrada em encerradaEm (nula: continua em execução).
    private static async Task<(Execucao, EtapaDaExecucao, Artefato)> GravarAsync(IServiceProvider provider,
        DateTimeOffset criadaEm, DateTimeOffset? encerradaEm)
    {
        long execucaoNumero, sessaoNumero;
        await using (var reserva = provider.CreateAsyncScope())
        {
            var ledger = reserva.ServiceProvider.GetRequiredService<ILedgerDeExecucoesAppService>();
            execucaoNumero = await ledger.ReservarNumeroDeExecucaoAsync();
            sessaoNumero = await ledger.ReservarNumeroDeSessaoAsync();
        }
        var sessao = ExecucoesDominioTests.Sessao(sessaoNumero);
        var execucao = ExecucoesDominioTests.Nova(execucaoNumero);
        execucao.Iniciar(criadaEm);
        var etapa = new EtapaDaExecucao(execucao, 1, TipoDeEtapa.TurnoDeAgente, false, PoliticaDeRetomada.Automatica, criadaEm,
            AgentKind.Claude);
        etapa.TornarPronta([]);
        etapa.Iniciar(criadaEm);
        etapa.VincularSessao(sessao, null);
        var versao = Artefato.Entregar(execucao, etapa, etapa.IdSessaoDeAgente, sessao.Numero, sessao.Id, "relatorio.md", 3, Hash,
            null, criadaEm)!;
        if (encerradaEm is { } quando)
        {
            etapa.Concluir(0, quando);
            execucao.Concluir(quando);
        }
        await using var escopo = provider.CreateAsyncScope();
        var s = escopo.ServiceProvider;
        await s.GetRequiredService<ISessaoDeAgenteRepository>().AdicionarAsync(sessao);
        await s.GetRequiredService<IExecucaoRepository>().AdicionarAsync(execucao);
        await s.GetRequiredService<IEtapaDaExecucaoRepository>().AdicionarAsync(etapa);
        await s.GetRequiredService<IArtefatoRepository>().AdicionarAsync(versao);
        await s.GetRequiredService<IUnitOfWorkDaOrquestracao>().SalvarAlteracoesAsync();
        return (execucao, etapa, versao);
    }

    private static async Task<int> Executar(NpgsqlConnection conexao, string sql, params (string Nome, object Valor)[] parametros)
    {
        await using var comando = new NpgsqlCommand(sql, conexao);
        foreach (var (nome, valor) in parametros) comando.Parameters.AddWithValue(nome, valor);
        return await comando.ExecuteNonQueryAsync();
    }

    private static async Task<Banco> LedgerAsync()
    {
        var banco = await Banco.CriarAsync(migrar: false);
        await using var contexto = new OrquestracaoDbContext(OrquestracaoDbContextFactory.Opcoes(banco.ConnectionString));
        await contexto.Database.MigrateAsync();
        return banco;
    }
}
