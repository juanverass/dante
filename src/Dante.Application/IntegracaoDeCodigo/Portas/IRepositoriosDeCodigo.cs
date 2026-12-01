namespace Dante.Application.IntegracaoDeCodigo;

// Identidade de código de um alias cadastrado: o dono/repositorio do cadastro (AD-07) e a única conexão do host que o
// libera. Sem rede e sem ler credencial. Sem nome no provedor, sem conexão ou com mais de uma, NaoConfigurado: nunca se
// escolhe uma conexão nem se herda a de outro repositório.
public interface IRepositoriosDeCodigo
{
    RepositorioDeCodigo Resolver(string alias);
}
