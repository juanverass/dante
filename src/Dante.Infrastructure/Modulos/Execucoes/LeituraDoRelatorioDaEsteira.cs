using Dante.Application.Esteira;
using Dante.Domain.Execucoes;
using Dante.Domain.Grupos;
using Dante.Infrastructure.Data.Orquestracao;
using Microsoft.EntityFrameworkCore;

namespace Dante.Infrastructure.Modulos.Execucoes;

// Os fatos do relatório da operação (#478, AD-153), só do banco e só leitura: os marcos do período e o último de cada chave antes dele,
// as sessões de execução que cruzam o período, e o que o ledger já guardava (validações, decisões, recuperações, vereditos, autorizações)
// das execuções da esteira. Nenhum texto de Issue, diff ou saída sai daqui: só identificadores, estados e os campos de metadados lidos
// pelo cálculo.
public sealed class LeituraDoRelatorioDaEsteira(OrquestracaoDbContext contexto) : ILeituraDoRelatorioDaEsteira
{
    private static readonly TipoDeEventoDeOrquestracao[] TiposDoPeriodo =
    [
        TipoDeEventoDeOrquestracao.ArtefatoValidado, TipoDeEventoDeOrquestracao.SolicitacaoResolvida,
        TipoDeEventoDeOrquestracao.RodadaAdicionalConcedida, TipoDeEventoDeOrquestracao.EscritaRetomada
    ];

    // A capacidade é por provedor, e a seleção tem uma causa por grupo de provedores: o último de cada um, e o cálculo fica com as do
    // último instante do projeto.
    private static readonly string PorProvedor = $"CASE WHEN m.tipo IN ({(int)TipoDeMarcoDaEsteira.Capacidade}, " +
        $"{(int)TipoDeMarcoDaEsteira.MotivoDaSelecao}) THEN m.provedores END";

