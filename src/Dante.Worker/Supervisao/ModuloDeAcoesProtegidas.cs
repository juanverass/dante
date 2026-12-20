using System.Globalization;
using Dante.Application.Execucoes;
using Dante.Application.IntegracaoDeCi;
using Dante.Application.IntegracaoDeCodigo;
using Dante.Application.Supervisao;
using Dante.Domain.Execucoes;
using static Dante.Worker.Supervisao.ArgumentosDaSupervisao;
using static Dante.Worker.Supervisao.ComandoDaSupervisao;

namespace Dante.Worker.Supervisao;

// Ações protegidas no GitHub e o gateway que as aprova e executa; o CI é consulta.
internal sealed class ModuloDeAcoesProtegidas : IModuloDaSupervisao
{
    public IEnumerable<ComandoDaSupervisao> Comandos() =>
    [
        Alteracao("claim", 3, (c, t) => GitHubAsync(c.Servicos, c.Dono, c.Nome, c.Argumentos[0], Alias(c.Argumentos[1]),
            Numero(c.Argumentos[2]), null, t)),
        Alteracao("publicar", 4, PublicarOuPrAsync),
        Alteracao("pr", 4, PublicarOuPrAsync),
        Leitura("acoes", 0, async (c, t) =>
            Ok(await c.Servicos.GetRequiredService<IAprovacoesDeAcaoAppService>().ListarRecentesAsync(c.Dono, 20, t))),
        Leitura("acao", 1, async (c, t) =>
            (await c.Servicos.GetRequiredService<IAprovacoesDeAcaoAppService>().ObterAsync(c.Dono, Id(c.Argumentos[0]), t)) is { } acao
                ? Ok(acao) : Recusar("Pedido não encontrado.")),
        Alteracao("aprovar", 2, (c, t) => DecidirAcaoAsync(c.Servicos, c.Dono, Id(c.Argumentos[0]), Hash(c.Argumentos[1]), t)),
        Alteracao("recusar", 1, (c, t) => DecidirAcaoAsync(c.Servicos, c.Dono, Id(c.Argumentos[0]), null, t)),
        Alteracao("executar", 1, (c, t) => ExecutarAcaoAsync(c.Servicos, c.Dono, Id(c.Argumentos[0]), t)),
        Leitura("ci", 3, (c, t) => CiAsync(c.Servicos, c.Uid, Alias(c.Argumentos[0]), Numero(c.Argumentos[1]),
            Hash(c.Argumentos[2], completo: true), t)),
        // Por que o CI falhou no commit atual (#239): só leitura.
        Leitura("ci-diagnostico", 2, async (c, t) => Ok(await c.Servicos.GetRequiredService<IDiagnosticoDeCiAppService>()
            .DiagnosticarPullRequestAsync(new(c.Uid, Numero(c.Argumentos[1]), Alias(c.Argumentos[0])), t)))
    ];

    private static Task<RespostaDaSupervisao> PublicarOuPrAsync(ChamadaDaSupervisao c, CancellationToken t) =>
        GitHubAsync(c.Servicos, c.Dono, c.Nome, c.Argumentos[0], Alias(c.Argumentos[1]), Numero(c.Argumentos[2]),
            c.Argumentos[3], t);

