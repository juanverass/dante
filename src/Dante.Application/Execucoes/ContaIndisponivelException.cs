namespace Dante.Application.Execucoes;

// A conta do provider não atende este passo agora (#369, AD-96): vagas de sessão ocupadas, cota no limiar ou sem leitura
// confiável, ou credencial perto do vencimento. Não é falha da execução: quem tem a posse devolve o trabalho à fila, sem
// contar tentativa, disponível em DisponivelEm.
// PorFaltaDeVaga (#498, AD-164): a recusa foi só por capacidade (vagas da conta, reserva para pessoas ou limite do projeto), e uma vaga
// devolvida pode atendê-la antes do prazo. Cota, credencial e limite do provider só mudam pelo prazo.
public sealed class ContaIndisponivelException(string motivo, DateTimeOffset disponivelEm, bool porFaltaDeVaga = false)
    : InvalidOperationException(motivo)
{
    public DateTimeOffset DisponivelEm { get; } = disponivelEm;
    public bool PorFaltaDeVaga { get; } = porFaltaDeVaga;
}
