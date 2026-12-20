using Dante.Application.IntegracaoDeCi;
using Dante.Infrastructure.Contextos;
using Microsoft.Extensions.Configuration;

namespace Dante.Infrastructure.IntegracaoDeCi;

// Disparos do CI manual declarados pelo dono do host (#417, AD-132), um por repositório:
//
//   IntegracaoDeCi__Disparos__<id>__Repositorio     = @alias
//   IntegracaoDeCi__Disparos__<id>__Workflow        = dante-ci.yml
//   IntegracaoDeCi__Disparos__<id>__PrefixoDaBranch = dante/
//
// O workflow é só o nome do arquivo em .github/workflows; a branch da PR precisa começar pelo prefixo, sempre dante/…. Sem seção,
// nenhum disparo existe e a ação github.disparar_ci não tem para onde ir. Configuração malformada, incompleta ou com dois disparos
// para o mesmo repositório é recusada na composição, nunca aproximada. Nada aqui é credencial: o disparo usa a GitHub App da
// conexão de código, com um token só dele (actions: write).
internal sealed class DisparosDeCiConfigurados : IDisparosDeCi
{
    internal const string Secao = "IntegracaoDeCi:Disparos";

    private readonly IReadOnlyDictionary<string, DisparoDeCi> porAlias;

    internal DisparosDeCiConfigurados(IEnumerable<DisparoDeCi> disparos)
    {
        var mapa = new Dictionary<string, DisparoDeCi>(StringComparer.Ordinal);
        foreach (var disparo in disparos)
            if (!mapa.TryAdd(RepositoryRegistry.NormalizeAlias(disparo.Alias), disparo))
                throw new ArgumentException($"Mais de um disparo de CI para {disparo.Alias}; deixe só um.");
        porAlias = mapa;
    }

    internal static DisparosDeCiConfigurados DaConfiguracao(IConfiguration configuracao) =>
        new(configuracao.GetSection(Secao).GetChildren().Select(secao =>
        {
            try
            {
                return new DisparoDeCi(RepositoryRegistry.NormalizeAlias(secao["Repositorio"] ?? string.Empty),
                    secao["Workflow"] ?? string.Empty, secao["PrefixoDaBranch"] ?? string.Empty);
            }
            catch (ArgumentException ex)
            {
                throw new ArgumentException($"O disparo de CI {secao.Key} está malformado: {ex.Message}", ex);
            }
        }).ToArray());

    public DisparoDeCi? Obter(string alias)
    {
        try
        {
            return porAlias.GetValueOrDefault(RepositoryRegistry.NormalizeAlias(alias));
        }
        catch (ArgumentException)
        {
            return null;
        }
    }
}
