using System.Data.Common;
using Dante.Infrastructure.Banco;
using Dante.Infrastructure.Data.Orquestracao;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Dante.Tests;

// #369 (E4.3): barreira fail-closed de destino do `--orquestracao migrate`. Os testes sem banco provam as recusas no
// cliente (nada conecta). Os de PostgreSQL usam só bancos descartáveis do contêiner de testes (DANTE_TEST_POSTGRES) e
// provam que a identidade é conferida na mesma sessão que migra e que nenhuma DDL roda antes nem depois de uma recusa.
// Nenhum teste toca a porta 5432: os destinos com 5432 são recusados antes de qualquer conexão.
[Collection("AdministracaoConsole")]
public sealed class MigracaoDaOrquestracaoComDestinoConfirmadoTests
{
    private const string Lab = "Host=127.0.0.1;Port=55434;Database=dante_lab_e4;Username=lab_migrador;Password=senha-ficticia-369";
    private static readonly DestinoDaMigracao DestinoDoLab = new("127.0.0.1", 55434, "dante_lab_e4", "lab_migrador", "dante-lab-e4");
    private static readonly string[] ConfirmacaoDoLab =
        ["--destino", "127.0.0.1:55434/dante_lab_e4", "--usuario", "lab_migrador", "--cluster", "dante-lab-e4"];

    // Sentinela de teste: derivada da própria sessão, porque o contêiner de testes não tem cluster_name configurado.
    internal const string SentinelaDeTeste = "current_database()";

    internal static string[] Confirmacao(Banco banco)
    {
        var b = new NpgsqlConnectionStringBuilder(banco.ConnectionString);
        return ["--destino", $"{b.Host}:{b.Port}/{b.Database}", "--usuario", b.Username!, "--cluster", b.Database!];
    }

    private static Func<string, string?> Ambiente(string? conexao, params (string Nome, string Valor)[] extras) =>
        nome => nome == BarreiraDeDestinoDaMigracao.VariavelDaConexao ? conexao
            : extras.Where(e => e.Nome == nome).Select(e => e.Valor).FirstOrDefault();

    [Fact]
    public void ConfirmacaoCompletaEmQualquerOrdem()
    {
        Assert.Equal(DestinoDoLab, BarreiraDeDestinoDaMigracao.LerConfirmacao(ConfirmacaoDoLab));
        Assert.Equal(DestinoDoLab, BarreiraDeDestinoDaMigracao.LerConfirmacao(
            ["--cluster", "dante-lab-e4", "--usuario", "lab_migrador", "--destino", "127.0.0.1:55434/dante_lab_e4"]));
    }

    public static TheoryData<string[]> ConfirmacoesInvalidas => new()
    {
        Array.Empty<string>(),                                                                  // sem destino
        new[] { "--destino", "127.0.0.1:55434/dante_lab_e4", "--usuario", "lab_migrador" },     // sem --cluster
        new[] { "--destino", "127.0.0.1:55434/dante_lab_e4", "--cluster", "dante-lab-e4" },     // sem --usuario
        new[] { "--usuario", "lab_migrador", "--cluster", "dante-lab-e4" },                     // sem --destino
        new[] { "--destino", "127.0.0.1:55434/dante_lab_e4", "--destino", "127.0.0.1:55434/dante_lab_e4", "--usuario", "lab_migrador", "--cluster", "dante-lab-e4" },
        new[] { "--destino", "127.0.0.1:55434/dante_lab_e4", "--usuario", "lab_migrador", "--cluster", "dante-lab-e4", "--forcar" },
        new[] { "--destino", "127.0.0.1:55434/dante_lab_e4", "--usuario", "--cluster", "dante-lab-e4" },
        new[] { "--destino", "127.0.0.1:5432/dante_lab_e4", "--usuario", "lab_migrador", "--cluster", "dante-lab-e4" },   // canônico
        new[] { "--destino", "127.0.0.1:05432/dante_lab_e4", "--usuario", "lab_migrador", "--cluster", "dante-lab-e4" },  // canônico disfarçado
        new[] { "--destino", "127.0.0.1,127.0.0.2:55434/dante_lab_e4", "--usuario", "lab_migrador", "--cluster", "dante-lab-e4" },
        new[] { "--destino", "/var/run/postgresql:55434/dante_lab_e4", "--usuario", "lab_migrador", "--cluster", "dante-lab-e4" },
        new[] { "--destino", "127.0.0.1/dante_lab_e4", "--usuario", "lab_migrador", "--cluster", "dante-lab-e4" },
        new[] { "--destino", "127.0.0.1:55434/", "--usuario", "lab_migrador", "--cluster", "dante-lab-e4" },
        new[] { "--destino", "127.0.0.1:55434/dante_lab_e4", "--usuario", "Lab;DROP", "--cluster", "dante-lab-e4" },
        new[] { "--destino", "127.0.0.1:55434/dante_lab_e4", "--usuario", "lab_migrador", "--cluster", "" },
        new[] { "--destino", "127.0.0.1:55434/dante_lab_e4", "--usuario", "lab_migrador", "--cluster", "x'; DROP" },
    };

