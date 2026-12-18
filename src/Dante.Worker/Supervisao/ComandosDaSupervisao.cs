using System.Globalization;
using System.Text;
using System.Text.Json;
using Dante.Application.Agentes;
using Dante.Application.Contextos;
using Dante.Application.Esteira;
using Dante.Application.Execucoes;
using Dante.Application.Grupos;
using Dante.Application.IntegracaoDeCi;
using Dante.Application.IntegracaoDeCodigo;
using Dante.Application.SegurancaDoBrain;
using Dante.Application.Supervisao;
using Dante.Domain.Agentes;
using Dante.Domain.Execucoes;
using Dante.Worker.Execucoes;
using Dante.Worker.Jobs;

namespace Dante.Worker.Supervisao;

internal sealed class ComandosDaSupervisao(
    IServiceScopeFactory escopos,
    ExecutorDeRoteirosDaFila executor,
    JobRegistry jobs,
    SinalDaFila sinal,
    IdentidadesDoHost? identidades = null)
{
    internal const string Canal = "cli-local";

    internal async Task<RespostaDaSupervisao> AtenderAsync(uint uid, PedidoDaSupervisao pedido, CancellationToken token)
    {
        if (pedido.Versao != ProtocoloDaSupervisao.Versao || pedido.Argumentos is not { Length: >= 1 and <= 8 } args ||
            args.Any(valor => string.IsNullOrWhiteSpace(valor) || valor.Contains('\0')))
            return Recusar("Comando local inválido.", 2);

        // Ponto único da identidade (#402, AD-106): o UID veio do kernel (SO_PEERCRED) e já foi conferido pelo socket;
        // aqui vira o dono canônico, com as identidades de outras interfaces ligadas a ele pela configuração do host.
        var dono = (identidades ?? IdentidadesDoHost.Nenhuma).Resolver(Canal, uid);
        await using var escopo = escopos.CreateAsyncScope();
        var servicos = escopo.ServiceProvider;
        var cauda = args[1..];
        return args[0] switch
        {
            "plano" when cauda is [var repo, var grupo, var issue] =>
                await PlanoAsync(servicos, Alias(repo), grupo, Numero(issue), token),
            "preparar" when cauda is [var repo, var grupo, var issue, var id, var hash, var objetivo] =>
                await PrepararAsync(servicos, dono, Alias(repo), grupo, Numero(issue), Id(id), Hash(hash), objetivo, token),
            "iniciar" when cauda is [var codigo, var id] =>
                await IniciarAsync(servicos, dono, codigo, Id(id), token),
            "execucoes" when cauda is [] =>
                Ok(await servicos.GetRequiredService<IAcompanhamentoDeExecucoesAppService>().ListarAsync(dono, false, token)),
            "estado" when cauda is [var codigo] =>
                await EstadoAsync(servicos, dono, codigo, token),
            "cancelar" when cauda is [var codigo] =>
                Ok(await servicos.GetRequiredService<IControleDeExecucoesAppService>()
                    .SolicitarCancelamentoAsync(dono, codigo, null, token)),
            "artefato-aprovar" when cauda is [var codigo, var hash] =>
                await DecidirAsync(servicos, dono, codigo, new(TipoDeDecisaoHumana.Aprovar, Hash(hash)), token),
            "artefato-corrigir" when cauda is [var codigo, var hash, var instrucao] =>
                await DecidirAsync(servicos, dono, codigo, new(TipoDeDecisaoHumana.Corrigir, Hash(hash), instrucao), token),
            "artefato-recusar" when cauda is [var codigo] =>
                await DecidirAsync(servicos, dono, codigo, new(TipoDeDecisaoHumana.Recusar), token),
            "artefato-revisar" when cauda is [var codigo] =>
                Decisao(await servicos.GetRequiredService<IRoteirosAppService>().RevisarNovamenteAsync(dono, codigo, token)),
            "revisao-refazer" when cauda is [var codigo, var hash] =>
                await RefazerRevisaoAsync(servicos, dono, codigo, hash, token),
            "entrega" when cauda is [var codigo] =>
                await EntregaAsync(servicos, dono, codigo, token),
            "claim" when cauda is [var codigo, var repo, var issue] =>
                await GitHubAsync(servicos, dono, args[0], codigo, Alias(repo), Numero(issue), null, token),
            "publicar" or "pr" when cauda is [var codigo, var repo, var issue, var branch] =>
                await GitHubAsync(servicos, dono, args[0], codigo, Alias(repo), Numero(issue), branch, token),
            "acoes" when cauda is [] =>
                Ok(await servicos.GetRequiredService<IAprovacoesDeAcaoAppService>().ListarRecentesAsync(dono, 20, token)),
            "acao" when cauda is [var id] =>
                (await servicos.GetRequiredService<IAprovacoesDeAcaoAppService>().ObterAsync(dono, Id(id), token)) is { } acao
                    ? Ok(acao) : Recusar("Pedido não encontrado."),
            "aprovar" when cauda is [var id, var hash] =>
                await DecidirAcaoAsync(servicos, dono, Id(id), Hash(hash), token),
            "recusar" when cauda is [var id] =>
                await DecidirAcaoAsync(servicos, dono, Id(id), null, token),
            "executar" when cauda is [var id] =>
                await ExecutarAcaoAsync(servicos, dono, Id(id), token),
            "autorizacoes" when cauda is [] => Ok(await Autorizacoes(servicos).ListarAsync(dono, token)),
            "autorizacao-propor" when cauda is [var repo, var grupos, var paralelismo, var maximo, var dias, var acoes, .. var issues] &&
                issues.Length <= 1 => Ok(await Autorizacoes(servicos).ProporAsync(dono, new(Alias(repo), Lista(grupos),
                    acoes == "todas" ? AutorizacaoPrevia.AcoesAutorizaveis : Lista(acoes), Numero(paralelismo), Numero(maximo),
                    TimeSpan.FromDays(Numero(dias)), issues is [var lista] ? Lista(lista).Select(Numero).ToArray() : null), token)),
            "autorizacao-confirmar" when cauda is [var id, var hash] =>
                Autorizacao(await Autorizacoes(servicos).ConfirmarAsync(dono, Id(id), Hash(hash), token)),
            "autorizacao-pausar" when cauda is [var id] =>
                Autorizacao(await Autorizacoes(servicos).PausarAsync(dono, Id(id), null, token)),
            "autorizacao-retomar" when cauda is [var id] =>
                Autorizacao(await Autorizacoes(servicos).RetomarAsync(dono, Id(id), token)),
            "autorizacao-revogar" when cauda is [var id] =>
                Autorizacao(await Autorizacoes(servicos).RevogarAsync(dono, Id(id), null, token)),
            "esteira" when cauda is [] => Ok(new
            {
                Habilitada = servicos.GetService<OpcoesDaEsteira>()?.Habilitada ?? false,
                Projetos = servicos.GetService<EsteiraContinua>()?.Selecoes ?? [],
                Contas = servicos.GetService<ControleDeContas>()?.Situacao() ?? [],
                Autorizacoes = (await Autorizacoes(servicos).ListarAsync(dono, token)).Where(a => a.Estado is
                    EstadoDaAutorizacaoPrevia.Ativa or EstadoDaAutorizacaoPrevia.Pausada).ToArray()
            }),
            "esteira-retomar" when cauda is [var codigo] =>
                await servicos.GetRequiredService<IEsteiraAppService>().RetomarAsync(dono, codigo, token) is { } retomada
                    ? Ok(retomada) : Recusar("Issue da esteira não encontrada."),
            "projetos" when cauda is [] => Ok(Projetos(servicos)),
            "grupos" when cauda is [] => Ok((await servicos.GetRequiredService<ICadastroDeGruposAppService>().ListarAsync(false, token))
                .Select(GrupoExibido)),
            "grupo-criar" when cauda is [var json] => Ok(GrupoExibido(await servicos.GetRequiredService<ICadastroDeGruposAppService>()
                .CriarAsync(Cadastro(() => CadastroEmJson.Grupo(Encoding.UTF8.GetBytes(json), dono.IdDoUsuario)), token))),
            "grupo-ativar" when cauda is [var nome, var versao, var hash] => Ok(GrupoExibido(await servicos
                .GetRequiredService<ICadastroDeGruposAppService>().AtivarAsync(nome, Numero(versao), Hash(hash), dono.IdDoUsuario, token))),
            "grupo-desativar" when cauda is [var nome] =>
                Ok(GrupoExibido(await servicos.GetRequiredService<ICadastroDeGruposAppService>().DesativarAsync(nome, token))),
            "grupo-reativar" when cauda is [var nome] =>
                Ok(GrupoExibido(await servicos.GetRequiredService<ICadastroDeGruposAppService>().ReativarAsync(nome, token))),
            "agentes" when cauda is [] => Ok((await servicos.GetRequiredService<ICadastroDeAgentesAppService>().ListarAsync(false, token))
                .Where(a => !a.Embutido).Select(AgenteExibido)),
            "agente-criar" when cauda is [var json] => Ok(AgenteExibido(await servicos.GetRequiredService<ICadastroDeAgentesAppService>()
                .CriarAsync(Cadastro(() => CadastroEmJson.Agente(Encoding.UTF8.GetBytes(json), dono.IdDoUsuario)), token))),
            "agente-desativar" when cauda is [var handle] =>
                Ok(AgenteExibido(await servicos.GetRequiredService<ICadastroDeAgentesAppService>().DesativarAsync(handle, token))),
            "agente-reativar" when cauda is [var handle] =>
                Ok(AgenteExibido(await servicos.GetRequiredService<ICadastroDeAgentesAppService>().ReativarAsync(handle, token))),
            "ci" when cauda is [var repo, var pr, var sha] =>
                await CiAsync(servicos, uid, Alias(repo), Numero(pr), Hash(sha, completo: true), token),
            _ => Recusar("Comando ou argumentos inválidos. Consulte dante supervisionar --help.", 2)
        };
    }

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

    // Só o que identifica e descreve o cadastro: instruções de agente e caminhos do host não saem daqui.
    private static object AgenteExibido(AgenteDto a) => new
    {
        a.Handle, a.Nome, a.Estado, Versao = a.NumeroDaVersaoAtual, a.VersaoAtual?.HashDaConfiguracao, a.VersaoAtual?.Configuracao.Driver,
        a.VersaoAtual?.Configuracao.Modelo, a.VersaoAtual?.Configuracao.PodeEscrever, a.VersaoAtual?.Configuracao.Capacidades
    };

    private static object GrupoExibido(GrupoDeAgentesDto g) => new
    {
        g.Nome, g.Descricao, g.Estado, VersaoAtual = g.NumeroDaVersaoAtual, VersaoAtiva = g.NumeroDaVersaoAtiva,
        g.VersaoAtual?.HashDaConfiguracao,
        Participantes = g.VersaoAtual?.Participantes.Select(p => new { p.Papel, p.Handle, p.PodeEscrever }),
        Repositorios = g.VersaoAtual?.Configuracao?.Politica.RepositoriosPermitidos
    };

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

    private static T Cadastro<T>(Func<T> leitura)
    {
        try { return leitura(); }
        catch (InvalidDataException) { throw new ArgumentException("Cadastro vazio: esperado um objeto JSON."); }
        catch (JsonException falha)
        {
            // O caminho JSON, nunca o valor lido.
            throw new ArgumentException(falha.Path is { Length: > 1 } caminho ? $"Cadastro inválido em {caminho}." : "Cadastro em JSON inválido.");
        }
    }

    private static IAutorizacoesPreviasAppService Autorizacoes(IServiceProvider servicos) =>
        servicos.GetRequiredService<IAutorizacoesPreviasAppService>();

    private static RespostaDaSupervisao Autorizacao(AutorizacaoPreviaDto? autorizacao) =>
        autorizacao is null ? Recusar("Autorização não encontrada.") : Ok(autorizacao);

    private static string[] Lista(string texto) =>
        texto.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    private static string Alias(string texto) => texto.Length is >= 2 and <= 65 && texto[0] == '@' &&
        texto[1..].All(c => char.IsAsciiLetterOrDigit(c) || c == '_') ? texto.ToLowerInvariant()
        : throw new ArgumentException("Informe o repositório como @alias.");

    private static int Numero(string texto) => int.TryParse(texto, NumberStyles.None, CultureInfo.InvariantCulture,
        out var numero) && numero > 0 ? numero : throw new ArgumentException("Número de Issue ou PR inválido.");

    private static Guid Id(string texto) => Guid.TryParseExact(texto, "D", out var id) && id != Guid.Empty
        ? id : throw new ArgumentException("Informe o UUID completo.");

    private static string Hash(string texto, bool completo = false) =>
        (completo ? texto.Length == 40 : texto.Length is >= 12 and <= 64) && texto.All(char.IsAsciiHexDigit)
            ? texto : throw new ArgumentException("Hash inválido.");

    private static RespostaDaSupervisao Ok<T>(T dados) => new(0, ProtocoloDaSupervisao.Dados(dados));
    private static RespostaDaSupervisao Recusar(string erro, int codigo = 3) => new(codigo, Erro: erro);
}
