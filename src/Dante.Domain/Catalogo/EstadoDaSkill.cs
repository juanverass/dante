namespace Dante.Domain.Catalogo;

// Ciclo de vida de uma skill (AD-115): Inativa (nenhuma versão ativada) → Ativa ⇄ Desativada. Só uma skill Ativa, com
// versão ativada, chega a uma sessão nova; reativar é outra decisão humana pelo hash.
public enum EstadoDaSkill
{
    Inativa,
    Ativa,
    Desativada
}
