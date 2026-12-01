using Dante.Application.IntegracaoDeCodigo;
using Dante.Infrastructure.Contextos;

namespace Dante.Infrastructure.IntegracaoDeCodigo;

// Identidade de código de um alias (#346): o dono/repositorio do cadastro (AD-07) e a única conexão do host que libera o
// alias. Sem rede e sem ler credencial; a autorização completa é refeita pelo provedor a cada chamada. Vínculos (AD-58)
// não contam: um repositório vinculado só é lido se uma conexão o liberar pelo próprio alias.
internal sealed class RepositoriosDeCodigoConfigurados(ConexoesDeCodigoAutorizadas conexoes, RepositoryRegistry cadastro)
    : IRepositoriosDeCodigo
{
    public RepositorioDeCodigo Resolver(string alias)
    {
        var cadastrado = cadastro.Get(alias)
            ?? throw Falha(MotivoDaFalhaDeCodigo.NaoConfigurado, "O repositório não está cadastrado no D.A.N.T.E.");
        if (cadastrado.GitHub is not { Length: > 0 } nomeCompleto)
            throw Falha(MotivoDaFalhaDeCodigo.NaoConfigurado, "O cadastro do repositório não informa dono/repositorio no GitHub.");
        return conexoes.QueLiberam(cadastrado.Alias) switch
        {
            [var unica] => new RepositorioDeCodigo(cadastrado.Alias, nomeCompleto, null, unica),
            [] => throw Falha(MotivoDaFalhaDeCodigo.NaoConfigurado, "Nenhuma conexão do GitHub no host libera este repositório."),
            _ => throw Falha(MotivoDaFalhaDeCodigo.NaoConfigurado, "Mais de uma conexão do GitHub libera este repositório; deixe só uma.")
        };
    }

    private static FalhaNoProvedorDeCodigoException Falha(MotivoDaFalhaDeCodigo motivo, string mensagem) => new(motivo, mensagem);
}
