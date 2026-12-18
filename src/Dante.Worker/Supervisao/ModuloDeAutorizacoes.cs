using Dante.Application.Execucoes;
using Dante.Domain.Execucoes;
using Dante.Application.Supervisao;
using static Dante.Worker.Supervisao.ArgumentosDaSupervisao;
using static Dante.Worker.Supervisao.ComandoDaSupervisao;

namespace Dante.Worker.Supervisao;

// Autorizações prévias (AD-97): proposta, confirmação pelo hash e controle do ciclo de vida.
internal sealed class ModuloDeAutorizacoes : IModuloDaSupervisao
{
    public IEnumerable<ComandoDaSupervisao> Comandos() =>
    [
        Leitura("autorizacoes", 0, async (c, t) => Ok(await Autorizacoes(c.Servicos).ListarAsync(c.Dono, t))),
        // A lista de Issues é opcional: seis ou sete argumentos.
        new("autorizacao-propor", TipoDeComandoDaSupervisao.Alteracao, 6, 7, ProporAsync),
        Alteracao("autorizacao-confirmar", 2, async (c, t) =>
            Autorizacao(await Autorizacoes(c.Servicos).ConfirmarAsync(c.Dono, Id(c.Argumentos[0]), Hash(c.Argumentos[1]), t))),
        Alteracao("autorizacao-pausar", 1, async (c, t) =>
            Autorizacao(await Autorizacoes(c.Servicos).PausarAsync(c.Dono, Id(c.Argumentos[0]), null, t))),
        Alteracao("autorizacao-retomar", 1, async (c, t) =>
            Autorizacao(await Autorizacoes(c.Servicos).RetomarAsync(c.Dono, Id(c.Argumentos[0]), t))),
        Alteracao("autorizacao-revogar", 1, async (c, t) =>
            Autorizacao(await Autorizacoes(c.Servicos).RevogarAsync(c.Dono, Id(c.Argumentos[0]), null, t)))
    ];

    private static async Task<RespostaDaSupervisao> ProporAsync(ChamadaDaSupervisao c, CancellationToken t)
    {
        var (repo, grupos, paralelismo, maximo, dias, acoes, issues) = (c.Argumentos[0], c.Argumentos[1], c.Argumentos[2],
            c.Argumentos[3], c.Argumentos[4], c.Argumentos[5], c.Argumentos[6..]);
        return Ok(await Autorizacoes(c.Servicos).ProporAsync(c.Dono, new(Alias(repo), Lista(grupos),
            acoes == "todas" ? AutorizacaoPrevia.AcoesAutorizaveis : Lista(acoes), Numero(paralelismo), Numero(maximo),
            TimeSpan.FromDays(Numero(dias)), issues is [var lista] ? Lista(lista).Select(Numero).ToArray() : null), t));
    }

    internal static IAutorizacoesPreviasAppService Autorizacoes(IServiceProvider servicos) =>
        servicos.GetRequiredService<IAutorizacoesPreviasAppService>();

    private static RespostaDaSupervisao Autorizacao(AutorizacaoPreviaDto? autorizacao) =>
        autorizacao is null ? Recusar("Autorização não encontrada.") : Ok(autorizacao);
}
