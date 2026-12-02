using System.Reflection;
using Dante.Cli.Argumentos;
using Dante.Cli.Saida;
using Dante.Cli.Transporte;

namespace Dante.Cli;

// Execução de um comando da CLI (#361): analisa os argumentos, consulta a fonte do plano e escreve o resultado.
// stdout recebe só dados (ajuda, versão, plano em texto ou JSON); stderr, só erros, sempre com texto fixo da CLI: nunca
// a mensagem de uma exceção, um valor de configuração ou um argumento recebido. O código de saída segue CodigosDeSaida.
public sealed class AplicacaoDaCli(IFonteDoPlanoDaEsteira fonte, TextWriter saida, TextWriter erros)
{
    public async Task<int> ExecutarAsync(IReadOnlyList<string> args, CancellationToken cancellationToken = default)
    {
        var comando = AnalisadorDeArgumentos.Analisar(args);
        switch (comando)
        {
            case ComandoDaCli.Ajuda ajuda:
                saida.Write(ajuda.Topico is null ? TextosDeAjuda.Geral : TextosDeAjuda.EsteiraPlano);
                return CodigosDeSaida.Sucesso;
            case ComandoDaCli.Versao:
                saida.WriteLine($"dante {Versao()}");
                return CodigosDeSaida.Sucesso;
            case ComandoDaCli.Invalido invalido:
                erros.WriteLine($"erro: {invalido.Mensagem}");
                erros.WriteLine(invalido.Topico is null ? "Use: dante --help" : $"Use: dante {invalido.Topico} --help");
                return CodigosDeSaida.UsoInvalido;
            case ComandoDaCli.PlanoDaEsteira plano:
                return await PlanoAsync(plano, cancellationToken);
            default:
                erros.WriteLine("erro: comando não suportado.");
                return CodigosDeSaida.UsoInvalido;
        }
    }

    private async Task<int> PlanoAsync(ComandoDaCli.PlanoDaEsteira comando, CancellationToken cancellationToken)
    {
        Application.IntegracaoDeCodigo.PlanoDaEsteiraDto plano;
        try
        {
            plano = await fonte.PlanejarAsync(comando.Pedido, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            erros.WriteLine("erro: consulta interrompida; nada foi executado.");
            return CodigosDeSaida.Cancelado;
        }
        catch (ConfiguracaoLocalInvalidaException invalida)
        {
            erros.WriteLine($"erro: configuração local do host inválida ({invalida.Parte}). Confira a configuração do " +
                "serviço (dante.env/appsettings); o mesmo problema impediria o Worker de subir. Nada foi lido.");
            return CodigosDeSaida.ConfiguracaoInvalida;
        }
        catch (Exception)
        {
            erros.WriteLine("erro: falha interna ao montar o plano; nada foi executado. Detalhes não são exibidos para " +
                "não expor configuração do host.");
            return CodigosDeSaida.FalhaInterna;
        }

        if (comando.Json) saida.WriteLine(PlanoDaEsteiraJson.Serializar(plano));
        else PlanoDaEsteiraTexto.Escrever(plano, saida);
        return plano.Situacao == Application.IntegracaoDeCodigo.SituacaoDoPlanoDaEsteira.AguardandoAutorizacaoHumana
            ? CodigosDeSaida.Sucesso
            : CodigosDeSaida.PlanoBloqueado;
    }

    public static string Versao()
    {
        var informada = typeof(AplicacaoDaCli).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()
            ?.InformationalVersion;
        return string.IsNullOrWhiteSpace(informada) ? "0.0.0" : Sanitizacao.Texto(informada);
    }
}
