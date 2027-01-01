using Dante.Domain.Execucoes;

namespace Dante.Application.Conectores;

// Ferramenta que o dono do host declarou para um conector (#404): nome exato, risco (a mesma ClasseDeRisco do catálogo de
// ações da AD-72, só Leitura ou EfeitoExterno: uma ferramenta de terceiro não escreve no D.A.N.T.E.) e o SHA-256 da forma
// canônica do inputSchema esperado. O que o servidor oferecer fora disso não existe para o D.A.N.T.E.
// Schema (#420): a própria forma canônica, quando o catálogo a leu; é o que o dante_conectores mostra ao agente e o que
// valida os argumentos antes da chamada. Sem ela, a ferramenta não é exposta a agente nenhum.
// Conferencia (#426, AD-125): só numa ferramenta de efeito externo, o nome de uma ferramenta de leitura do mesmo conector que o
// D.A.N.T.E. chama, com os mesmos argumentos do pedido, para descrever o estado real quando a chamada fica Incerto. Opcional.
public sealed record FerramentaDeclarada
{
    public FerramentaDeclarada(string nome, ClasseDeRisco risco, string hashDoSchema, string? schema = null,
        string? conferencia = null)
    {
        Nome = ConectorValidator.ExigirNomeDeFerramenta(nome);
        Risco = risco is ClasseDeRisco.Leitura or ClasseDeRisco.EfeitoExterno ? risco
            : throw new ArgumentException("O risco de uma ferramenta de conector é leitura ou efeito externo.", nameof(risco));
        HashDoSchema = ConectorValidator.ExigirHash(hashDoSchema, nameof(hashDoSchema));
        Schema = schema;
        if (conferencia is not null)
        {
            if (Risco != ClasseDeRisco.EfeitoExterno)
                throw new ArgumentException("Só uma ferramenta de efeito externo declara a leitura de conferência.", nameof(conferencia));
            Conferencia = ConectorValidator.ExigirNomeDeFerramenta(conferencia);
            if (string.Equals(Conferencia, Nome, StringComparison.Ordinal))
                throw new ArgumentException("A leitura de conferência é outra ferramenta, de leitura.", nameof(conferencia));
        }
    }

    public string Nome { get; }
    public ClasseDeRisco Risco { get; }
    public string HashDoSchema { get; }
    public string? Schema { get; }
    public string? Conferencia { get; }
}
