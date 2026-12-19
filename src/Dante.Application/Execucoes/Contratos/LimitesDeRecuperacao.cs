namespace Dante.Application.Execucoes;

// Orquestracao:Esteira:{RodadasAdicionais, RetomadasDeEscrita} (#450, AD-142): quantas vezes cada execução pode ser recuperada sob
// autorização prévia. Escolha do host; ausentes, nada é recuperado.
public sealed record LimitesDeRecuperacao(int RodadasAdicionais = 0, int RetomadasDeEscrita = 0)
{
    public const int Maximo = 5;
    // Rodada adicional parte de trabalho já revisado, então o teto é maior (#471, AD-150).
    public const int MaximoDeRodadas = 10;

    public void Validar()
    {
        if (RodadasAdicionais is < 0 or > MaximoDeRodadas)
            throw new ArgumentException($"Orquestracao:Esteira:RodadasAdicionais vai de 0 a {MaximoDeRodadas}.");
        if (RetomadasDeEscrita is < 0 or > Maximo)
            throw new ArgumentException($"Orquestracao:Esteira:RetomadasDeEscrita vai de 0 a {Maximo}.");
    }
}
