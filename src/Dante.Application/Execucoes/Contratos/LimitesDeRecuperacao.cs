namespace Dante.Application.Execucoes;

// Orquestracao:Esteira:{RodadasAdicionais, RetomadasDeEscrita} (#450, AD-142): quantas vezes cada execução pode ser recuperada sob
// autorização prévia. Escolha do host; ausentes, nada é recuperado.
public sealed record LimitesDeRecuperacao(int RodadasAdicionais = 0, int RetomadasDeEscrita = 0)
{
    public const int Maximo = 5;

    public void Validar()
    {
        if (RodadasAdicionais is < 0 or > Maximo)
            throw new ArgumentException($"Orquestracao:Esteira:RodadasAdicionais vai de 0 a {Maximo}.");
        if (RetomadasDeEscrita is < 0 or > Maximo)
            throw new ArgumentException($"Orquestracao:Esteira:RetomadasDeEscrita vai de 0 a {Maximo}.");
    }
}
