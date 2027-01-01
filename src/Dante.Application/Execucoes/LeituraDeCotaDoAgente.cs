using Dante.Application.Uso;
using Dante.Domain.Agentes;
using Dante.Domain.Execucoes;

namespace Dante.Application.Execucoes;

// Uma leitura de cota do leitor da AD-31 classificada para decisão (AD-84, #344): sessão, semana e janelas adicionais,
// todas relevantes; janela ausente, falha da consulta ou leitura fora do prazo ficam Indeterminadas, nunca zero. É a
// mesma leitura para a fronteira da continuidade e para o plano Sombra da esteira (#359), que só a exibe.
internal static class LeituraDeCotaDoAgente
{
    internal static async Task<LeituraDeCota> LerAsync(IUsageQuotaReader cotas, AgentKind driver, int limiar,
        Func<DateTimeOffset> agora, CancellationToken cancellationToken, Action<UsageQueryFailure?>? aoLer = null)
    {
        try
        {
            var relatorio = await cotas.ReadAsync(driver, cancellationToken);
            var janelas = new List<JanelaDeCota>();
            var faltam = new List<string>();
            Janela("sessão", relatorio.Session);
            Janela("semana", relatorio.Weekly);
            foreach (var adicional in relatorio.Additional)
                janelas.Add(new JanelaDeCota(adicional.Label ?? "outra janela", adicional.UsedPercent, adicional.ResetsAt));
            return LeituraDeCota.Avaliar(janelas, faltam, relatorio.QueriedAt, agora(), limiar);

            void Janela(string nome, QuotaMetric metrica)
            {
                if (metrica.Window is { } janela) janelas.Add(new JanelaDeCota(nome, janela.UsedPercent, janela.ResetsAt));
                else faltam.Add(nome);
            }
        }
        catch (UsageQueryException exception)
        {
            aoLer?.Invoke(exception.Failure);
            return LeituraDeCota.Indisponivel(exception.Failure.ToString());
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return LeituraDeCota.Indisponivel(exception.GetType().Name);
        }
    }
}
