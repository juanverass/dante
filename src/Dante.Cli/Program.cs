using Dante.Cli.Transporte;

namespace Dante.Cli;

// Ponto de entrada do executável "dante" (#361). Nenhum Host, hosted service, polling ou Telegram: um comando, uma
// saída, um código. Ctrl+C cancela a consulta em andamento e sai com 130.
public static class Program
{
    public static async Task<int> Main(string[] args)
    {
        using var cancelamento = new CancellationTokenSource();
        Console.CancelKeyPress += (_, evento) =>
        {
            evento.Cancel = true;
            cancelamento.Cancel();
        };
        var aplicacao = new AplicacaoDaCli(new FonteLocalPreguicosa(), Console.Out, Console.Error);
        return await aplicacao.ExecutarAsync(args, cancelamento.Token);
    }

    // Ajuda, versão e uso inválido não leem configuração nenhuma: a fonte local só é criada quando um plano é pedido.
    private sealed class FonteLocalPreguicosa : IFonteDoPlanoDaEsteira
    {
        public Task<Application.IntegracaoDeCodigo.PlanoDaEsteiraDto> PlanejarAsync(
            Application.IntegracaoDeCodigo.PedidoDoPlanoDaEsteiraDto pedido, CancellationToken cancellationToken)
        {
            FonteLocalDoPlanoDaEsteira fonte;
            try
            {
                fonte = FonteLocalDoPlanoDaEsteira.DoHost();
            }
            catch (Exception erro) when (erro is InvalidDataException or FormatException or IOException)
            {
                throw new ConfiguracaoLocalInvalidaException("appsettings.json", erro);
            }
            return fonte.PlanejarAsync(pedido, cancellationToken);
        }
    }
}
