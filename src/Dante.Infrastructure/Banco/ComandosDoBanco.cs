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

    // O ambiente e a sentinela só são trocados pelos testes; o processo real usa o próprio ambiente e cluster_name.
    internal static async Task<int> ExecutarAsync(IServiceProvider services, string[] args, Func<string, string?> ambiente,
        string expressaoDaSentinela, CancellationToken cancellationToken = default)
    {
        try
        {
            // A confirmação é lida antes de compor qualquer serviço de banco: o comando sem destino nem conecta.
            var destino = args is [Orquestracao, "migrate", .. var confirmacao]
                ? BarreiraDeDestinoDaMigracao.LerConfirmacao(confirmacao)
                : null;
            using var scope = services.CreateScope();
            var admin = scope.ServiceProvider.GetService<AdministracaoDoBanco>() ??
                throw new InvalidOperationException("Banco não configurado.");
            switch (args)
            {
                case ["--brain", "migrate"]: await admin.MigrarAsync(cancellationToken); break;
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
