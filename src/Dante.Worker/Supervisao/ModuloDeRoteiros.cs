using System.Text.Json;
using Dante.Application.Agentes;
using Dante.Application.Contextos;
using Dante.Application.Execucoes;
using Dante.Application.Grupos;
using Dante.Application.IntegracaoDeCodigo;
using Dante.Application.SegurancaDoBrain;
using Dante.Application.Supervisao;
using Dante.Domain.Agentes;
using Dante.Domain.Execucoes;
using Dante.Worker.Execucoes;
using Dante.Worker.Jobs;
using static Dante.Worker.Supervisao.ArgumentosDaSupervisao;
using static Dante.Worker.Supervisao.ComandoDaSupervisao;

namespace Dante.Worker.Supervisao;

// Roteiros: plano, preparação, liberação, acompanhamento e decisões sobre o artefato.
internal sealed class ModuloDeRoteiros(ExecutorDeRoteirosDaFila executor, JobRegistry jobs, SinalDaFila sinal)
    : IModuloDaSupervisao
{
    public IEnumerable<ComandoDaSupervisao> Comandos() =>
    [
        Leitura("plano", 3, (c, t) => PlanoAsync(c.Servicos, Alias(c.Argumentos[0]), c.Argumentos[1], Numero(c.Argumentos[2]), t)),
        Alteracao("preparar", 6, (c, t) => PrepararAsync(c.Servicos, c.Dono, Alias(c.Argumentos[0]), c.Argumentos[1],
            Numero(c.Argumentos[2]), Id(c.Argumentos[3]), Hash(c.Argumentos[4]), c.Argumentos[5], t)),
        Alteracao("iniciar", 2, (c, t) => IniciarAsync(c.Servicos, c.Dono, c.Argumentos[0], Id(c.Argumentos[1]), t)),
        Leitura("execucoes", 0, async (c, t) =>
            Ok(await c.Servicos.GetRequiredService<IAcompanhamentoDeExecucoesAppService>().ListarAsync(c.Dono, false, t))),
        Leitura("estado", 1, (c, t) => EstadoAsync(c.Servicos, c.Dono, c.Argumentos[0], t)),
        Alteracao("cancelar", 1, async (c, t) => Ok(await c.Servicos.GetRequiredService<IControleDeExecucoesAppService>()
            .SolicitarCancelamentoAsync(c.Dono, c.Argumentos[0], null, t))),
        Alteracao("artefato-aprovar", 2, (c, t) =>
            DecidirAsync(c.Servicos, c.Dono, c.Argumentos[0], new(TipoDeDecisaoHumana.Aprovar, Hash(c.Argumentos[1])), t)),
        Alteracao("artefato-corrigir", 3, (c, t) => DecidirAsync(c.Servicos, c.Dono, c.Argumentos[0],
            new(TipoDeDecisaoHumana.Corrigir, Hash(c.Argumentos[1]), c.Argumentos[2]), t)),
        Alteracao("artefato-recusar", 1, (c, t) =>
            DecidirAsync(c.Servicos, c.Dono, c.Argumentos[0], new(TipoDeDecisaoHumana.Recusar), t)),
        Alteracao("artefato-revisar", 1, async (c, t) => Decisao(await c.Servicos.GetRequiredService<IRoteirosAppService>()
            .RevisarNovamenteAsync(c.Dono, c.Argumentos[0], t))),
        Alteracao("revisao-refazer", 2, (c, t) => RefazerRevisaoAsync(c.Servicos, c.Dono, c.Argumentos[0], c.Argumentos[1], t)),
        Alteracao("entrega", 1, (c, t) => EntregaAsync(c.Servicos, c.Dono, c.Argumentos[0], t))
    ];

    private static async Task<RespostaDaSupervisao> PlanoAsync(IServiceProvider servicos, string alias, string grupo,
        int issue, CancellationToken token)
    {
        var plano = await servicos.GetRequiredService<IPlanoDaEsteiraAppService>()
            .PlanejarAsync(new(alias, grupo, issue), token);
        return new(plano.Situacao == SituacaoDoPlanoDaEsteira.Bloqueado ? 3 : 0,
            ProtocoloDaSupervisao.Dados(PlanoDaEsteiraJson.Mapear(plano)));
    }

    private async Task<RespostaDaSupervisao> PrepararAsync(IServiceProvider servicos, ProprietarioDaExecucao dono,
        string alias, string grupo, int issue, Guid id, string hash, string objetivo, CancellationToken token)
    {
        ProtecaoDeSegredos.GarantirSeguro(objetivo);
        var fila = servicos.GetRequiredService<IFilaDeTrabalho>();
        var chave = ChaveDoRoteiroComClaim.De(dono, alias, issue, id);
        if (await fila.ObterPorChaveAsync(chave, token) is { IdExecucao: { } idExistente })
        {
            var anterior = await servicos.GetRequiredService<IRoteirosAppService>().ObterAsync(idExistente, token);
            if (anterior is null || !dono.EDono(anterior.Canal, anterior.IdDoUsuarioNoCanal) ||
                !string.Equals(anterior.NomeDoGrupo, grupo, StringComparison.OrdinalIgnoreCase) ||
                anterior.HashDoObjetivoOriginal != RoteiroDaExecucao.HashDoObjetivo(idExistente, objetivo.Trim()))
                return Recusar("Identificador já associado a outro pedido de preparação.");
            return Ok(new { anterior.Codigo });
        }

        var plano = await servicos.GetRequiredService<IPlanoDaEsteiraAppService>()
            .PlanejarAsync(new(alias, grupo, issue), token);
        if (plano.Situacao != SituacaoDoPlanoDaEsteira.AguardandoAutorizacaoHumana ||
            !plano.HashDaIdentidade.StartsWith(hash, StringComparison.OrdinalIgnoreCase))
            return Recusar("Os gates de leitura ou o hash do plano mudaram. Consulte o plano novamente.");

        var resolucao = await servicos.GetRequiredService<ICadastroDeGruposAppService>()
            .ResolverParaExecucaoAsync(grupo, token);
        if (!resolucao.Resolvido || resolucao.Versao?.HashDaConfiguracao != plano.HashDoGrupo ||
            resolucao.Participantes.Any(p => !plano.Agentes.Any(a => a.Papel == p.Papel &&
                a.VersaoDoAgente == p.VersaoDoAgente.Numero && a.HashDaVersao == p.VersaoDoAgente.HashDaConfiguracao)))
            return Recusar("O grupo ou os participantes mudaram desde o plano.");

        var resolver = new AgentContextResolver(servicos.GetRequiredService<IWorkspaceGeral>(),
            servicos.GetRequiredService<ICatalogoDeRepositorios>());
        var contexto = resolver.ResolveContext(dono.IdDoUsuario, AgentKind.Codex, alias);
        if (!contexto.Succeeded || contexto.Context is null)
            return Recusar("O repositório do roteiro não está disponível no Worker.");

        var resultado = await executor.CriarAsync(resolucao, objetivo, contexto.Context, dono, chave,
            jobs.LastNumber, aguardarClaim: true, token);
        return resultado.Codigo is null ? Recusar(resultado.Recusa ?? "Roteiro não preparado.")
            : Ok(new { resultado.Codigo });
    }

    private async Task<RespostaDaSupervisao> IniciarAsync(IServiceProvider servicos, ProprietarioDaExecucao dono,
        string codigo, Guid idDaAcao, CancellationToken token)
    {
        if (await servicos.GetRequiredService<ILiberacaoDoRoteiroAppService>().LiberarAsync(dono, codigo, idDaAcao, token) is { } recusa)
            return Recusar(recusa);
        sinal.Sinalizar();
        return Ok(new { Codigo = codigo.ToUpperInvariant(), Liberado = true });
    }

    private static async Task<RespostaDaSupervisao> EstadoAsync(IServiceProvider servicos, ProprietarioDaExecucao dono,
        string codigo, CancellationToken token)
    {
        var roteiro = await servicos.GetRequiredService<IRoteirosAppService>().ObterDoProprietarioAsync(dono, codigo, token);
        if (roteiro is null) return Recusar("Execução não encontrada.");

        var fila = servicos.GetRequiredService<IFilaDeTrabalho>();
        var trabalhos = await fila.ListarAtivosAsync([roteiro.IdExecucao], token);
        var worktrees = await servicos.GetRequiredService<IReservaDeWorktreeRepository>()
            .ListarDaExecucaoAsync(roteiro.IdExecucao, token);
        var vereditos = new List<object>();
        foreach (var etapa in roteiro.Etapas)
        {
            var veredito = await servicos.GetRequiredService<IRoteirosAppService>().ObterVereditoAsync(etapa.IdEtapa, token);
            if (veredito is not null)
                vereditos.Add(new { etapa.Rodada, veredito.Veredito, veredito.HashDoArtefato, veredito.Resumo, veredito.Itens });
        }
        var eventos = (await servicos.GetRequiredService<IEventoDeOrquestracaoRepository>()
            .ListarDaExecucaoAsync(roteiro.IdExecucao, token));
        return Ok(new
        {
            // Só metadados gravados pelo Worker (#369): nenhum texto do agente.
            RevisoesSemVeredito = Dados(TipoDeEventoDeOrquestracao.RevisaoSemVeredito),
            RevisoesRefeitas = Dados(TipoDeEventoDeOrquestracao.RevisaoReaberta),
            Validacoes = Dados(TipoDeEventoDeOrquestracao.ArtefatoValidado),
            roteiro.Codigo, roteiro.Estado, roteiro.NomeDoGrupo, roteiro.AliasDoRepositorio, roteiro.Etapas,
            roteiro.PedidoPendente, Vereditos = vereditos,
            AguardandoClaim = trabalhos.Any(t => t.DisponivelEm == DateTimeOffset.MaxValue),
            Branches = worktrees.Select(r => new { r.Alias, r.Branch, r.ShaBase, r.Estado })
        });

        Dictionary<string, string?>[] Dados(TipoDeEventoDeOrquestracao tipo) => eventos.Where(e => e.Tipo == tipo && e.Dados is not null)
            .Select(e => JsonSerializer.Deserialize<Dictionary<string, string?>>(e.Dados!)!).ToArray();
    }

    // Refazer a revisão (#369): o hash é sempre o completo, e a execução precisa do claim que a liberou.
    private async Task<RespostaDaSupervisao> RefazerRevisaoAsync(IServiceProvider servicos, ProprietarioDaExecucao dono,
        string codigo, string hash, CancellationToken token)
    {
        var roteiros = servicos.GetRequiredService<IRoteirosAppService>();
        var roteiro = await roteiros.ObterDoProprietarioAsync(dono, codigo, token);
        if (roteiro is null) return Recusar("Execução não encontrada.");
        var aprovacoes = await servicos.GetRequiredService<IAprovacaoDeAcaoRepository>()
            .ListarDaExecucaoAsync(roteiro.IdExecucao, token);
        if (!aprovacoes.Any(a => a.Acao == CatalogoDeAcoes.ReivindicarIssue.Nome &&
            a.Estado == EstadoDaAprovacaoDeAcao.Executada && a.Alvo == roteiro.AliasDoRepositorio))
            return Recusar("O roteiro não tem claim executado.");
        var resposta = Decisao(await roteiros.RefazerRevisaoAsync(dono, codigo, hash, token));
        if (resposta.Codigo == 0) sinal.Sinalizar();
        return resposta;
    }

    private static async Task<RespostaDaSupervisao> DecidirAsync(IServiceProvider servicos, ProprietarioDaExecucao dono,
        string codigo, DecisaoHumanaDto decisao, CancellationToken token) =>
        Decisao(await servicos.GetRequiredService<IRoteirosAppService>().DecidirAsync(dono, codigo, decisao, token));

    private static RespostaDaSupervisao Decisao(ResultadoDaDecisaoDto resultado) =>
        new(resultado.Resultado is ResultadoDaDecisao.Aprovada or ResultadoDaDecisao.CorrecaoAgendada or
            ResultadoDaDecisao.Recusada or ResultadoDaDecisao.RevisaoAgendada ? 0 : 3, ProtocoloDaSupervisao.Dados(resultado));

    private static async Task<RespostaDaSupervisao> EntregaAsync(IServiceProvider servicos, ProprietarioDaExecucao dono,
        string codigo, CancellationToken token)
    {
        var pedido = await servicos.GetRequiredService<IEntregaDoArtefatoAppService>()
            .PedirSemExecutarAsync(dono, codigo, null, token);
        return pedido.Resultado == ResultadoDaSolicitacaoDeEntrega.NaoEncontrada
            ? Recusar("Execução não encontrada.") : Ok(pedido);
    }
}
