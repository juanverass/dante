using Dante.Cli.Transporte;
using Dante.Infrastructure.AcessoWeb;
using Microsoft.Extensions.Configuration;

namespace Dante.Cli.AcessoWeb;

// Estado do acesso web do dono no host (#405, AD-136), pela mesma configuração do modo local (appsettings.json ao lado do
// executável e ambiente do processo, nunca argumentos). Desligado por padrão: sem AcessoWeb:Habilitado=true, recusa.
public static class AcessoWebLocal
{
    public static CofreDoAcessoWeb DoHost() => DaConfiguracao(Ler());

    public static CofreDoAcessoWeb DaConfiguracao(IConfiguration configuracao)
    {
        if (!ParametrosDoAcessoWeb.Habilitado(configuracao))
            throw new AcessoWebInvalidoException(
                $"o acesso web não está habilitado neste host ({ParametrosDoAcessoWeb.Secao}:Habilitado=true).");
        return new CofreDoAcessoWeb(ParametrosDoAcessoWeb.DaConfiguracao(configuracao), TimeProvider.System);
    }

    private static IConfiguration Ler()
    {
        try
        {
            return FonteLocalDoPlanoDaEsteira.ConfiguracaoDoHost();
        }
        catch (Exception erro) when (erro is InvalidDataException or FormatException or IOException)
        {
            throw new ConfiguracaoLocalInvalidaException("appsettings.json", erro);
        }
    }
}
