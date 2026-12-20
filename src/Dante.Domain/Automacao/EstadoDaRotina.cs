namespace Dante.Domain.Automacao;

// Ciclo de vida de uma rotina (AD-118): Inativa (nenhuma versão ativada) → Ativa ⇄ Pausada; Arquivada é terminal e
// alcançável de qualquer outro estado. Só uma rotina Ativa, com versão ativada, pode ser disparada (#427).
public enum EstadoDaRotina
{
    Inativa,
    Ativa,
    Pausada,
    Arquivada
}
