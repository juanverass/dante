using System.Data.Common;
using System.Globalization;
using System.Text.RegularExpressions;
using Npgsql;

namespace Dante.Infrastructure.Banco;

// Recusa da barreira de destino (#369, E4.3): o texto é fixo, nunca carrega valor de conexão, senha, host ou usuário,
// e é impresso como está. Toda recusa acontece antes de qualquer DDL.
public sealed class MigracaoRecusadaException(string motivo) : Exception(motivo);

// Destino que o operador confirma na linha de comando: o que precisa ser verdade na sessão que vai migrar.
public sealed record DestinoDaMigracao(string Host, int Porta, string Database, string Usuario, string Cluster)
{
    public override string ToString() => $"{Host}:{Porta.ToString(CultureInfo.InvariantCulture)}/{Database}";
}

// Barreira fail-closed do `--orquestracao migrate` (#369, E4.3), também para cada módulo de persistência (AD-102). O comando só migra quando três conferências passam:
// 1. confirmação explícita: --destino host:porta/database, --usuario e --cluster, cada um uma vez, sem argumento extra;
//    a porta 5432 do banco canônico é recusada nesta versão;
// 2. conexão (no cliente, antes de conectar): ConnectionStrings__Dante vem do ambiente do processo e é exatamente a
//    conexão efetiva do contexto; sem variáveis do libpq (PG*) que o Npgsql usaria como padrão; um host TCP único sem
//    porta embutida, porta, database e usuário explícitos e iguais aos confirmados; sem Options;
// 3. sessão (no servidor, na MESMA conexão que aplica as migrations): current_database, session_user, current_user e o
//    cluster_name do servidor iguais aos confirmados. cluster_name só muda com reinício do servidor (não há SET nem
//    Options que o alterem), por isso é a sentinela de qual servidor atendeu.
// A conexão fica aberta da conferência até o fim do MigrateAsync e o PID do backend é conferido de novo no fim: não há
// janela entre conferir e aplicar (TOCTOU) nem troca silenciosa de sessão.
public static partial class BarreiraDeDestinoDaMigracao
{
    public const int PortaDoBancoCanonico = 5432;
    public const string VariavelDaConexao = "ConnectionStrings__Dante";
    // Expressão SQL da sentinela no servidor. Só os testes a trocam (internal), nunca configuração ou argumento.
    internal const string ExpressaoDaSentinela = "current_setting('cluster_name')";

    public const string Uso = "--orquestracao migrate [--modulo <automacao|conversas|catalogo|comunicacao>] --destino host:porta/database --usuario <papel> --cluster <cluster_name>";

    // Variáveis que o Npgsql usa como padrão quando a connection string omite a chave: qualquer uma presente recusa.
    internal static readonly string[] VariaveisDoLibpq =
    [
        "PGHOST", "PGHOSTADDR", "PGPORT", "PGDATABASE", "PGUSER", "PGPASSWORD", "PGPASSFILE", "PGSERVICE",
        "PGSERVICEFILE", "PGOPTIONS", "PGTARGETSESSIONATTRS", "PGSSLMODE", "PGSSLCERT", "PGSSLKEY", "PGSSLROOTCERT"
    ];

    [GeneratedRegex("^[a-z_][a-z0-9_]{0,62}$")]
    private static partial Regex Identificador();

    [GeneratedRegex("^[A-Za-z0-9][A-Za-z0-9_.-]{0,62}$")]
    private static partial Regex NomeDoCluster();

