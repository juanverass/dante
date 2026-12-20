using Dante.Application.Execucoes;
using Dante.Application.Uso;
using Dante.Domain.Agentes;
using Dante.Worker.Execucoes;

namespace Dante.Tests;

// #403 (AD-133): controle de contas real com vagas de sobra e a leitura do reset presa até o fim do teste. Serve aos testes dos
// drivers: o limite que o driver vê fecha a conta antes de alguém ler o canal de eventos, e a recusa vem do limite, nunca da
// falta de vaga. As sondagens não conferem cota, então nenhuma delas abre outra leitura.
internal sealed class ContaComResetPreso : IUsageQuotaReader, IDisposable
{
    private readonly TaskCompletionSource portao = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int leituras;

    public ContaComResetPreso() => Contas = new ControleDeContas(new Dictionary<AgentKind, OpcoesDaConta>
    {
        [AgentKind.Claude] = new(8), [AgentKind.Codex] = new(8)
    }, this);

    public ControleDeContas Contas { get; }
    public int Leituras => Volatile.Read(ref leituras);

    public LimiteDaConta Limite(AgentKind conta) => new(Contas, conta);

    // A recusa acontece antes de qualquer espera: a tentativa já sai concluída com o erro.
    // A recusa fica visível antes de a leitura do reset começar (a conta fecha já no registro do limite): quem confere a contagem
    // espera explicitamente o início de n leituras.
    public async Task AguardarLeiturasAsync(int n)
    {
        var prazo = DateTime.UtcNow + TimeSpan.FromSeconds(20);
        while (Volatile.Read(ref leituras) < n)
        {
            if (DateTime.UtcNow > prazo) throw new TimeoutException($"A leitura {n} do reset não começou.");
            await Task.Delay(10);
        }
    }

    public ContaIndisponivelException? RecusaImediata(AgentKind conta)
    {
        var tentativa = Contas.OcuparAsync(conta, false, false, default);
        if (tentativa.IsCompletedSuccessfully) tentativa.Result.Dispose();
        return tentativa.Exception?.InnerException as ContaIndisponivelException;
    }

    public async Task<UsageReport> ReadAsync(AgentKind agent, CancellationToken cancellationToken = default)
    {
        Interlocked.Increment(ref leituras);
        await portao.Task.WaitAsync(cancellationToken);
        throw new InvalidOperationException("Leitura indisponível no teste.");
    }

    public void Dispose() => portao.TrySetResult();
}
