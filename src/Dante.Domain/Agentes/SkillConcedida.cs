namespace Dante.Domain.Agentes;

// Skill que uma versão concede (AD-116): o nome e o SHA-256 (hex minúsculo) da versão exata da skill. A forma é conferida
// por ConfiguracaoDoAgente; esta entrega não carrega nem executa a skill.
public sealed record SkillConcedida(string Nome, string Hash);
