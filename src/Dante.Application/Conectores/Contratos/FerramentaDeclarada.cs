using Dante.Domain.Execucoes;

namespace Dante.Application.Conectores;

// Ferramenta que o dono do host declarou para um conector (#404): nome exato, risco (a mesma ClasseDeRisco do catálogo de
// ações da AD-72, só Leitura ou EfeitoExterno: uma ferramenta de terceiro não escreve no D.A.N.T.E.) e o SHA-256 da forma
// canônica do inputSchema esperado. O que o servidor oferecer fora disso não existe para o D.A.N.T.E.
public sealed record FerramentaDeclarada
{
    public FerramentaDeclarada(string nome, ClasseDeRisco risco, string hashDoSchema)
    {
        Nome = ConectorValidator.ExigirNomeDeFerramenta(nome);
        Risco = risco is ClasseDeRisco.Leitura or ClasseDeRisco.EfeitoExterno ? risco
            : throw new ArgumentException("O risco de uma ferramenta de conector é leitura ou efeito externo.", nameof(risco));
        HashDoSchema = ConectorValidator.ExigirHash(hashDoSchema, nameof(hashDoSchema));
    }

    public string Nome { get; }
    public ClasseDeRisco Risco { get; }
    public string HashDoSchema { get; }
}
