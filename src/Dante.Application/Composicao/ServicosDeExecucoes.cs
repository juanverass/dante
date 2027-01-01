using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Dante.Application;

// Ledger de execuções (AD-66). Como no Brain, o caso de uso é sempre registrado; as portas do ledger só existem
// com banco configurado, e o host decide usá-lo pela chave Orquestracao:Habilitada.
internal static class ServicosDeExecucoes
{
    // Sem as portas de planilhas ou do ledger, o caso de uso não se compõe: a escrita aprovada fica sem quem a execute, e nada roda.
    private static Dante.Application.Planilhas.IPlanilhasDaExecucaoAppService? PlanilhasDaExecucao(IServiceProvider provider)
    {
        try
        {
            return provider.GetService<Dante.Application.Planilhas.IPlanilhasDaExecucaoAppService>();
        }
        catch (InvalidOperationException)
        {
            return null;
        }
    }

    internal static void Registrar(IServiceCollection services)
    {
        services.TryAddScoped<Dante.Application.Execucoes.ILedgerDeExecucoesAppService>(provider =>
            ActivatorUtilities.CreateInstance<Dante.Application.Execucoes.LedgerDeExecucoesAppService>(provider));
        // Fila durável e recuperação (AD-67).
        services.TryAddScoped<Dante.Application.Execucoes.IFilaDeExecucoesAppService>(provider =>
            ActivatorUtilities.CreateInstance<Dante.Application.Execucoes.FilaDeExecucoesAppService>(provider));
        services.TryAddScoped<Dante.Application.Execucoes.IRecuperacaoDeExecucoesAppService>(provider =>
            ActivatorUtilities.CreateInstance<Dante.Application.Execucoes.RecuperacaoDeExecucoesAppService>(provider));
        // Acompanhamento e controle pelo proprietário (#305), neutros de interface. O canal de cancelamento é o atalho
        // em memória entre o caso de uso e quem tem a posse neste processo; o pedido durável é o evento no ledger.
        services.TryAddSingleton<Dante.Application.Execucoes.CanalDeCancelamento>();
        services.TryAddScoped<Dante.Application.Execucoes.IAcompanhamentoDeExecucoesAppService>(provider =>
            ActivatorUtilities.CreateInstance<Dante.Application.Execucoes.AcompanhamentoDeExecucoesAppService>(provider));
        // Eventos ao vivo para o dono (#410, AD-135): leitura por cursor, neutra de interface.
        services.TryAddScoped<Dante.Application.Execucoes.IEventosAoVivoAppService>(provider =>
            ActivatorUtilities.CreateInstance<Dante.Application.Execucoes.EventosAoVivoAppService>(provider));
        services.TryAddScoped<Dante.Application.Execucoes.IControleDeExecucoesAppService>(provider =>
            ActivatorUtilities.CreateInstance<Dante.Application.Execucoes.ControleDeExecucoesAppService>(provider));
        // Worktrees de execução de escrita (#307, AD-71): depende de OpcoesDeWorktrees e do gerenciador Git, compostos
        // pelo host junto com a fila.
        services.TryAddScoped<Dante.Application.Execucoes.IReservasDeWorktreeAppService>(provider =>
            ActivatorUtilities.CreateInstance<Dante.Application.Execucoes.ReservasDeWorktreeAppService>(provider));
        // Roteiro de grupo (#308): snapshot, progressão fixa e gate humano persistido.
        services.TryAddScoped<Dante.Application.Execucoes.IRoteirosAppService>(provider =>
            ActivatorUtilities.CreateInstance<Dante.Application.Execucoes.RoteirosAppService>(provider));
        // Continuidade por cota dos passos de escrita do roteiro (#344): cotas lidas na hora (AD-31), gravação sob posse.
        services.TryAddScoped<Dante.Application.Execucoes.IContinuidadeDoRoteiroAppService>(provider =>
            ActivatorUtilities.CreateInstance<Dante.Application.Execucoes.ContinuidadeDoRoteiroAppService>(provider));
        // Delegação rastreada (#309, AD-70): solicitação serializada por raiz, ciclo da subordinada e retomada da origem.
        services.TryAddScoped<Dante.Application.Execucoes.IDelegacoesAppService>(provider =>
            ActivatorUtilities.CreateInstance<Dante.Application.Execucoes.DelegacoesAppService>(provider));
        // Coordenação por papel (#310, AD-75): plano validado, gate do plano, despacho sequencial e consolidação mecânica.
        services.TryAddScoped<Dante.Application.Execucoes.ICoordenacoesAppService>(provider =>
            ActivatorUtilities.CreateInstance<Dante.Application.Execucoes.CoordenacoesAppService>(provider));
        // Gateway das ferramentas de sessão (AD-72, #311): sem estado e sem banco; as ferramentas do dante_coordenacao
        // passam por ele com política Nunca. As aprovações de ação protegida dependem do ledger, como os demais.
        services.TryAddScoped<Dante.Application.Execucoes.IGatewayDeFerramentas,
            Dante.Application.Execucoes.GatewayDeFerramentas>();
        services.TryAddScoped<Dante.Application.Execucoes.IAprovacoesDeAcaoAppService>(provider =>
            ActivatorUtilities.CreateInstance<Dante.Application.Execucoes.AprovacoesDeAcaoAppService>(provider));
        // Artefatos versionados das execuções (#425, AD-109): metadados no ledger, conteúdo no diretório privado do host.
        services.TryAddScoped<Dante.Application.Artefatos.IArtefatosAppService>(provider =>
            ActivatorUtilities.CreateInstance<Dante.Application.Artefatos.ArtefatosAppService>(provider));
        services.TryAddScoped<Dante.Application.Execucoes.ILiberacaoDoRoteiroAppService>(provider =>
            ActivatorUtilities.CreateInstance<Dante.Application.Execucoes.LiberacaoDoRoteiroAppService>(provider));
        // Execução contínua (AD-99, #369): escolhe e avança; quem marca o ritmo é o host que a habilitar.
        services.TryAddScoped<Dante.Application.Esteira.IEsteiraAppService>(provider =>
            ActivatorUtilities.CreateInstance<Dante.Application.Esteira.EsteiraAppService>(provider));
        // Relatório da operação (#478, AD-153): os marcos gravados pela esteira e a leitura do período, só do banco.
        services.TryAddScoped<Dante.Application.Esteira.IRegistroDaEsteira>(provider =>
            ActivatorUtilities.CreateInstance<Dante.Application.Esteira.RegistroDaEsteira>(provider));
        services.TryAddScoped<Dante.Application.Esteira.IRelatorioDaEsteiraAppService>(provider =>
            ActivatorUtilities.CreateInstance<Dante.Application.Esteira.RelatorioDaEsteiraAppService>(provider));
        // O CI das PRs da esteira, só para mostrar (#497, AD-163): o último sinal fica na memória do host, e a leitura só lê.
        services.TryAddSingleton<Dante.Application.Esteira.SinaisDoCiDasPrs>();
        services.TryAddScoped<Dante.Application.Esteira.ILeituraDoCiDasPrs>(provider =>
            ActivatorUtilities.CreateInstance<Dante.Application.Esteira.LeituraDoCiDasPrs>(provider));
        // Atualização da PR atrasada em relação à branch principal (#423, AD-134): registrada como a esteira, sem host que a chame.
        // As portas do host (integração, base, validação, agentes, identidade) entram se existirem; sem elas, o passo recusa.
        services.TryAddScoped<Dante.Application.Esteira.IAtualizacaoDaPrAppService>(provider =>
            ActivatorUtilities.CreateInstance<Dante.Application.Esteira.AtualizacaoDaPrAppService>(provider));
        // Autorizações prévias por projeto (AD-97, #369): propor, confirmar pelo hash, pausar e revogar.
        services.TryAddScoped<Dante.Application.Execucoes.IAutorizacoesPreviasAppService>(provider =>
            ActivatorUtilities.CreateInstance<Dante.Application.Execucoes.AutorizacoesPreviasAppService>(provider));
        // Entrega do artefato aprovado do roteiro (#311, PR 3), primeiro consumidor do gateway: depende do Git fechado
        // (ICommitDeWorktree) composto com a fila e da identidade configurada pelo host (OpcoesDaEntrega).
        services.TryAddScoped<Dante.Application.Execucoes.IEntregaDoArtefatoAppService>(provider =>
            ActivatorUtilities.CreateInstance<Dante.Application.Execucoes.EntregaDoArtefatoAppService>(provider,
                // Só para conferir um push incerto (#416): resolvido quando há um.
                () => provider.GetService<Dante.Application.IntegracaoDeCodigo.IMutacoesDeCodigoAppService>()));
        // Consumidor confiável das ações aprovadas (#352): despacha a aprovada do dono ao consumidor da ação dela (a
        // entrega ou as mutações de código), que remonta, confere e executa pelo gateway. Cada consumidor só é resolvido
        // quando a ação é dele.
        services.TryAddScoped<Dante.Application.Execucoes.IConsumidorDeAcoesAprovadas>(provider =>
            new Dante.Application.Execucoes.ConsumidorDeAcoesAprovadas(
                provider.GetRequiredService<Dante.Application.Execucoes.IAprovacaoDeAcaoRepository>(),
                () => provider.GetService<Dante.Application.Execucoes.IEntregaDoArtefatoAppService>(),
                () => provider.GetService<Dante.Application.IntegracaoDeCodigo.IMutacoesDeCodigoAppService>(),
                () => PlanilhasDaExecucao(provider)));
        // Planilhas em execuções automáticas (#430, AD-130): concessão do projeto, leitura e escrita pelo gateway. As portas de planilhas e
        // do ledger são exigidas ao resolver; sem elas, nenhuma execução automática recebe planilhas.
        services.TryAddScoped<Dante.Application.Planilhas.IPlanilhasDaExecucaoAppService>(provider =>
            ActivatorUtilities.CreateInstance<Dante.Application.Planilhas.PlanilhasDaExecucaoAppService>(provider));
        // O estado real de uma ação que ficou Incerta, para o gateway: a entrega (sem o Git fechado, não observa nada) e
        // as mutações do provedor de código (#350; sem as portas de código, nada), num único observador composto.
        if (!services.Any(s => s.ServiceType == typeof(Dante.Application.Execucoes.IObservadorDeAcaoProtegida)))
            services.AddScoped<Dante.Application.Execucoes.IObservadorDeAcaoProtegida>(provider =>
                new Dante.Application.Execucoes.ObservadoresDasAcoesProtegidas(
                [
                    ActivatorUtilities.CreateInstance<Dante.Application.Execucoes.ObservadorDaEntregaDoArtefato>(provider),
                    new Dante.Application.IntegracaoDeCodigo.ObservadorDasMutacoesDeCodigo(
                        provider.GetService<Dante.Application.IntegracaoDeCodigo.IRepositoriosDeCodigo>(),
                        provider.GetService<Dante.Application.IntegracaoDeCodigo.IMutacoesDeCodigo>()),
                    new Dante.Application.Planilhas.ObservadorDaEscritaEmPlanilha(() => PlanilhasDaExecucao(provider))
                ]));
    }
}