    [Theory]
    [MemberData(nameof(ConfirmacoesInvalidas))]
    public void ConfirmacaoIncompletaOuInvalidaERecusada(string[] argumentos) =>
        Assert.Throws<MigracaoRecusadaException>(() => BarreiraDeDestinoDaMigracao.LerConfirmacao(argumentos));

    [Fact]
    public void ConexaoDoAmbienteQueConfereComODestinoPassa() =>
        BarreiraDeDestinoDaMigracao.ConferirConexao(Ambiente(Lab), Lab, DestinoDoLab);

    public static TheoryData<string, string?, string?, string?> ConexoesRecusadas => new()
    {
        // descrição, conexão do ambiente, conexão efetiva do contexto (null = a mesma do ambiente), variável PG* extra
        { "ausente no ambiente (só no appsettings)", null, Lab, null },
        { "efetiva difere da do ambiente", Lab, Lab.Replace("55434", "55435"), null },
        { "PGHOST no ambiente", Lab, null, "PGHOST" },
        { "PGPORT no ambiente", Lab, null, "PGPORT" },
        { "PGPASSWORD no ambiente", Lab, null, "PGPASSWORD" },
        { "PGOPTIONS no ambiente", Lab, null, "PGOPTIONS" },
        { "porta embutida no host", "Host=127.0.0.1:5432;Port=55434;Database=dante_lab_e4;Username=lab_migrador;Password=senha-ficticia-369", null, null },
        { "lista de hosts", "Host=127.0.0.1,127.0.0.1;Port=55434;Database=dante_lab_e4;Username=lab_migrador;Password=senha-ficticia-369", null, null },
        { "socket unix", "Host=/var/run/postgresql;Port=55434;Database=dante_lab_e4;Username=lab_migrador;Password=senha-ficticia-369", null, null },
        { "sem Port (padrão 5432)", "Host=127.0.0.1;Database=dante_lab_e4;Username=lab_migrador;Password=senha-ficticia-369", null, null },
        { "Port repetida, a última é 5432", "Host=127.0.0.1;Port=55434;Port=5432;Database=dante_lab_e4;Username=lab_migrador;Password=senha-ficticia-369", null, null },
        { "sem Database", "Host=127.0.0.1;Port=55434;Username=lab_migrador;Password=senha-ficticia-369", null, null },
        { "sem Username", "Host=127.0.0.1;Port=55434;Database=dante_lab_e4;Password=senha-ficticia-369", null, null },
        { "Options troca o papel", Lab + ";Options=-c role=outro", null, null },
        { "outra porta", Lab.Replace("55434", "55433"), null, null },
        { "outro database", Lab.Replace("Database=dante_lab_e4", "Database=dante_brain"), null, null },
        { "outro usuário", Lab.Replace("lab_migrador", "dante_migrator"), null, null },
        { "outro host", Lab.Replace("127.0.0.1", "localhost"), null, null },
        { "malformada", "Host=127.0.0.1;Port=abc;Password=senha-ficticia-369", null, null },
    };

    [Theory]
    [MemberData(nameof(ConexoesRecusadas))]
    public void ConexaoForaDoDestinoConfirmadoERecusadaSemExporSegredo(string descricao, string? doAmbiente, string? efetiva, string? variavelPg)
    {
        Func<string, string?> ambiente = variavelPg is null ? Ambiente(doAmbiente) : Ambiente(doAmbiente, (variavelPg, "x"));
        var recusa = Assert.Throws<MigracaoRecusadaException>(() =>
            BarreiraDeDestinoDaMigracao.ConferirConexao(ambiente, efetiva ?? doAmbiente, DestinoDoLab));
        Assert.DoesNotContain("senha-ficticia", recusa.Message);
        Assert.DoesNotContain("Password", recusa.Message);
        Assert.False(string.IsNullOrWhiteSpace(descricao));
    }

