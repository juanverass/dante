namespace Dante.Application.IntegracaoDeCodigo;

// Política da esteira do alias, lida do host (fora de qualquer repositório Git) a cada chamada, com o SHA-256 dos bytes
// lidos. Ausente, ilegível, inválida ou guardada dentro de um repositório responde
// FalhaNoProvedorDeCodigoException(NaoConfigurado): a falta de política nunca autoriza nada.
public interface IPoliticasDaEsteira
{
    PoliticaDaEsteira Obter(string alias);
}
