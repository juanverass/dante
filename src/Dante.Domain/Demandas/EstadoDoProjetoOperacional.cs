namespace Dante.Domain.Demandas;

// Ciclo de vida do projeto operacional (AD-103): Ativo → Arquivado. Arquivado é terminal, não aceita demandas nem serve de
// dependência, e a chave continua reservada.
public enum EstadoDoProjetoOperacional
{
    Ativo,
    Arquivado
}
