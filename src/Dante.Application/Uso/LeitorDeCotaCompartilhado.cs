using System.Collections.Concurrent;
using Dante.Domain.Agentes;

namespace Dante.Application.Uso;

// Uma leitura de cota por conta para todas as execuções simultâneas (#369, AD-96). A CLI de cada provider tem um login só
// neste Worker, então a cota é da conta, não da execução: com N agentes em paralelo, cada fronteira pediria o mesmo número à
// mesma CLI. Aqui a primeira leitura serve às demais por um intervalo curto, muito menor que a idade máxima de uma leitura
// que decide (LeituraDeCota.IdadeMaxima), com o QueriedAt original. Falha nunca é guardada. Esquecer força leitura nova
// depois de um erro real de limite ou de uma credencial vencida.
public sealed class LeitorDeCotaCompartilhado(IUsageQuotaReader interno, TimeProvider? relogio = null, TimeSpan? validade = null)
    : IUsageQuotaReader
{
    public static readonly TimeSpan ValidadePadrao = TimeSpan.FromSeconds(30);

    private readonly TimeProvider relogio = relogio ?? TimeProvider.System;
    private readonly TimeSpan validade = validade ?? ValidadePadrao;
    private readonly ConcurrentDictionary<AgentKind, Conta> contas = new();

    public async Task<UsageReport> ReadAsync(AgentKind agent, CancellationToken cancellationToken = default)
    {
        var conta = contas.GetOrAdd(agent, _ => new Conta());
        await conta.Vez.WaitAsync(cancellationToken);
        try
        {
            if (conta.Ultima is { } ultima && relogio.GetUtcNow() - ultima.QueriedAt is var idade &&
                idade >= TimeSpan.Zero && idade < validade)
                return ultima;
            conta.Ultima = null;
            return conta.Ultima = await interno.ReadAsync(agent, cancellationToken);
        }
        finally
        {
            conta.Vez.Release();
        }
    }

    public void Esquecer(AgentKind agent)
    {
        if (contas.TryGetValue(agent, out var conta)) conta.Ultima = null;
    }

    private sealed class Conta
    {
        public SemaphoreSlim Vez { get; } = new(1, 1);
        public volatile UsageReport? Ultima;
    }
}
