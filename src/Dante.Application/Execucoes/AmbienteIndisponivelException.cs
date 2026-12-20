namespace Dante.Application.Execucoes;

// O ambiente do host não permite executar o passo agora (#469, AD-148). Não é falha da execução: nada foi iniciado, e o trabalho volta
// à fila sem contar tentativa.
public sealed class AmbienteIndisponivelException(string motivo, DateTimeOffset disponivelEm) : InvalidOperationException(motivo)
{
    public DateTimeOffset DisponivelEm { get; } = disponivelEm;
}
