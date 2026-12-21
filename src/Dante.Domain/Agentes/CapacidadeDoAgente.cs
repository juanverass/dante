namespace Dante.Domain.Agentes;

// Etiquetas declaradas de papel (AD-68). Servem à validação de papéis e a quem coordena; não concedem permissão.
// Produzir e Atender (AD-116): trabalho que não é código (texto, peças, respostas). Profissão (marketing, prospecção) não é
// capacidade: é instrução e skill da versão. Valores novos sempre no fim: a ordem do enum é a ordem do JSON canônico.
public enum CapacidadeDoAgente
{
    Implementar,
    Revisar,
    Pesquisar,
    Planejar,
    Produzir,
    Atender
}
