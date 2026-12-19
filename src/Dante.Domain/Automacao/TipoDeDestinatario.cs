namespace Dante.Domain.Automacao;

// Quem recebe a demanda que a rotina cria (AD-118): um agente registrado ou uma equipe (GrupoDeAgentes, AD-101).
// Os dois vivem no módulo da orquestração e são referenciados só por Id (AD-102).
public enum TipoDeDestinatario
{
    Agente,
    Equipe
}
