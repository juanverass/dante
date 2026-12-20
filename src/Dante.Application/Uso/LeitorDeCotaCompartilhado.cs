using System.Collections.Concurrent;
using Dante.Domain.Agentes;

namespace Dante.Application.Uso;

// Uma leitura de cota por conta para todas as execuções simultâneas (#369, AD-96). A CLI de cada provider tem um login só
// neste Worker, então a cota é da conta, não da execução: com N agentes em paralelo, cada fronteira pediria o mesmo número à
// mesma CLI. Aqui a primeira leitura serve às demais por um intervalo curto, muito menor que a idade máxima de uma leitura
// que decide (LeituraDeCota.IdadeMaxima), com o QueriedAt original. Falha nunca é guardada. Esquecer força leitura nova
// depois de um erro real de limite ou de uma credencial vencida: só serve depois dele uma leitura que começou depois dele. Uma
// leitura já em curso quando Esquecer é chamado devolve o resultado a quem a pediu, mas não o guarda para os seguintes (#403,
// AD-133): dois limites sobrepostos leem o reset duas vezes, e o segundo, mais longo, não se perde.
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
            if (conta.Ultima is { } ultima && relogio.GetUtcNow() - ultima.Leitura.QueriedAt is var idade &&
                idade >= TimeSpan.Zero && idade < validade && ultima.Geracao == conta.Geracao)
                return ultima.Leitura;
            conta.Ultima = null;
            // A geração de quando a leitura começa: um Esquecer durante ela a torna velha para quem vier depois.
            var geracao = conta.Geracao;
            var leitura = await interno.ReadAsync(agent, cancellationToken);
            conta.Ultima = new Guardada(leitura, geracao);
            return leitura;
        }
        finally
        {
            conta.Vez.Release();
        }
    }

    public void Esquecer(AgentKind agent)
    {
        var conta = contas.GetOrAdd(agent, _ => new Conta());
        Interlocked.Increment(ref conta.geracao);
        conta.Ultima = null;
    }

    private sealed record Guardada(UsageReport Leitura, long Geracao);

    private sealed class Conta
    {
        internal long geracao;
        public SemaphoreSlim Vez { get; } = new(1, 1);
        public volatile Guardada? Ultima;
        public long Geracao => Interlocked.Read(ref geracao);
    }
}
