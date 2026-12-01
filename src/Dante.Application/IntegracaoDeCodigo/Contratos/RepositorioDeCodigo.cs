namespace Dante.Application.IntegracaoDeCodigo;

// Repositório lido no provedor de código (#346), preso a um alias cadastrado e a uma conexão. IdNoProvedor é o ID
// numérico imutável: nulo só no pedido, antes de o provedor confirmá-lo. Todo dado devolvido traz o repositório
// confirmado, e um item cujo repositório não corresponde ao pedido é recusado inteiro (renomeação, transferência ou
// resposta de outro repositório nunca se misturam).
public sealed record RepositorioDeCodigo
{
    public RepositorioDeCodigo(string alias, string nomeCompleto, long? idNoProvedor, ConexaoDeCodigo conexao)
    {
        Alias = CodigoValidator.ExigirAlias(alias);
        NomeCompleto = CodigoValidator.ExigirNomeCompleto(nomeCompleto);
        IdNoProvedor = idNoProvedor is { } id ? CodigoValidator.ExigirPositivo(id, nameof(idNoProvedor)) : null;
        Conexao = conexao ?? throw new ArgumentNullException(nameof(conexao));
    }

    public string Alias { get; }
    public string NomeCompleto { get; }
    public long? IdNoProvedor { get; }
    public ConexaoDeCodigo Conexao { get; }

    public string Nome => NomeCompleto[(NomeCompleto.IndexOf('/') + 1)..];

    // Mesmo alias, mesma conexão, mesmo nome (sem diferenciar maiúsculas, como o provedor) e, quando ambos conhecem o
    // ID, o mesmo ID.
    public bool Corresponde(RepositorioDeCodigo outro) =>
        Alias == outro.Alias && Conexao == outro.Conexao
        && string.Equals(NomeCompleto, outro.NomeCompleto, StringComparison.OrdinalIgnoreCase)
        && (IdNoProvedor is null || outro.IdNoProvedor is null || IdNoProvedor == outro.IdNoProvedor);

    public RepositorioDeCodigo Confirmado(long idNoProvedor) => new(Alias, NomeCompleto, idNoProvedor, Conexao);
}
