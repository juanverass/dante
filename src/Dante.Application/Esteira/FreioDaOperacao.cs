using Dante.Domain.Execucoes;

namespace Dante.Application.Esteira;

// Freio de falha em série da operação permanente (#480, AD-154). Uma autorização com total acaba sozinha; esta não, e um defeito comum a
// todas as Issues (CI fora do ar, base quebrada) consumiria a fila inteira. Depois de Limite paradas seguidas sem entrega, a operação
// tenta uma Issue por Intervalo; a primeira entrega devolve o ritmo. Ninguém precisa soltar o freio.
public static class FreioDaOperacao
{
    public const int Limite = 5;
    public static readonly TimeSpan Intervalo = TimeSpan.FromHours(1);

    // O motivo para não despachar agora; nulo quando pode.
    public static string? Motivo(IReadOnlyCollection<IssueDaEsteira> assumidas, DateTimeOffset agora)
    {
        ArgumentNullException.ThrowIfNull(assumidas);
        var ultimas = assumidas.Where(i => i.Estado != EstadoDaIssueDaEsteira.EmAndamento).OrderByDescending(i => i.AtualizadaEm)
            .Take(Limite).ToArray();
        if (ultimas.Length < Limite || ultimas.Any(i => i.Estado == EstadoDaIssueDaEsteira.Entregue)) return null;
        var parou = ultimas[0].AtualizadaEm;
        var tentando = assumidas.Any(i => i.Estado == EstadoDaIssueDaEsteira.EmAndamento && i.CriadaEm > parou);
        return !tentando && agora - parou >= Intervalo ? null
            : $"as últimas {Limite} demandas pararam sem entrega; uma tentativa por hora até uma ser entregue";
    }
}
