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
        Alteracao("autorizacao-substituir", 7, SubstituirAsync),
        // Operação permanente (AD-154): configurada uma vez por projeto, confirmada por autorizacao-confirmar.
        Alteracao("operacao-propor", 5, async (c, t) => Ok(await Autorizacoes(c.Servicos).ProporOperacaoAsync(c.Dono,
            new NovaOperacaoDto(Alias(c.Argumentos[0]), Lista(c.Argumentos[1]), Acoes(c.Argumentos[4]), Numero(c.Argumentos[2]),
                Numero(c.Argumentos[3])), t))),
        Alteracao("operacao-capacidade", 3, async (c, t) =>
            Autorizacao(await Autorizacoes(c.Servicos).AlterarCapacidadeAsync(c.Dono, Id(c.Argumentos[0]), Numero(c.Argumentos[1]),
                Numero(c.Argumentos[2]), t))),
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
        return Ok(await Autorizacoes(c.Servicos).ProporAsync(c.Dono, Nova(Alias(repo), grupos, paralelismo, maximo, dias, acoes,
            issues is [var lista] ? Lista(lista).Select(Numero).ToArray() : null), t));
    }

    // Troca sem esvaziar a fila (AD-143). O projeto é o da autorização em vigor; "407:refazer" na lista recomeça a Issue do zero.
    private static async Task<RespostaDaSupervisao> SubstituirAsync(ChamadaDaSupervisao c, CancellationToken t)
    {
        const string Refazer = ":refazer";
        var atual = Id(c.Argumentos[0]);
        if ((await Autorizacoes(c.Servicos).ListarAsync(c.Dono, t)).FirstOrDefault(a => a.Id == atual && a.Alias is not null) is not { } emVigor)
            return Recusar("Autorização não encontrada.");
        var itens = Lista(c.Argumentos[6]);
        var issues = itens.Select(i => Numero(i.EndsWith(Refazer, StringComparison.Ordinal) ? i[..^Refazer.Length] : i)).ToArray();
        var refazer = itens.Where(i => i.EndsWith(Refazer, StringComparison.Ordinal)).Select(i => Numero(i[..^Refazer.Length])).ToArray();
        return Ok(await Autorizacoes(c.Servicos).ProporAsync(c.Dono, Nova(emVigor.Alias!, c.Argumentos[1], c.Argumentos[2], c.Argumentos[3],
            c.Argumentos[4], c.Argumentos[5], issues) with { Substitui = atual, Refazer = refazer }, t));
    }

    private static NovaAutorizacaoPreviaDto Nova(string alias, string grupos, string paralelismo, string maximo, string dias, string acoes,
        int[]? issues) => new(alias, Lista(grupos), Acoes(acoes), Numero(paralelismo),
            Numero(maximo), TimeSpan.FromDays(Numero(dias)), issues);

    private static IReadOnlyList<string> Acoes(string acoes) => acoes == "todas" ? AutorizacaoPrevia.AcoesAutorizaveis : Lista(acoes);

    internal static IAutorizacoesPreviasAppService Autorizacoes(IServiceProvider servicos) =>
        servicos.GetRequiredService<IAutorizacoesPreviasAppService>();

    private static RespostaDaSupervisao Autorizacao(AutorizacaoPreviaDto? autorizacao) =>
        autorizacao is null ? Recusar("Autorização não encontrada.") : Ok(autorizacao);
}