    public async Task<FatosDoRelatorio> LerAsync(DateTimeOffset desde, DateTimeOffset ate, CancellationToken cancellationToken = default)
    {
        // O banco só aceita instantes em UTC: o fuso do pedido não chega aqui.
        (desde, ate) = (desde.ToUniversalTime(), ate.ToUniversalTime());
        var marcosDoLedger = contexto.Set<MarcoDaEsteira>().AsNoTracking();
        var inicio = await marcosDoLedger.Where(m => m.Tipo == TipoDeMarcoDaEsteira.WorkerIniciado)
            .Select(m => (DateTimeOffset?)m.Quando).MinAsync(cancellationToken);
        var noPeriodo = await marcosDoLedger.Where(m => m.Quando >= desde && m.Quando < ate).ToListAsync(cancellationToken);
        // O estado no início do período: o último marco de cada chave antes dele (Boot; Boot e provedor na capacidade; projeto e provedores
        // na seleção; Issue na espera e na transição).
        // Os tipos entram como constantes: as expressões do DISTINCT ON e do ORDER BY precisam ser as mesmas, e o instante é o parâmetro.
        var antes = await contexto.Set<MarcoDaEsteira>().FromSqlRaw($$"""
            SELECT DISTINCT ON (m.tipo, m.boot, m.alias, m.id_issue_da_esteira, {{PorProvedor}}) m.*, m.xmin
            FROM orquestracao.marcos_da_esteira m
            WHERE m.quando < {0} AND m.tipo <> {{(int)TipoDeMarcoDaEsteira.CiVerde}}
            ORDER BY m.tipo, m.boot, m.alias, m.id_issue_da_esteira, {{PorProvedor}}, m.quando DESC, m.id DESC
            """, desde).AsNoTracking().ToListAsync(cancellationToken);

        var sessoes = await contexto.Set<SessaoDeAgente>().AsNoTracking()
            .Where(s => s.IdExecucao != null && (s.IniciadaEm ?? s.CriadaEm) < ate && (s.EncerradaEm == null || s.EncerradaEm > desde))
            .Select(s => new SessaoNoRelatorio(s.Agente, s.IniciadaEm ?? s.CriadaEm, s.EncerradaEm))
            .ToListAsync(cancellationToken);
        var issues = await contexto.Set<IssueDaEsteira>().AsNoTracking()
            .Select(i => new IssueNoRelatorio(i.Id, i.IdExecucao, i.Alias, i.Issue)).ToListAsync(cancellationToken);
        var execucoesDaEsteira = contexto.Set<IssueDaEsteira>().Select(i => i.IdExecucao);
        var eventos = await contexto.Set<EventoDeOrquestracao>().AsNoTracking()
            .Where(e => e.IdExecucao != null && execucoesDaEsteira.Contains(e.IdExecucao.Value) && TiposDoPeriodo.Contains(e.Tipo) &&
                        e.OcorridoEm >= desde && e.OcorridoEm < ate)
            .Select(e => new EventoNoRelatorio(e.IdExecucao!.Value, e.Tipo, e.Dados, e.OcorridoEm)).ToListAsync(cancellationToken);

        // Revisões e correções das execuções entregues no período, contadas na execução inteira.
        var entregues = noPeriodo.Where(m => m is { Tipo: TipoDeMarcoDaEsteira.IssueTransitou, Para: EstadoDaIssueDaEsteira.Entregue })
            .Select(m => m.IdIssueDaEsteira!.Value).ToHashSet();
        var execucoesEntregues = issues.Where(i => entregues.Contains(i.Id)).Select(i => i.IdExecucao).Distinct().ToArray();
        var revisoes = await contexto.Set<VereditoRegistrado>().AsNoTracking().Where(v => execucoesEntregues.Contains(v.IdExecucao))
            .GroupBy(v => v.IdExecucao).Select(g => new { g.Key, Quantidade = g.Count() }).ToDictionaryAsync(g => g.Key, g => g.Quantidade,
                cancellationToken);
        // Correções: as rodadas de correção da execução, venha o pedido de onde vier (o revisor que requer correções, a pessoa no gate,
        // a validação reprovada, a rodada adicional). Cada rodada conta uma vez, mesmo quando a escrita dela foi retomada em outra etapa.
        var correcoes = (await contexto.Set<EtapaDaExecucao>().AsNoTracking()
                .Where(e => execucoesEntregues.Contains(e.IdExecucao) && e.Passo == TipoDePassoDoRoteiro.Corrigir)
                .Select(e => new { e.IdExecucao, e.Rodada }).Distinct().ToListAsync(cancellationToken))
            .GroupBy(e => e.IdExecucao).ToDictionary(g => g.Key, g => g.Count());

        var autorizacoes = await (
                from e in contexto.Set<EventoDaAutorizacao>().AsNoTracking()
                join a in contexto.Set<AutorizacaoPrevia>().AsNoTracking() on e.IdAutorizacao equals a.Id
                where e.Quando >= desde && e.Quando < ate
                select new { a.Alias, e.Tipo, a.Substitui, e.Detalhe, e.Quando })
            .ToListAsync(cancellationToken);

        return new FatosDoRelatorio
        {
            InicioDaMedicao = inicio,
            Marcos = antes.Concat(noPeriodo).ToArray(),
            Sessoes = sessoes,
            Issues = issues,
            Eventos = eventos,
            RevisoesPorExecucao = revisoes,
            CorrecoesPorExecucao = correcoes,
            // A revogação feita pela troca leva no detalhe a autorização que a substituiu; o detalhe não sai daqui.
            Autorizacoes = autorizacoes.Select(a => new EventoDeAutorizacaoNoRelatorio(a.Alias, a.Tipo,
                a.Tipo == TipoDeEventoDaAutorizacao.Confirmada ? a.Substitui is not null
                    : a.Tipo == TipoDeEventoDaAutorizacao.Revogada && a.Detalhe?.StartsWith("substituída por", StringComparison.Ordinal) == true,
                a.Quando)).ToArray()
        };
    }
}
