namespace Dante.Domain.Automacao;

// O que fazer com ocorrências perdidas (Worker parado, rotina pausada, fila cheia) (AD-118). Nunca há recuperação em
// lote: no máximo uma execução, qualquer que seja o número de ocorrências perdidas.
public enum PoliticaDeAtraso
{
    // As ocorrências perdidas são descartadas; segue para a próxima.
    Pular,
    // Uma única execução agora pelo conjunto perdido, e depois a próxima normal.
    ExecutarUmaVez
}
