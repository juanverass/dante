namespace Dante.Domain.Demandas;

// De onde a demanda veio. A referência opcional (quem, qual rotina, qual evento, qual conversa) fica na própria demanda.
public enum OrigemDaDemanda
{
    Pessoa,
    Rotina,
    Evento,
    Conversa
}