    [Fact]
    public void PortaCanonicaNaConexaoERecusadaMesmoSeConfirmada()
    {
        // O destino confirmado com 5432 nem chega a existir pela linha de comando; aqui ele é forjado direto.
        var canonico = DestinoDoLab with { Porta = 5432 };
        var conexao = Lab.Replace("55434", "5432");
        Assert.Throws<MigracaoRecusadaException>(() => BarreiraDeDestinoDaMigracao.ConferirConexao(Ambiente(conexao), conexao, canonico));
    }

    [Fact]
    public async Task ComandoSemDestinoERecusadoAntesDeComporOBanco()
    {
        var composicoes = 0;
        using var provider = new ServiceCollection().AddScoped<AdministracaoDoBanco>(_ =>
        {
            composicoes++;
            throw new InvalidOperationException("não deveria compor");
        }).BuildServiceProvider();
        var (codigo, erro) = await ExecutarCapturandoAsync(() => ComandosDoBanco.ExecutarAsync(provider, ["--orquestracao", "migrate"]));
        Assert.Equal(ComandosDoBanco.MigracaoRecusada, codigo);
        Assert.Contains("Migração recusada: confirme o destino", erro);
        Assert.Equal(0, composicoes);
    }

    [Fact]
    public async Task ComandoComConexaoSoNoAppsettingsOuDiferenteDoAmbienteERecusadoSemConectar()
    {
        // Porta 1 sem servidor: se a barreira deixasse conectar, a falha seria a genérica (1), não a recusa (2).
        const string configurada = "Host=127.0.0.1;Port=1;Database=dante_lab_e4;Username=lab_migrador;Password=senha-ficticia-369;Timeout=1";
        await using var provider = LedgerDeExecucoesPostgreSqlTests.Provider(configurada);
        string[] args = ["--orquestracao", "migrate", "--destino", "127.0.0.1:1/dante_lab_e4", "--usuario", "lab_migrador", "--cluster", "dante-lab-e4"];

        var (semAmbiente, erro1) = await ExecutarCapturandoAsync(() =>
            ComandosDoBanco.ExecutarAsync(provider, args, Ambiente(null), BarreiraDeDestinoDaMigracao.ExpressaoDaSentinela));
        var (outroAmbiente, erro2) = await ExecutarCapturandoAsync(() =>
            ComandosDoBanco.ExecutarAsync(provider, args, Ambiente(configurada.Replace("Port=1", "Port=2")), BarreiraDeDestinoDaMigracao.ExpressaoDaSentinela));
        var (comPg, erro3) = await ExecutarCapturandoAsync(() =>
            ComandosDoBanco.ExecutarAsync(provider, args, Ambiente(configurada, ("PGHOST", "127.0.0.1")), BarreiraDeDestinoDaMigracao.ExpressaoDaSentinela));

        Assert.Equal([ComandosDoBanco.MigracaoRecusada, ComandosDoBanco.MigracaoRecusada, ComandosDoBanco.MigracaoRecusada],
            [semAmbiente, outroAmbiente, comPg]);
        Assert.All(new[] { erro1, erro2, erro3 }, erro =>
        {
            Assert.StartsWith("Migração recusada:", erro);
            Assert.DoesNotContain("senha-ficticia", erro);
        });
    }

    [PostgreSqlFact]
    public async Task MigracaoConfirmadaRodaTodaNaSessaoConferida()
    {
        await using var banco = await Banco.CriarAsync(migrar: false);
        var gravador = new GravadorDeSessoes();
        await using var contexto = Contexto(banco.ConnectionString, gravador);
        await using var brain = banco.Contexto();
        var destino = BarreiraDeDestinoDaMigracao.LerConfirmacao(Confirmacao(banco));

        var pid = await new AdministracaoDoBanco(brain, contexto)
            .MigrarOrquestracaoAsync(destino, Ambiente(banco.ConnectionString), SentinelaDeTeste, CancellationToken.None);

        // Todo comando do EF, DDL inclusive, rodou no backend conferido: não houve outra sessão nem reconexão.
        Assert.NotEmpty(gravador.Comandos);
        Assert.Contains(gravador.Comandos, c => c.Sql.Contains("CREATE TABLE", StringComparison.Ordinal));
        Assert.All(gravador.Comandos, c => Assert.Equal(pid, c.Pid));
        Assert.Empty(await contexto.Database.GetPendingMigrationsAsync());
        Assert.Equal(1, await ContarSchemaAsync(banco));
    }

