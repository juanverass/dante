namespace Dante.Domain.Automacao;

// Como uma rotina é disparada (AD-118). Evento é reservado para a #433: nenhuma versão é criada com ele.
public enum TipoDeGatilho
{
    // Dias da semana e horários num fuso IANA.
    Agenda,
    // Intervalo contado do fim da execução anterior, dentro de uma janela de funcionamento.
    Continuo,
    Evento
}
