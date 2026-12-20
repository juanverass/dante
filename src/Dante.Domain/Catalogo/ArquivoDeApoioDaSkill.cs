namespace Dante.Domain.Catalogo;

// Arquivo de texto que acompanha as instruções de uma skill (AD-115). O nome é relativo à pasta da skill, com "/" entre as pastas.
public sealed record ArquivoDeApoioDaSkill(string Nome, string Conteudo);
