namespace Dante.Application.Conectores;

// Resultado da leitura de um arquivo do catálogo (#404): a definição válida, ou o motivo pelo qual só este conector fica
// desabilitado. Id é o nome do arquivo sem extensão; Hash, o SHA-256 dos bytes lidos, quando foi possível lê-los.
public sealed record ArquivoDeConector(string Id, string? Hash, DefinicaoDeConector? Definicao, string? Motivo)
{
    public static ArquivoDeConector Valido(DefinicaoDeConector definicao) => new(definicao.Id, definicao.Hash, definicao, null);

    public static ArquivoDeConector Invalido(string id, string? hash, string motivo) => new(id, hash, null, motivo);
}
