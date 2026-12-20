namespace Dante.Domain.Demandas;

// Estados da demanda (AD-103). As transições permitidas vivem em Demanda e são repetidas pelo trigger do banco.
public enum EstadoDaDemanda
{
    Rascunho,
    Pronta,
    EmExecucao,
    AguardandoPessoa,
    Concluida,
    Cancelada
}
