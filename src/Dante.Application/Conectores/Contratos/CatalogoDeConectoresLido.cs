namespace Dante.Application.Conectores;

// O catálogo inteiro como foi lido do host (#404). Motivo preenchido: o diretório em si é recusado (link, dentro de um
// repositório Git, caminho relativo, ilegível) e nenhum conector existe. Diretório ausente é catálogo vazio, sem motivo.
public sealed record CatalogoDeConectoresLido(IReadOnlyList<ArquivoDeConector> Arquivos, string? Motivo = null);
