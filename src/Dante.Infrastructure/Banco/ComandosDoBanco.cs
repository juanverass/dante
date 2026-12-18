using Dante.Infrastructure.Data.Modulos;
using Microsoft.Extensions.DependencyInjection;
namespace Dante.Infrastructure.Banco;

public static class ComandosDoBanco
{
    // Prefixo dos comandos do ledger de execuções (AD-66).
    public const string Orquestracao = "--orquestracao";

    // Código de saída da recusa da barreira de destino (#369): nada foi migrado e nenhuma DDL foi executada.
    public const int MigracaoRecusada = 2;

    public static Task<int> ExecutarAsync(IServiceProvider services, string[] args, CancellationToken cancellationToken = default) =>
        ExecutarAsync(services, args, Environment.GetEnvironmentVariable, BarreiraDeDestinoDaMigracao.ExpressaoDaSentinela,
            cancellationToken);

    // `--modulo <nome>` logo depois de `migrate` escolhe um módulo de persistência (AD-102); sem ele, o alvo é o ledger
    // de orquestração, como antes. O restante é a confirmação do destino.
    internal static (ModuloDePersistencia? Modulo, IReadOnlyList<string> Confirmacao) LerModulo(IReadOnlyList<string> argumentos)
    {
        if (argumentos.Count == 0 || argumentos[0] != "--modulo") return (null, argumentos);
        if (argumentos.Count < 2 || argumentos[1].StartsWith("--", StringComparison.Ordinal))
            throw new MigracaoRecusadaException("--modulo sem valor; use " + BarreiraDeDestinoDaMigracao.Uso + ". Nada foi conectado.");
        var modulo = ModulosDePersistencia.Por(argumentos[1]) ?? throw new MigracaoRecusadaException("módulo desconhecido; use " +
            string.Join(", ", ModulosDePersistencia.Todos.Select(m => m.Nome)) + ". Nada foi conectado.");
        return (modulo, argumentos.Skip(2).ToArray());
    }

    // O ambiente e a sentinela só são trocados pelos testes; o processo real usa o próprio ambiente e cluster_name.
    internal static async Task<int> ExecutarAsync(IServiceProvider services, string[] args, Func<string, string?> ambiente,
        string expressaoDaSentinela, CancellationToken cancellationToken = default)
    {
        try
        {
            // A confirmação é lida antes de compor qualquer serviço de banco: o comando sem destino nem conecta.
            // O módulo (AD-102) também: nome desconhecido é recusado sem compor nada.
            var (modulo, confirmacao) = args is [Orquestracao, "migrate", .. var resto] ? LerModulo(resto) : (null, []);
            var destino = args is [Orquestracao, "migrate", ..]
                ? BarreiraDeDestinoDaMigracao.LerConfirmacao(confirmacao)
                : null;
            using var scope = services.CreateScope();
            var admin = scope.ServiceProvider.GetService<AdministracaoDoBanco>() ??
                throw new InvalidOperationException("Banco não configurado.");
            switch (args)
            {
                case ["--brain", "migrate"]: await admin.MigrarAsync(cancellationToken); break;
                case [Orquestracao, "migrate", ..] when modulo is not null:
                    await admin.MigrarModuloAsync(modulo, destino!, ambiente, expressaoDaSentinela, cancellationToken);
                    break;
                case [Orquestracao, "migrate", ..]:
                    await admin.MigrarOrquestracaoAsync(destino!, ambiente, expressaoDaSentinela, cancellationToken);
                    break;
                case ["--brain", "health"]: return await admin.VerificarSaudeAsync(cancellationToken) ? 0 : 1;
                case ["--brain", "backup", var caminho]: await admin.BackupAsync(caminho, cancellationToken); break;
                case ["--brain", "restore", var caminho]: await admin.RestaurarAsync(caminho, cancellationToken); break;
                default: throw new ArgumentException("Comando administrativo inválido.");
            }
            return 0;
        }
        catch (MigracaoRecusadaException recusa)
        {
            // Texto fixo da barreira, sem valores de conexão: pode ser impresso.
            Console.Error.WriteLine("Migração recusada: " + recusa.Message);
            return MigracaoRecusada;
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            // Exceptions de providers podem conter credenciais ou dados. Não as imprimir.
            Console.Error.WriteLine("Operação de banco falhou; confira configuração, permissões e pré-requisitos.");
            return 1;
        }
    }
}
