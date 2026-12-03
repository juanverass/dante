using System.Diagnostics;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Dante.Infrastructure.Data;
using Dante.Infrastructure.Data.Orquestracao;
namespace Dante.Infrastructure.Banco;

// Operações administrativas explícitas, fora do runtime dos agentes. A conta migradora é escolhida pelo host.
public sealed class AdministracaoDoBanco(DanteDbContext context, OrquestracaoDbContext? orquestracao = null)
{
    public Task MigrarAsync(CancellationToken cancellationToken = default) => context.Database.MigrateAsync(cancellationToken);

    // Schema do ledger (AD-66), com histórico próprio: migrar o Brain nunca cria nem altera o ledger, e vice-versa.
    // Só com destino confirmado e conferido pela barreira (#369, E4.3): conexão no cliente antes de conectar e identidade
    // da sessão na MESMA conexão que aplica as migrations, aberta da conferência até o fim. Devolve o PID do backend que
    // migrou. Uma sessão trocada no meio do caminho é falha, nunca sucesso silencioso.
    public Task<int> MigrarOrquestracaoAsync(DestinoDaMigracao destino, Func<string, string?> ambiente,
        CancellationToken cancellationToken = default) =>
        MigrarOrquestracaoAsync(destino, ambiente, BarreiraDeDestinoDaMigracao.ExpressaoDaSentinela, cancellationToken);

    internal async Task<int> MigrarOrquestracaoAsync(DestinoDaMigracao destino, Func<string, string?> ambiente,
        string expressaoDaSentinela, CancellationToken cancellationToken)
    {
        var ledger = orquestracao ?? throw new InvalidOperationException("Ledger de orquestração não configurado.");
        BarreiraDeDestinoDaMigracao.ConferirConexao(ambiente, ledger.Database.GetConnectionString(), destino);
        await ledger.Database.OpenConnectionAsync(cancellationToken);
        try
        {
            var conexao = (NpgsqlConnection)ledger.Database.GetDbConnection();
            var pid = await BarreiraDeDestinoDaMigracao.ConferirSessaoAsync(conexao, destino, expressaoDaSentinela, cancellationToken);
            await ledger.Database.MigrateAsync(cancellationToken);
            if (conexao.State != System.Data.ConnectionState.Open || conexao.ProcessID != pid)
                throw new InvalidOperationException("A sessão conferida não foi a que concluiu a migração.");
            return pid;
        }
        finally { await ledger.Database.CloseConnectionAsync(); }
    }

    public async Task<bool> VerificarSaudeAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            if (!await context.Database.CanConnectAsync(cancellationToken) ||
                (await context.Database.GetPendingMigrationsAsync(cancellationToken)).Any() ||
                (await context.Database.GetAppliedMigrationsAsync(cancellationToken)).Except(context.Database.GetMigrations()).Any()) return false;
            await using var connection = new NpgsqlConnection(context.Database.GetConnectionString());
            await connection.OpenAsync(cancellationToken);
            await using var command = new NpgsqlCommand("SELECT NOT (rolsuper OR rolcreatedb OR rolcreaterole OR rolbypassrls) FROM pg_roles WHERE rolname = current_user", connection);
            return await command.ExecuteScalarAsync(cancellationToken) is true;
        }
        catch (NpgsqlException) { return false; }
    }

    public async Task BackupAsync(string caminho, CancellationToken cancellationToken = default)
    {
        caminho = Path.GetFullPath(caminho);
        if (File.Exists(caminho)) throw new InvalidOperationException("Destino de backup já existe.");
        var temporario = caminho + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            // Criar antes de pg_dump para que nunca exista uma janela de leitura pública.
            await using (var file = new FileStream(temporario, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                4096, FileOptions.Asynchronous))
            {
                if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(temporario, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            }
            await ExecutarAsync("pg_dump", ["--format=custom", "--no-owner", "--no-acl", "--file", temporario], cancellationToken);
            File.Move(temporario, caminho, false);
        }
        finally { if (File.Exists(temporario)) File.Delete(temporario); }
    }

    public async Task RestaurarAsync(string caminho, CancellationToken cancellationToken = default)
    {
        if (!File.Exists(caminho)) throw new ArgumentException("Backup não encontrado.");
        await using var connection = new NpgsqlConnection(context.Database.GetConnectionString());
        await connection.OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand("SELECT count(*) FROM pg_tables WHERE schemaname NOT IN ('pg_catalog', 'information_schema')", connection);
        if (Convert.ToInt64(await command.ExecuteScalarAsync(cancellationToken)) != 0)
            throw new InvalidOperationException("Restore exige banco vazio separado.");
        await ExecutarAsync("pg_restore", ["--exit-on-error", "--single-transaction", "--no-owner", "--no-acl", "--dbname", connection.Database, Path.GetFullPath(caminho)], cancellationToken);
    }

    private async Task ExecutarAsync(string executavel, string[] argumentos, CancellationToken cancellationToken)
    {
        var config = new NpgsqlConnectionStringBuilder(context.Database.GetConnectionString());
        // Sem credenciais na linha de comando ou nos logs; stderr do cliente não é propagado.
        var start = new ProcessStartInfo(executavel) { UseShellExecute = false, RedirectStandardError = true, RedirectStandardOutput = true };
        start.Environment["PGHOST"] = config.Host;
        start.Environment["PGPORT"] = config.Port.ToString(System.Globalization.CultureInfo.InvariantCulture);
        start.Environment["PGDATABASE"] = config.Database;
        start.Environment["PGUSER"] = config.Username;
        start.Environment["PGPASSWORD"] = config.Password;
        start.Environment["PGSSLMODE"] = config.SslMode switch { SslMode.VerifyCA => "verify-ca", SslMode.VerifyFull => "verify-full", _ => config.SslMode.ToString().ToLowerInvariant() };
        foreach (var argumento in argumentos) start.ArgumentList.Add(argumento);
        using var process = Process.Start(start) ?? throw new InvalidOperationException("Cliente PostgreSQL indisponível.");
        var stderr = process.StandardError.ReadToEndAsync();
        var stdout = process.StandardOutput.ReadToEndAsync();
        try
        {
            await process.WaitForExitAsync(cancellationToken);
            await Task.WhenAll(stderr, stdout);
            if (process.ExitCode != 0) throw new InvalidOperationException("Operação administrativa PostgreSQL falhou.");
        }
        finally { if (!process.HasExited) { process.Kill(true); await process.WaitForExitAsync(CancellationToken.None); } }
    }
}
