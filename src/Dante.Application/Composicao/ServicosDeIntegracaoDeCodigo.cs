using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Dante.Application;

// Leitura de código e seleção de candidatas da esteira (#346): sempre registrada e sem banco. As portas (provedor,
// identidade de código e políticas) vêm da Infrastructure, que responde NaoConfigurado sem conexão ou política no host.
// Nada chama a seleção nesta etapa: ela prepara a esteira, sem ativá-la. As mutações (#350) ficam compostas e sem
// chamador, como a seleção.
internal static class ServicosDeIntegracaoDeCodigo
{
    internal static void Registrar(IServiceCollection services)
    {
        services.TryAddScoped<Dante.Application.IntegracaoDeCodigo.ISelecaoDeCandidatasAppService>(provider =>
            ActivatorUtilities.CreateInstance<Dante.Application.IntegracaoDeCodigo.SelecaoDeCandidatasAppService>(provider));

        // Mutações no provedor de código pelo gateway da AD-72 (#350): dependem do ledger (aprovações) e da porta de
        // escrita da Infrastructure. Nada as chama nesta etapa. A conferência da autorização só existe com o ledger; sem
        // ele, o adapter de escrita recusa tudo (fail-closed).
        services.TryAddScoped<Dante.Application.IntegracaoDeCodigo.IMutacoesDeCodigoAppService>(provider =>
            ActivatorUtilities.CreateInstance<Dante.Application.IntegracaoDeCodigo.MutacoesDeCodigoAppService>(provider));
        services.TryAddScoped<Dante.Application.IntegracaoDeCodigo.IConferenciaDeMutacaoAutorizada>(provider =>
            provider.GetService<Dante.Application.Execucoes.IAprovacaoDeAcaoRepository>() is { } aprovacoes
                ? new Dante.Application.IntegracaoDeCodigo.ConferenciaDeMutacaoAutorizada(aprovacoes)
                : null!);
        // O observador de uma mutação Incerta entra no observador composto do gateway (ServicosDeExecucoes).

        // Plano Sombra da esteira (#359): só leitura, sempre composto e sem chamador no host. Sem banco, o cadastro de
        // grupos fica de fora e agentes e revisão saem não configurados; sem leitor de cota ou identidade de CI, os
        // gates respectivos saem indeterminados ou não configurados.
        services.TryAddScoped<Dante.Application.IntegracaoDeCodigo.IPlanoDaEsteiraAppService>(provider =>
            new Dante.Application.IntegracaoDeCodigo.PlanoDaEsteiraAppService(
                provider.GetRequiredService<Dante.Application.IntegracaoDeCodigo.ISelecaoDeCandidatasAppService>(),
                provider.GetRequiredService<Dante.Application.Agentes.ConfinamentoDeEscrita>(),
                provider.GetService<Dante.Application.Grupos.IGrupoDeAgentesRepository>() is null ? null
                    : provider.GetRequiredService<Dante.Application.Grupos.ICadastroDeGruposAppService>(),
                provider.GetService<Dante.Application.Uso.IUsageQuotaReader>(),
                provider.GetService<Dante.Application.IntegracaoDeCi.IRepositoriosDeCi>(),
                provider.GetService<TimeProvider>()));
    }
}
