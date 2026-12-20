using Dante.Domain.Catalogo;

namespace Dante.Application.Catalogo;

// O texto do SKILL.md da raiz e os demais arquivos, com caminho relativo e "/".
public sealed record DiretorioDeSkillLidoDto(string SkillMd, IReadOnlyList<ArquivoDeApoioDaSkill> Arquivos);
