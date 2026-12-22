namespace Dante.Application.Catalogo;

// Item da lista curta de uma sessão: só texto. O conteúdo é lido sob demanda (IEntregaDeSkillsAppService.LerAsync).
public sealed record SkillDaSessaoDto(string Nome, string Descricao, string Hash, IReadOnlyList<string> Arquivos);
