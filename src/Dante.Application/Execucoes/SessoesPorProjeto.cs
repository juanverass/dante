namespace Dante.Application.Execucoes;

// Sessões de agente que cada projeto ocupa agora, contra o limite da operação dele (#480, AD-154). A vaga da conta (AD-96) diz quantas
// cabem no host; esta diz quantas delas um projeto usa. Em memória, como as vagas da conta: as sessões vivem neste processo.
//
// O limite vem de quem chama, lido da operação a cada passo: aumentar vale no próximo, e reduzir só faz os próximos esperarem.
public sealed class SessoesPorProjeto(TimeProvider? relogio = null)
{
    private readonly TimeProvider relogio = relogio ?? TimeProvider.System;
    private readonly object gate = new();
    private readonly Dictionary<string, int> ativas = new(StringComparer.Ordinal);

    public IDisposable Ocupar(string alias, int limite)
    {
        lock (gate)
        {
            var atual = ativas.GetValueOrDefault(alias);
            if (atual >= limite)
                throw new ContaIndisponivelException($"{alias} já usa {atual} sessão(ões) de agente, e o limite do projeto é {limite}",
                    relogio.GetUtcNow() + ControleDeContas.EsperaPorVaga, porFaltaDeVaga: true);
            ativas[alias] = atual + 1;
        }
        return new Vaga(this, alias);
    }

    public int Ativas(string alias)
    {
        lock (gate) return ativas.GetValueOrDefault(alias);
    }

    private sealed class Vaga(SessoesPorProjeto sessoes, string alias) : IDisposable
    {
        private int liberada;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref liberada, 1) == 1) return;
            lock (sessoes.gate) sessoes.ativas[alias]--;
        }
    }
}