    [PostgreSqlFact]
    public async Task ClusterNameDoServidorDiferenteDoConfirmadoNaoExecutaNenhumaDdl()
    {
        // Sentinela de produção (cluster_name) contra o contêiner de testes, que não a tem: recusa antes de qualquer DDL.
        await using var banco = await Banco.CriarAsync(migrar: false);
        var gravador = new GravadorDeSessoes();
        await using var contexto = Contexto(banco.ConnectionString, gravador);
        await using var brain = banco.Contexto();
        var destino = BarreiraDeDestinoDaMigracao.LerConfirmacao(Confirmacao(banco)) with { Cluster = "dante-lab-e4" };

        var recusa = await Assert.ThrowsAsync<MigracaoRecusadaException>(() => new AdministracaoDoBanco(brain, contexto)
            .MigrarOrquestracaoAsync(destino, Ambiente(banco.ConnectionString), CancellationToken.None));
        Assert.Contains("cluster_name", recusa.Message);
        Assert.Empty(gravador.Comandos);
        Assert.Equal(0, await ContarSchemaAsync(banco));
    }

    [PostgreSqlFact]
    public async Task PapelTrocadoNoServidorERecusadoMesmoComAConexaoConferida()
    {
        // Contorno no servidor: ALTER ROLE ... SET role faz current_user diferir do Username da conexão.
        await using var banco = await Banco.CriarAsync(migrar: false);
        await using var migrador = await RoleDeTeste.CriarAsync(banco, "migrador");
        await using var outro = await RoleDeTeste.CriarAsync(banco, "outro");
        await using (var admin = new NpgsqlConnection(Banco.Administrativa))
        {
            await admin.OpenAsync();
            await using var preparo = new NpgsqlCommand($"GRANT {outro.Nome} TO {migrador.Nome}; ALTER ROLE {migrador.Nome} SET role = '{outro.Nome}'", admin);
            await preparo.ExecuteNonQueryAsync();
        }
        var gravador = new GravadorDeSessoes();
        await using var contexto = Contexto(migrador.ConnectionString, gravador);
        await using var brain = banco.Contexto();
        var b = new NpgsqlConnectionStringBuilder(migrador.ConnectionString);
        var destino = new DestinoDaMigracao(b.Host!, b.Port, b.Database!, migrador.Nome, b.Database!);

        var recusa = await Assert.ThrowsAsync<MigracaoRecusadaException>(() => new AdministracaoDoBanco(brain, contexto)
            .MigrarOrquestracaoAsync(destino, Ambiente(migrador.ConnectionString), SentinelaDeTeste, CancellationToken.None));
        Assert.Contains("current_user", recusa.Message);
        Assert.Empty(gravador.Comandos);
        Assert.Equal(0, await ContarSchemaAsync(banco));
    }

    [PostgreSqlFact]
    public async Task IdentidadeDaSessaoConfereDatabaseUsuarioECluster()
    {
        await using var banco = await Banco.CriarAsync(migrar: false);
        var b = new NpgsqlConnectionStringBuilder(banco.ConnectionString);
        var certo = new DestinoDaMigracao(b.Host!, b.Port, b.Database!, b.Username!, b.Database!);
        await using var conexao = new NpgsqlConnection(banco.ConnectionString);
        await conexao.OpenAsync();

        Assert.Equal(conexao.ProcessID, await BarreiraDeDestinoDaMigracao.ConferirSessaoAsync(conexao, certo, SentinelaDeTeste, CancellationToken.None));
        foreach (var errado in new[] { certo with { Database = "dante_lab_e4" }, certo with { Usuario = "lab_migrador" }, certo with { Cluster = "dante-lab-e4" } })
            await Assert.ThrowsAsync<MigracaoRecusadaException>(() =>
                BarreiraDeDestinoDaMigracao.ConferirSessaoAsync(conexao, errado, SentinelaDeTeste, CancellationToken.None));
        // A sentinela de produção lê cluster_name; no contêiner de testes ela é vazia e nunca confere com um nome.
        await Assert.ThrowsAsync<MigracaoRecusadaException>(() => BarreiraDeDestinoDaMigracao.ConferirSessaoAsync(conexao, certo,
            BarreiraDeDestinoDaMigracao.ExpressaoDaSentinela, CancellationToken.None));
        Assert.Equal("current_setting('cluster_name')", BarreiraDeDestinoDaMigracao.ExpressaoDaSentinela);
    }

