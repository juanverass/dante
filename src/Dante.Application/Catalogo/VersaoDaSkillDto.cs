namespace Dante.Application.Catalogo;

// Arquivos: caminhos dos arquivos de apoio. O conteúdo não vai na listagem. Descricao e Arquivos só vêm de versão íntegra
// (Integra): de uma versão recusada pelas validações atuais, a descrição é nula e os arquivos ficam vazios.
public sealed record VersaoDaSkillDto(Guid Id, int Numero, string? Descricao, string HashDoConteudo, bool Integra,
    IReadOnlyList<string> Arquivos, long IdDoAutor, DateTimeOffset CriadaEm);
