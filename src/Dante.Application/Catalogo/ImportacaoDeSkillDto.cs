namespace Dante.Application.Catalogo;

// VersaoCriada é falso quando o mesmo conteúdo já era uma versão da skill: reimportar não cria versão.
public sealed record ImportacaoDeSkillDto(SkillDto Skill, int NumeroDaVersao, string HashDoConteudo, bool VersaoCriada);
