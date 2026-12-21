namespace Dante.Application.Conectores;

// Situação de uma ferramenta declarada no host. Só Disponivel pode, no futuro, ser oferecida a alguém. SchemaDivergente:
// o servidor anunciou outro inputSchema (ou o mesmo nome duas vezes). AusenteNoServidor: declarada e não anunciada.
// Ferramentas anunciadas sem declaração não têm situação nem nome no estado: só a contagem (EstadoDoConectorDto).
public enum SituacaoDaFerramenta
{
    Disponivel,
    SchemaDivergente,
    AusenteNoServidor
}