    // 1. Confirmação explícita, sem nenhuma conexão: o comando sem destino é recusado.
    public static DestinoDaMigracao LerConfirmacao(IReadOnlyList<string> argumentos)
    {
        if (argumentos.Count == 0)
            throw new MigracaoRecusadaException("confirme o destino explicitamente: " + Uso + ". Nada foi conectado.");
        var valores = new Dictionary<string, string>(StringComparer.Ordinal);
        for (var i = 0; i < argumentos.Count; i += 2)
        {
            var chave = argumentos[i];
            if (chave is not ("--destino" or "--usuario" or "--cluster"))
                throw new MigracaoRecusadaException("argumento desconhecido na confirmação do destino; use " + Uso + ". Nada foi conectado.");
            if (i + 1 >= argumentos.Count || argumentos[i + 1].StartsWith("--", StringComparison.Ordinal))
                throw new MigracaoRecusadaException($"{chave} sem valor; use {Uso}. Nada foi conectado.");
            if (!valores.TryAdd(chave, argumentos[i + 1]))
                throw new MigracaoRecusadaException($"{chave} repetido na confirmação do destino. Nada foi conectado.");
        }
        foreach (var obrigatorio in new[] { "--destino", "--usuario", "--cluster" })
            if (!valores.ContainsKey(obrigatorio))
                throw new MigracaoRecusadaException($"{obrigatorio} ausente; use {Uso}. Nada foi conectado.");

        var (host, porta, database) = LerDestino(valores["--destino"]);
        var usuario = valores["--usuario"];
        if (!Identificador().IsMatch(usuario))
            throw new MigracaoRecusadaException("--usuario inválido: use o nome do papel PostgreSQL (minúsculas, dígitos e _). Nada foi conectado.");
        var cluster = valores["--cluster"];
        if (!NomeDoCluster().IsMatch(cluster))
            throw new MigracaoRecusadaException("--cluster inválido: use o cluster_name configurado no servidor de destino (não vazio). Nada foi conectado.");
        return new DestinoDaMigracao(host, porta, database, usuario, cluster);
    }

    private static (string Host, int Porta, string Database) LerDestino(string destino)
    {
        var barra = destino.IndexOf('/');
        var doisPontos = barra < 0 ? -1 : destino.LastIndexOf(':', barra);
        if (barra <= 0 || doisPontos <= 0 || barra == destino.Length - 1 ||
            !int.TryParse(destino.AsSpan(doisPontos + 1, barra - doisPontos - 1), NumberStyles.None,
                CultureInfo.InvariantCulture, out var porta) || porta is < 1 or > 65535)
            throw new MigracaoRecusadaException("--destino inválido: use host:porta/database (como 127.0.0.1:55434/dante_lab_e4). Nada foi conectado.");
        var host = destino[..doisPontos].Trim().ToLowerInvariant();
        var database = destino[(barra + 1)..].Trim();
        if (host.Contains(':') || host.Contains(',') || host.StartsWith('/') || !Identificador().IsMatch(database))
            throw new MigracaoRecusadaException("--destino inválido: um host TCP, uma porta e um database. Nada foi conectado.");
        if (porta == PortaDoBancoCanonico)
            throw new MigracaoRecusadaException("a porta 5432 é a do banco canônico, recusada pela migração da orquestração nesta versão. Nada foi conectado.");
        return (host, porta, database);
    }

