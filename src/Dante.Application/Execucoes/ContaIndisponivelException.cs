namespace Dante.Application.Execucoes;

// A conta do provider não atende este passo agora (#369, AD-96): vagas de sessão ocupadas, cota no limiar ou sem leitura
// confiável, ou credencial perto do vencimento. Não é falha da execução: quem tem a posse devolve o trabalho à fila, sem
// contar tentativa, disponível em DisponivelEm.
public sealed class ContaIndisponivelException(string motivo, DateTimeOffset disponivelEm) : InvalidOperationException(motivo)
{
    public DateTimeOffset DisponivelEm { get; } = disponivelEm;
}
