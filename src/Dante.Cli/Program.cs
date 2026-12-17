using Dante.Cli.Transporte;

namespace Dante.Cli;

// Ponto de entrada do executável "dante" (#361). Nenhum Host, hosted service, polling ou Telegram: um comando, uma
// saída, um código. O modo remoto (#362) é escolhido por --modo ou DANTE_MODO. Ctrl+C cancela a consulta em
// andamento e sai com 130. O cadastro (#373) só existe neste modo local e só lê a configuração quando pedido.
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
        if (args.FirstOrDefault() == "supervisionar")
            return await Supervisao.ClienteDaSupervisao.ExecutarAsync(args[1..], Console.Out, Console.Error,
                cancelamento.Token);

        if (args is ["tui"]) return await Painel.PainelInterativo.AbrirAsync(Console.Error, cancelamento.Token);

        // A fonte só é criada para o modo escolhido, dentro da consulta: a remota lê DANTE_REMOTO_URL e o cofre; a local,
        // a configuração do host. Nenhuma das duas é tentada quando a outra falha.
        var aplicacao = new AplicacaoDaCli(
            modo => modo == ModoDeConexao.Remoto
                ? FonteRemotaDoPlanoDaEsteira.DoAmbiente(Environment.GetEnvironmentVariable)
                : new FonteLocalPreguicosa(),
            Console.Out, Console.Error, Environment.GetEnvironmentVariable,
            cadastro: Cadastro.CadastroLocal.DoHost);
        return await aplicacao.ExecutarAsync(args, cancelamento.Token);
    }

    // Ajuda, versão e uso inválido não leem configuração nenhuma: a fonte local só é criada quando um plano é pedido.
    private sealed class FonteLocalPreguicosa : IFonteDoPlanoDaEsteira
    {
        public Task<Application.IntegracaoDeCodigo.PlanoDaEsteiraJson.PlanoJson> PlanejarAsync(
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
