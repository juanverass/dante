using Dante.Application.SegurancaDoBrain;
using Dante.Domain.Agentes;
using Dante.Infrastructure.SegurancaDoBrain;
using Dante.Worker.Execucoes;
using Microsoft.Extensions.Configuration;

namespace Dante.Worker.Brain;

// Memória do projeto (#421, AD-123) na abertura de uma sessão do orquestrador, antes de qualquer processo. A identidade é a do
// dono da raiz, pelo canal do ledger: hoje só o Telegram tem identidade no Brain. Sem memória (Nenhuma ou projeto sem vínculo
// completo) nada é pedido. Com memória pedida e vinculada, falta de banco, de serviço, de identidade ou de acesso recusa: não
// há memória alternativa nem abertura silenciosa sem ela.
internal static class AberturaDaMemoriaDoProjeto
{
    public const string RecusaIndisponivel = "o Brain não está disponível neste host (banco ou serviço ausente).";

    public static async Task<ResolucaoDaMemoriaDto> ResolverAsync(IServiceScopeFactory escopos, string canal, long idDoUsuario,
        VinculoDaMemoriaDto vinculo, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(vinculo);
        if (vinculo.Concessao == EscopoDeMemoria.Nenhuma || vinculo.IdEspacoDoBrain is null || vinculo.IdProjetoDoBrain is null)
            return ResolucaoDaMemoriaDto.SemMemoria;
        try
        {
            await using var escopo = escopos.CreateAsyncScope();
            var servicos = escopo.ServiceProvider;
            if (string.IsNullOrWhiteSpace(servicos.GetService<IConfiguration>()?.GetConnectionString("Dante")) ||
                servicos.GetService<IdentidadeTelegramDoBrain>() is not { } identidades ||
                servicos.GetService<MemoriaDoProjetoAppService>() is not { } memoria)
                return new(null, RecusaIndisponivel);
            IdentidadeDoBrain? dono = null;
            if (canal == LedgerChannel.Telegram)
                try { dono = identidades.Resolver(idDoUsuario); }
                catch (UnauthorizedAccessException) { }
            return await memoria.ResolverAsync(dono, vinculo, cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            return new(null, RecusaIndisponivel);
        }
    }
}
