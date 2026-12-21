namespace Dante.Domain.Agentes;

// Quanto da memória (Brain) uma versão concede (AD-116). Sem a ferramenta Brain, só Nenhuma. Esta entrega só guarda a
// concessão; quem a aplica às sessões é uma entrega posterior.
public enum EscopoDeMemoria
{
    Nenhuma,
    Leitura,
    LeituraECaptura
}