    private static async Task<RespostaDaSupervisao> GitHubAsync(IServiceProvider servicos, ProprietarioDaExecucao dono,
        string comando, string codigo, string alias, int issue, string? branch, CancellationToken token)
    {
        var mutacoes = servicos.GetRequiredService<IMutacoesDeCodigoAppService>();
        var roteiro = await servicos.GetRequiredService<IRoteirosAppService>().ObterDoProprietarioAsync(dono, codigo, token);
        if (roteiro is null || roteiro.AliasDoRepositorio != alias)
            return Recusar("Execução não encontrada para o repositório.");

        if (comando == "claim")
        {
            var trabalhos = await servicos.GetRequiredService<IFilaDeTrabalho>().ListarAtivosAsync([roteiro.IdExecucao], token);
            // A chave é a de quem criou o roteiro, que pode ser outra interface ligada ao mesmo dono (#402).
            var criador = new ProprietarioDaExecucao(roteiro.Canal, roteiro.IdDoUsuarioNoCanal);
            if (!trabalhos.Any(t => t.DisponivelEm == DateTimeOffset.MaxValue &&
                t.ChaveDeDeduplicacao.StartsWith(ChaveDoRoteiroComClaim.Prefixo(criador, alias, issue), StringComparison.Ordinal)))
                return Recusar("O roteiro não aguarda claim para esta Issue.");
            return Ok(await mutacoes.SolicitarReivindicacaoAsync(dono, roteiro.IdExecucao, alias, issue, token));
        }

        var aprovacoes = await servicos.GetRequiredService<IAprovacaoDeAcaoRepository>()
            .ListarDaExecucaoAsync(roteiro.IdExecucao, token);
        var issueTexto = issue.ToString(CultureInfo.InvariantCulture);
        if (!aprovacoes.Any(a => a.Acao == CatalogoDeAcoes.ReivindicarIssue.Nome &&
            a.Estado == EstadoDaAprovacaoDeAcao.Executada && a.Alvo == alias &&
            PayloadDaAcao.Parametro(a.Payload, "issue") == issueTexto))
            return Recusar("O roteiro não tem claim executado para esta Issue.");

        var reservas = await servicos.GetRequiredService<IReservaDeWorktreeRepository>()
            .ListarDaExecucaoAsync(roteiro.IdExecucao, token);
        if (!reservas.Any(r => r.Principal && r.Alias == alias && r.Branch == branch))
            return Recusar("A branch informada não é a worktree principal do roteiro.");
        if (!aprovacoes.Any(a => a.Acao == CatalogoDeAcoes.EntregarArtefatoDoRoteiro.Nome &&
            a.Estado == EstadoDaAprovacaoDeAcao.Executada))
            return Recusar("A entrega do artefato precisa estar executada.");
        return Ok(comando == "publicar"
            ? await mutacoes.SolicitarPublicacaoAsync(dono, roteiro.IdExecucao, alias, issue, branch!, token)
            : await mutacoes.SolicitarPullRequestAsync(dono, roteiro.IdExecucao, alias, issue, branch!, null, token));
    }

    private static async Task<RespostaDaSupervisao> DecidirAcaoAsync(IServiceProvider servicos, ProprietarioDaExecucao dono,
        Guid id, string? hash, CancellationToken token)
    {
        var gateway = servicos.GetRequiredService<IAprovacoesDeAcaoAppService>();
        var resultado = hash is null ? await gateway.RecusarAsync(dono, id, null, token)
            : await gateway.AprovarAsync(dono, id, hash, token);
        return new(resultado.Desfecho is DesfechoDaDecisaoDeAcao.Aprovada or DesfechoDaDecisaoDeAcao.Recusada ? 0 : 3,
            ProtocoloDaSupervisao.Dados(resultado));
    }

    private static async Task<RespostaDaSupervisao> ExecutarAcaoAsync(IServiceProvider servicos, ProprietarioDaExecucao dono,
        Guid id, CancellationToken token)
    {
        var resultado = await servicos.GetRequiredService<IConsumidorDeAcoesAprovadas>().ExecutarAsync(dono, id, token);
        return resultado is null ? Recusar("Pedido não encontrado.")
            : resultado.Resultado == ResultadoDaExecucaoDeAcao.SemExecutor ? Recusar("Esta ação ainda não tem executor neste Worker; nada foi feito.")
            : new(resultado.Resultado == ResultadoDaExecucaoDeAcao.Executada ? 0 : 3, ProtocoloDaSupervisao.Dados(resultado));
    }

    private static async Task<RespostaDaSupervisao> CiAsync(IServiceProvider servicos, uint uid, string alias, int pr,
        string sha, CancellationToken token)
    {
        var ci = await servicos.GetRequiredService<IAcompanhamentoDeCiAppService>()
            .ConsultarPullRequestAsync(new(uid, pr, alias), token);
        var confere = string.Equals(ci.PullRequest?.ShaDoHead, sha, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(ci.Check?.Consulta.ShaDoHead, sha, StringComparison.OrdinalIgnoreCase);
        return new(confere && ci.Check is { Estado: EstadoDoCheckDeCi.Sucesso, Completo: true } ? 0 : 3,
            ProtocoloDaSupervisao.Dados(new { ConfereSha = confere, Ci = ci }));
    }
}