    // 2. Conexão conferida no cliente, antes de conectar.
    public static void ConferirConexao(Func<string, string?> ambiente, string? conexaoEfetiva, DestinoDaMigracao destino)
    {
        if (VariaveisDoLibpq.Any(nome => !string.IsNullOrEmpty(ambiente(nome))))
            throw new MigracaoRecusadaException("há variáveis PG* do libpq no ambiente do processo; o Npgsql as usaria como padrão. " +
                "Rode a migração com o ambiente limpo. Nada foi conectado.");
        var doAmbiente = ambiente(VariavelDaConexao);
        if (string.IsNullOrWhiteSpace(doAmbiente))
            throw new MigracaoRecusadaException(VariavelDaConexao + " não está no ambiente do processo; a migração não aceita conexão " +
                "de arquivo de configuração. Nada foi conectado.");
        if (!string.Equals(doAmbiente, conexaoEfetiva, StringComparison.Ordinal))
            throw new MigracaoRecusadaException("a conexão efetiva não é a de " + VariavelDaConexao + " do ambiente do processo. Nada foi conectado.");

        NpgsqlConnectionStringBuilder builder;
        try
        {
            builder = new NpgsqlConnectionStringBuilder(doAmbiente);
        }
        catch (Exception erro) when (erro is ArgumentException or FormatException or KeyNotFoundException)
        {
            throw new MigracaoRecusadaException(VariavelDaConexao + " malformada. Nada foi conectado.");
        }

        var host = builder.Host?.Trim().ToLowerInvariant() ?? "";
        // Npgsql aceita "host:porta" e listas no Host; as duas formas fariam a porta efetiva diferir de builder.Port.
        if (host.Length == 0 || host.Contains(',') || host.Contains(':') || host.StartsWith('/'))
            throw new MigracaoRecusadaException(VariavelDaConexao + " não tem um único host TCP sem porta embutida. Nada foi conectado.");
        // Sem chave explícita, builder.Port é o padrão 5432; Database e Username ausentes cairiam em padrões do ambiente.
        // A presença da chave Port é lida pelo parser genérico: o ContainsKey do Npgsql responde se a palavra é válida.
        if (!new DbConnectionStringBuilder { ConnectionString = doAmbiente }.ContainsKey("Port") || string.IsNullOrWhiteSpace(builder.Database) || string.IsNullOrWhiteSpace(builder.Username))
            throw new MigracaoRecusadaException(VariavelDaConexao + " precisa declarar Port, Database e Username. Nada foi conectado.");
        if (!string.IsNullOrWhiteSpace(builder.Options))
            throw new MigracaoRecusadaException(VariavelDaConexao + " com Options não é aceita na migração. Nada foi conectado.");
        if (builder.Port == PortaDoBancoCanonico)
            throw new MigracaoRecusadaException(VariavelDaConexao + " aponta para a porta 5432 do banco canônico, recusada nesta versão. Nada foi conectado.");
        if (host != destino.Host || builder.Port != destino.Porta || builder.Database.Trim() != destino.Database)
            throw new MigracaoRecusadaException("--destino não confere com host, porta e database de " + VariavelDaConexao + ". Nada foi conectado.");
        if (builder.Username.Trim() != destino.Usuario)
            throw new MigracaoRecusadaException("--usuario não confere com o Username de " + VariavelDaConexao + ". Nada foi conectado.");
    }

    // 3. Identidade da sessão, lida na conexão já aberta que fará a migração. Devolve o PID do backend conferido.
    internal static async Task<int> ConferirSessaoAsync(DbConnection conexao, DestinoDaMigracao destino, string expressaoDaSentinela,
        CancellationToken cancellationToken)
    {
        await using var comando = conexao.CreateCommand();
        comando.CommandText = "SELECT current_database()::text, session_user::text, current_user::text, " +
                              $"coalesce({expressaoDaSentinela}, '')::text, pg_backend_pid()";
        await using var leitor = await comando.ExecuteReaderAsync(cancellationToken);
        if (!await leitor.ReadAsync(cancellationToken))
            throw new MigracaoRecusadaException("o servidor não informou a identidade da sessão. Nenhuma DDL foi executada.");
        var (database, sessao, atual, cluster, pid) =
            (leitor.GetString(0), leitor.GetString(1), leitor.GetString(2), leitor.GetString(3), leitor.GetInt32(4));
        if (database != destino.Database)
            throw new MigracaoRecusadaException("o database da sessão não é o confirmado em --destino. Nenhuma DDL foi executada.");
        if (sessao != destino.Usuario || atual != destino.Usuario)
            throw new MigracaoRecusadaException("o usuário da sessão (session_user/current_user) não é o confirmado em --usuario. " +
                "Nenhuma DDL foi executada.");
        if (cluster != destino.Cluster)
            throw new MigracaoRecusadaException("o cluster_name do servidor não é o confirmado em --cluster: a conexão não chegou ao " +
                "servidor esperado. Nenhuma DDL foi executada.");
        return pid;
    }
}
