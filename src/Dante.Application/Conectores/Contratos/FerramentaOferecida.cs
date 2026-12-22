namespace Dante.Application.Conectores;

// Ferramenta que o servidor anunciou em tools/list, reduzida ao que a conferência usa: o nome e o SHA-256 da forma
// canônica do inputSchema. Descrição e anotações do servidor não entram: não são confiáveis e não autorizam nada.
// Nome fora do alfabeto do MCP ou hash malformado é recusado com ArgumentException.
public sealed record FerramentaOferecida
{
    public FerramentaOferecida(string nome, string hashDoSchema)
    {
        Nome = ConectorValidator.ExigirNomeDeFerramenta(nome);
        HashDoSchema = ConectorValidator.ExigirHash(hashDoSchema, nameof(hashDoSchema));
    }

    public string Nome { get; }
    public string HashDoSchema { get; }
}
