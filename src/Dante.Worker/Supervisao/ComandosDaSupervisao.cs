using Dante.Application.Supervisao;
using Dante.Worker.Execucoes;
using Dante.Worker.Jobs;

namespace Dante.Worker.Supervisao;

// Composição dos módulos de comandos da supervisão local (AD-94, AD-104). Comando novo entra no módulo da sua área.
internal sealed class ComandosDaSupervisao(
    IServiceScopeFactory escopos,
    ExecutorDeRoteirosDaFila executor,
    JobRegistry jobs,
    SinalDaFila sinal,
    IdentidadesDoHost? identidades = null)
{
    internal const string Canal = CatalogoDaSupervisao.Canal;

    // Montado na construção: nome repetido falha ao resolver o serviço, antes de o socket escutar.
    private readonly CatalogoDaSupervisao catalogo = new(Modulos(executor, jobs, sinal), escopos, identidades: identidades);

    internal static IModuloDaSupervisao[] Modulos(ExecutorDeRoteirosDaFila executor, JobRegistry jobs, SinalDaFila sinal) =>
    [
        new ModuloDeRoteiros(executor, jobs, sinal),
        new ModuloDeAcoesProtegidas(),
        new ModuloDeAutorizacoes(),
        new ModuloDaEsteira(),
        new ModuloDeCadastros()
    ];

    internal IReadOnlyCollection<ComandoDaSupervisao> Registrados => catalogo.Comandos;

    internal Task<RespostaDaSupervisao> AtenderAsync(uint uid, PedidoDaSupervisao pedido, CancellationToken token) =>
        catalogo.AtenderAsync(uid, pedido, token);
}