    [PostgreSqlFact]
    public async Task HostRealRecusaMigracaoSemDestinoOuComClusterErradoSemCriarOSchema()
    {
        // Processo real do Worker e da WebApi, com a conexão só no ambiente: a composição de produção usa cluster_name.
        await using var banco = await Banco.CriarAsync(migrar: false);
        var worker = typeof(Dante.Worker.Worker).Assembly.Location;
        var webApi = typeof(Dante.WebApi.Program).Assembly.Location;
        Assert.Equal(ComandosDoBanco.MigracaoRecusada, await BrainEfTests.ExecutarHostAsync(worker, banco.ConnectionString, "--orquestracao", "migrate"));
        Assert.Equal(ComandosDoBanco.MigracaoRecusada, await BrainEfTests.ExecutarHostAsync(webApi, banco.ConnectionString,
            ["--orquestracao", "migrate", .. Confirmacao(banco)]));
        Assert.Equal(ComandosDoBanco.MigracaoRecusada, await BrainEfTests.ExecutarHostAsync(worker, banco.ConnectionString,
            ["--orquestracao", "migrate", .. Confirmacao(banco)[..4], "--cluster", "dante-lab-e4"]));
        Assert.Equal(0, await ContarSchemaAsync(banco));
    }

    private static OrquestracaoDbContext Contexto(string conexao, GravadorDeSessoes gravador) =>
        new(new DbContextOptionsBuilder<OrquestracaoDbContext>(OrquestracaoDbContextFactory.Opcoes(conexao)).AddInterceptors(gravador).Options);

    private static async Task<long> ContarSchemaAsync(Banco banco)
    {
        await using var conexao = new NpgsqlConnection(banco.ConnectionString);
        await conexao.OpenAsync();
        await using var comando = new NpgsqlCommand("SELECT count(*) FROM pg_namespace WHERE nspname = 'orquestracao'", conexao);
        return (long)(await comando.ExecuteScalarAsync())!;
    }

    private static async Task<(int Codigo, string Erro)> ExecutarCapturandoAsync(Func<Task<int>> acao)
    {
        var writer = new StringWriter();
        var anterior = Console.Error;
        try
        {
            Console.SetError(writer);
            return (await acao(), writer.ToString());
        }
        finally { Console.SetError(anterior); }
    }

    // Registra o backend (pg_backend_pid do lado do cliente) de cada comando que o EF executa.
    private sealed class GravadorDeSessoes : DbCommandInterceptor
    {
        public List<(int Pid, string Sql)> Comandos { get; } = [];

        private void Gravar(DbCommand comando)
        {
            lock (Comandos) Comandos.Add((((NpgsqlConnection)comando.Connection!).ProcessID, comando.CommandText));
        }

        public override InterceptionResult<DbDataReader> ReaderExecuting(DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result)
        { Gravar(command); return result; }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command, CommandEventData eventData,
            InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        { Gravar(command); return ValueTask.FromResult(result); }

        public override InterceptionResult<int> NonQueryExecuting(DbCommand command, CommandEventData eventData, InterceptionResult<int> result)
        { Gravar(command); return result; }

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command, CommandEventData eventData,
            InterceptionResult<int> result, CancellationToken cancellationToken = default)
        { Gravar(command); return ValueTask.FromResult(result); }

        public override InterceptionResult<object> ScalarExecuting(DbCommand command, CommandEventData eventData, InterceptionResult<object> result)
        { Gravar(command); return result; }

        public override ValueTask<InterceptionResult<object>> ScalarExecutingAsync(DbCommand command, CommandEventData eventData,
            InterceptionResult<object> result, CancellationToken cancellationToken = default)
        { Gravar(command); return ValueTask.FromResult(result); }
    }
}
