using Dante.Application.Esteira;
using Dante.Application.Execucoes;
using Dante.Application.IntegracaoDeCodigo;
using Dante.Domain.Execucoes;
using Dante.Worker.Execucoes;
using static Dante.Worker.Supervisao.ArgumentosDaSupervisao;
using static Dante.Worker.Supervisao.ComandoDaSupervisao;

namespace Dante.Worker.Supervisao;

// Esteira contínua (AD-98): situação, retomada de Issue parada e projetos cadastrados.
internal sealed class ModuloDaEsteira : IModuloDaSupervisao
{
    public IEnumerable<ComandoDaSupervisao> Comandos() =>
    [
        Leitura("esteira", 0, async (c, t) => Ok(new
        {
            Habilitada = c.Servicos.GetService<OpcoesDaEsteira>()?.Habilitada ?? false,
            Projetos = c.Servicos.GetService<EsteiraContinua>()?.Selecoes ?? [],
            Contas = c.Servicos.GetService<ControleDeContas>()?.Situacao() ?? [],
            SessoesPorProjeto = (c.Servicos.GetService<EsteiraContinua>()?.Selecoes ?? []).Select(s => new
            {
                s.Alias, Ativas = c.Servicos.GetService<SessoesPorProjeto>()?.Ativas(s.Alias) ?? 0
            }).ToArray(),
            Autorizacoes = (await ModuloDeAutorizacoes.Autorizacoes(c.Servicos).ListarAsync(c.Dono, t)).Where(a => a.Estado is
                EstadoDaAutorizacaoPrevia.Ativa or EstadoDaAutorizacaoPrevia.Pausada).ToArray()
        })),
        // Só leitura do ledger (#478, AD-153): [desde] [até], em qualquer fuso, viram UTC antes do banco.
        new("esteira-relatorio", TipoDeComandoDaSupervisao.Leitura, 0, 2, async (c, t) =>
        {
            if (c.Servicos.GetService<IRelatorioDaEsteiraAppService>() is not { } relatorio)
                return Recusar("O relatório exige a orquestração com banco neste Worker.", 4);
            var (desde, ate) = RelatorioDaEsteiraAppService.Interpretar(c.Argumentos);
            return Ok(await relatorio.GerarAsync(desde, ate, t));
        }),
        Alteracao("esteira-retomar", 1, async (c, t) =>
            await c.Servicos.GetRequiredService<IEsteiraAppService>().RetomarAsync(c.Dono, c.Argumentos[0], t) is { } retomada
                ? Ok(retomada) : Recusar("Issue da esteira não encontrada.")),
        Leitura("projetos", 0, (c, _) => Task.FromResult(Ok(Projetos(c.Servicos))))
    ];

    private static object[] Projetos(IServiceProvider servicos)
    {
        var politicas = servicos.GetRequiredService<IPoliticasDaEsteira>();
        var validacao = servicos.GetService<IValidacaoDoArtefato>();
        return servicos.GetRequiredService<ICatalogoDeRepositorios>().Listar().Select(r =>
        {
            string? recusa = null, hash = null;
            try { hash = politicas.Obter(r.Alias).Hash; }
            catch (FalhaNoProvedorDeCodigoException falha) { recusa = falha.Message; }
            return (object)new { r.Alias, HashDaPolitica = hash, PoliticaIndisponivel = recusa, Validacao = validacao?.Configurada(r.Alias) ?? false };
        }).ToArray();
    }
}
