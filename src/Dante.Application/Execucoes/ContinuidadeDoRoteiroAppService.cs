using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Dante.Application.Agentes;
using Dante.Application.Grupos;
using Dante.Application.Uso;
using Dante.Domain.Agentes;
using Dante.Domain.Execucoes;
using Dante.Domain.Grupos;

namespace Dante.Application.Execucoes;

public sealed class ContinuidadeDoRoteiroAppService(
    IFilaDeTrabalho fila,
    IExecucaoRepository execucoes,
    IEtapaDaExecucaoRepository etapas,
    IDependenciaDeEtapaRepository dependencias,
    IEventoDeOrquestracaoRepository eventos,
    IReservaDeWorktreeRepository reservas,
    IRoteiroDaExecucaoRepository roteiros,
    IParticipanteDaExecucaoRepository participantes,
    IVersaoDoGrupoRepository versoesDeGrupo,
    IVersaoDoAgenteRepository versoesDeAgente,
    IContinuidadeDaExecucaoRepository continuidades,
    ICheckpointDeContinuidadeRepository checkpoints,
    IUnitOfWorkDaOrquestracao unidade,
    IUsageQuotaReader cotas,
    IGerenciadorDeWorktrees gerenciador) : IContinuidadeDoRoteiroAppService
{
    // O diff só serve para listar os arquivos alterados do checkpoint; o hash cobre o diff inteiro.
    private const int LimiteDoDiffDoCheckpoint = 2_000_000;

    public async Task<AvaliacaoDaContinuidadeDto?> AvaliarAsync(Guid idEtapa, ConfinamentoDeEscrita confinamento,
        string? erroDeLimite, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(confinamento);
        if (await ContextoAsync(idEtapa, cancellationToken) is not { } contexto) return null;
        var (execucao, etapa, politica) = contexto;
        var estado = await continuidades.ObterDaExecucaoAsync(execucao.Id, cancellationToken);
        var agora = fila.Agora;
        var snapshot = await participantes.ListarDaExecucaoAsync(execucao.Id, cancellationToken);
        var leiturasPorDriver = new Dictionary<AgentKind, LeituraDeCota>();
        var candidatos = new List<CandidatoDaContinuidade>();
        foreach (var papel in politica.Implementadores)
        {
            var participante = snapshot.SingleOrDefault(p => p.Papel == papel);
            var versao = participante is null ? null
                : await versoesDeAgente.ObterPorIdAsync(participante.IdVersaoDoAgente, cancellationToken);
            var recusa = Recusa(papel, participante, versao, confinamento);
            LeituraDeCota leitura;
            if (recusa is not null) leitura = LeituraDeCota.Indisponivel("não consultada");
            else if (!leiturasPorDriver.TryGetValue(versao!.Driver, out leitura!))
                leiturasPorDriver[versao.Driver] = leitura = await LerAsync(versao.Driver, politica.LimiarPercentual, cancellationToken);
            candidatos.Add(new CandidatoDaContinuidade(papel, recusa, leitura, estado?.SaturadoAte(papel),
                estado?.SaiuPorCota(papel) ?? false));
        }
        // O papel da etapa em execução é o ativo, mesmo que o estado ainda não o tenha (primeiro passo).
        var papelAtivo = estado?.PapelAtivo ?? (etapa.Estado == EstadoDaEtapa.EmExecucao ? etapa.Papel : null);
        string? papelSaturado = null;
        DateTimeOffset? saturadoAte = null;
        if (erroDeLimite is not null && etapa.Papel is { } papelDaEtapa)
        {
            // Erro real de limite: vale mais que a leitura (cota divergente). Até o reset informado, se a leitura o
            // confirmar; senão, até a reconsulta.
            var indice = candidatos.FindIndex(c => c.Papel == papelDaEtapa);
            var leitura = indice < 0 ? null : candidatos[indice].Leitura;
            saturadoAte = leitura is { Situacao: SituacaoDaCota.Saturada, LiberaEm: { } libera } && libera > agora
                ? libera : agora.AddMinutes(politica.ReconsultaEmMinutos);
            papelSaturado = papelDaEtapa;
            if (indice >= 0)
            {
                var anterior = candidatos[indice].SaturadoAte;
                candidatos[indice] = candidatos[indice] with
                {
                    SaturadoAte = anterior is { } valor && valor > saturadoAte ? valor : saturadoAte
                };
            }
            papelAtivo = papelDaEtapa;
        }
        var decisao = DecisaoDeContinuidade.Decidir(politica, papelAtivo, estado?.Trocas ?? 0, candidatos, agora);
        var leituras = string.Join("; ", candidatos.Select(c => $"{c.Papel}: {c.RecusaDeCapacidade ?? c.Leitura.Motivo}"));
        var mantem = decisao.Tipo == TipoDeDecisaoDeContinuidade.Executar && decisao.Papel == etapa.Papel &&
            erroDeLimite is null;
        var worktree = mantem ? null : await ResumirWorktreeAsync(execucao.Id, cancellationToken);
        return new AvaliacaoDaContinuidadeDto(etapa.Id, etapa.Papel, decisao, leituras, papelSaturado, saturadoAte,
            erroDeLimite is null ? null : "erro real de limite de uso informado pelo provider", worktree);
    }

    public async Task<AplicacaoDaContinuidadeDto> AplicarAsync(PosseDoTrabalho posse, AvaliacaoDaContinuidadeDto avaliacao,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(avaliacao);
        // Com erro real de limite, a causa vem antes da decisão (aviso, estado e consulta).
        var decisao = avaliacao.ErroDeLimite is null ? avaliacao.Decisao
            : avaliacao.Decisao with { Motivo = $"{avaliacao.ErroDeLimite}; {avaliacao.Decisao.Motivo}" };
        if (decisao.Tipo == TipoDeDecisaoDeContinuidade.SemCandidato)
            throw new InvalidOperationException("Sem candidato, o passo falha pela conclusão comum; nada a aplicar.");
        AplicacaoDaContinuidadeDto? aplicada = null;
        await fila.GravarComPosseAsync(posse, async token =>
        {
            var contexto = await ContextoAsync(avaliacao.IdEtapa, token) ??
                throw new InvalidOperationException("A etapa não é um passo de escrita de um roteiro com continuidade.");
            var (execucao, etapa, politica) = contexto;
            if (etapa.Terminal) throw new InvalidOperationException("A etapa já terminou; nada a continuar.");
            var agora = fila.Agora;
            var estado = await continuidades.ObterDaExecucaoAsync(execucao.Id, token);
            if (estado is null)
            {
                estado = new ContinuidadeDaExecucao(execucao, agora);
                await continuidades.AdicionarAsync(estado, token);
            }
            var aguardava = estado.Estado == EstadoDaContinuidade.AguardandoCota;
            if (avaliacao.PapelSaturado is { } saturado && avaliacao.SaturadoAte is { } saturadoAte)
                estado.RegistrarSaturacao(saturado, saturadoAte);
            if (avaliacao.MantemOPasso)
            {
                estado.Aplicar(decisao, agora);
                int? numero = null;
                if (aguardava)
                {
                    numero = await CheckpointAsync(execucao, etapa, etapa, MotivoDoCheckpoint.Retomada, null,
                        decisao.Papel, avaliacao, $"{decisao.Papel} retoma {Nome(etapa)} do estado atual da worktree.", agora, token);
                    await EventoAsync(execucao, etapa, TipoDeEventoDeOrquestracao.ContinuidadeRetomada, agora, token,
                        ("papel", decisao.Papel), ("checkpoint", Texto(numero)));
                }
                await unidade.SalvarAlteracoesAsync(token);
                aplicada = new(decisao.Tipo, decisao.Papel, null, null, decisao.Motivo, numero, estado.Trocas,
                    politica.MaximoDeTrocas, avaliacao.Worktree?.Arquivos.Count ?? 0, etapa.Id, aguardava);
                return;
            }
            var interrompida = etapa.Estado == EstadoDaEtapa.EmExecucao;
            var arquivos = avaliacao.Worktree?.Arquivos.Count ?? 0;
            switch (decisao.Tipo)
            {
                case TipoDeDecisaoDeContinuidade.Executar:
                case TipoDeDecisaoDeContinuidade.Transferir:
                {
                    var papel = decisao.Papel!;
                    var de = decisao.De ?? avaliacao.PapelDaEtapa;
                    Encerrar(etapa, interrompida, $"continua com {papel}", agora);
                    estado.Aplicar(decisao, agora);
                    var nova = await ContinuacaoAsync(execucao, etapa, papel, token, agora);
                    var motivo = avaliacao.ErroDeLimite is not null ? MotivoDoCheckpoint.ErroDeLimite
                        : aguardava ? MotivoDoCheckpoint.Retomada : MotivoDoCheckpoint.CotaNoLimiar;
                    var numero = await CheckpointAsync(execucao, etapa, nova, motivo, de, papel, avaliacao,
                        ProximaAcao(etapa, papel, interrompida), agora, token);
                    var tipo = decisao.Tipo == TipoDeDecisaoDeContinuidade.Transferir
                        ? TipoDeEventoDeOrquestracao.ImplementadorTransferido : TipoDeEventoDeOrquestracao.ContinuidadeRetomada;
                    await EventoAsync(execucao, nova, tipo, agora, token, ("de", de), ("para", papel),
                        ("checkpoint", Texto(numero)), ("trocas", Texto(estado.Trocas)));
                    await fila.EnfileirarAsync(TrabalhoDaFila.AvancarExecucao(execucao, nova, Chave(execucao, nova, agora), agora),
                        token);
                    aplicada = new(decisao.Tipo, papel, de, null, decisao.Motivo, numero, estado.Trocas,
                        politica.MaximoDeTrocas, arquivos, nova.Id, aguardava);
                    break;
                }
                case TipoDeDecisaoDeContinuidade.Aguardar:
                {
                    var ate = decisao.AguardarAte!.Value;
                    // Antes de iniciar, a mesma etapa espera; interrompida pelo limite, uma etapa nova do mesmo passo
                    // (com o mesmo papel; quem assume é decidido na retomada).
                    var continuacao = interrompida ? await ContinuacaoAsync(execucao, etapa, etapa.Papel!, token, agora,
                        encerrar: "aguardando cota") : etapa;
                    estado.Aplicar(decisao, agora);
                    if (execucao.Estado == EstadoDaExecucao.EmExecucao)
                    {
                        execucao.Reprogramar();
                        await TransicaoAsync(execucao, null, EstadoDaExecucao.EmExecucao, execucao.Estado, agora, token);
                    }
                    // A worktree continua da execução (não é limpa nem reutilizada), mas sai da capacidade durante a
                    // pausa: a escrita de outra execução pode usar o slot; a retomada a readquire.
                    foreach (var reserva in (await reservas.ListarDaExecucaoAsync(execucao.Id, token))
                                 .Where(r => r.Estado == EstadoDaReservaDeWorktree.Pronta))
                    {
                        reserva.AguardarDecisao();
                        await eventos.AdicionarAsync(LiberacaoDeWorktrees.Evento(execucao, reserva,
                            TipoDeEventoDeOrquestracao.WorktreeAguardandoDecisao, agora), token);
                    }
                    int? numero = null;
                    if (!aguardava || interrompida)
                    {
                        numero = await CheckpointAsync(execucao, etapa, continuacao,
                            avaliacao.ErroDeLimite is not null ? MotivoDoCheckpoint.ErroDeLimite : MotivoDoCheckpoint.AguardandoCota,
                            decisao.De ?? avaliacao.PapelDaEtapa, null, avaliacao,
                            $"Aguardar cota até {Instante(ate)}; então reconsultar e retomar {Nome(etapa)} da worktree atual.",
                            agora, token);
                        await EventoAsync(execucao, continuacao, TipoDeEventoDeOrquestracao.AguardandoCota, agora, token,
                            ("ate", Instante(ate)), ("checkpoint", Texto(numero)));
                    }
                    await fila.EnfileirarAsync(TrabalhoDaFila.AvancarExecucao(execucao, continuacao,
                        Chave(execucao, continuacao, agora), agora, disponivelEm: ate), token);
                    aplicada = new(decisao.Tipo, null, decisao.De, ate, decisao.Motivo, numero, estado.Trocas,
                        politica.MaximoDeTrocas, arquivos, continuacao.Id, false);
                    break;
                }
                case TipoDeDecisaoDeContinuidade.Bloquear:
                {
                    Encerrar(etapa, interrompida, "trocas de implementador esgotadas", agora);
                    estado.Aplicar(decisao, agora);
                    var numero = await CheckpointAsync(execucao, etapa, null, MotivoDoCheckpoint.LimiteDeTrocas,
                        decisao.De ?? avaliacao.PapelDaEtapa, null, avaliacao,
                        "Decisão humana: a worktree fica preservada até o cancelamento.", agora, token);
                    var antes = execucao.Estado;
                    if (execucao.Estado == EstadoDaExecucao.Pendente) execucao.Iniciar(agora);
                    execucao.Bloquear(decisao.Motivo);
                    await TransicaoAsync(execucao, null, antes, execucao.Estado, agora, token);
                    await EventoAsync(execucao, etapa, TipoDeEventoDeOrquestracao.ContinuidadeBloqueada, agora, token,
                        ("checkpoint", Texto(numero)), ("trocas", Texto(estado.Trocas)));
                    aplicada = new(decisao.Tipo, null, decisao.De, null, decisao.Motivo, numero, estado.Trocas,
                        politica.MaximoDeTrocas, arquivos, null, false);
                    break;
                }
            }
            await unidade.SalvarAlteracoesAsync(token);
        }, avaliacao.MantemOPasso ? null : EstadoDoTrabalho.Concluido, cancellationToken: cancellationToken);
        return aplicada!;
    }

    public async Task<string?> ObservarAsync(PosseDoTrabalho posse, Guid idEtapa, CancellationToken cancellationToken = default)
    {
        if (await ContextoAsync(idEtapa, cancellationToken) is not { } contexto) return null;
        var (execucao, etapa, politica) = contexto;
        if (etapa.Estado != EstadoDaEtapa.EmExecucao || etapa.Papel is not { } papel) return null;
        var estado = await continuidades.ObterDaExecucaoAsync(execucao.Id, cancellationToken);
        if (estado is null || estado.PapelAtivo != papel || estado.TrocaPendente) return null;
        var participante = (await participantes.ListarDaExecucaoAsync(execucao.Id, cancellationToken))
            .SingleOrDefault(p => p.Papel == papel);
        if (participante is null || await versoesDeAgente.ObterPorIdAsync(participante.IdVersaoDoAgente, cancellationToken)
                is not { } versao)
            return null;
        var leitura = await LerAsync(versao.Driver, politica.LimiarPercentual, cancellationToken);
        // Indisponível não marca nada: só uma leitura no limiar marca a troca (o erro real de limite troca de qualquer
        // forma). O turno nunca é interrompido aqui.
        if (leitura.Situacao != SituacaoDaCota.Saturada) return null;
        string? motivo = null;
        await fila.GravarComPosseAsync(posse, async token =>
        {
            var atual = await continuidades.ObterDaExecucaoAsync(execucao.Id, token);
            var execucaoAtual = await execucoes.ObterPorIdAsync(execucao.Id, token);
            var etapaAtual = await etapas.ObterPorIdAsync(idEtapa, token);
            if (atual is null || execucaoAtual is null || etapaAtual is not { Estado: EstadoDaEtapa.EmExecucao } ||
                atual.PapelAtivo != papel || atual.Estado != EstadoDaContinuidade.Ativa)
                return;
            var agora = fila.Agora;
            var ate = leitura.LiberaEm is { } libera && libera > agora ? libera : agora.AddMinutes(politica.ReconsultaEmMinutos);
            var texto = $"{papel} no limiar ({leitura.Motivo}); troca na próxima fronteira";
            if (!atual.MarcarTrocaPendente(papel, ate, texto, agora)) return;
            await EventoAsync(execucaoAtual, etapaAtual, TipoDeEventoDeOrquestracao.TrocaDeImplementadorPendente, agora, token,
                ("papel", papel), ("ate", Instante(ate)));
            await unidade.SalvarAlteracoesAsync(token);
            motivo = texto;
        }, null, cancellationToken: cancellationToken);
        return motivo;
    }

    public async Task<CheckpointDeContinuidadeDto?> ObterCheckpointDaContinuacaoAsync(Guid idEtapa,
        CancellationToken cancellationToken = default)
    {
        var etapa = await etapas.ObterPorIdAsync(idEtapa, cancellationToken);
        if (etapa is null) return null;
        var lista = await checkpoints.ListarDaExecucaoAsync(etapa.IdExecucao, cancellationToken);
        return lista.LastOrDefault(c => c.IdEtapaDeContinuacao == idEtapa) is { } checkpoint
            ? CheckpointDeContinuidadeDto.De(checkpoint) : null;
    }

    // Estado e checkpoints de um roteiro para a consulta; nulo sem política.
    internal static async Task<ContinuidadeDoRoteiroDto?> ConsultarAsync(PoliticaDeContinuidade? politica, Guid idExecucao,
        IContinuidadeDaExecucaoRepository continuidades, ICheckpointDeContinuidadeRepository checkpoints,
        CancellationToken cancellationToken)
    {
        if (politica is null) return null;
        var estado = await continuidades.ObterDaExecucaoAsync(idExecucao, cancellationToken);
        var lista = (await checkpoints.ListarDaExecucaoAsync(idExecucao, cancellationToken))
            .Select(CheckpointDeContinuidadeDto.De).ToArray();
        return new ContinuidadeDoRoteiroDto(politica, estado?.PapelAtivo, estado?.Estado ?? EstadoDaContinuidade.Ativa,
            estado?.TrocaPendente ?? false, estado?.Trocas ?? 0, estado?.AguardandoAte, estado?.Motivo, lista);
    }

    // Passo de escrita de um roteiro com política, na execução ainda aberta; nulo fora disso.
    private async Task<(Execucao, EtapaDaExecucao, PoliticaDeContinuidade)?> ContextoAsync(Guid idEtapa,
        CancellationToken cancellationToken)
    {
        var etapa = await etapas.ObterPorIdAsync(idEtapa, cancellationToken);
        if (etapa is not { Passo: { } passo, Papel: not null } || !new PassoDoRoteiro(passo).Escreve) return null;
        var execucao = await execucoes.ObterPorIdAsync(etapa.IdExecucao, cancellationToken);
        if (execucao is not { Tipo: TipoDeExecucao.Roteiro } || execucao.Terminal) return null;
        var roteiro = await roteiros.ObterDaExecucaoAsync(execucao.Id, cancellationToken);
        if (roteiro is null) return null;
        var versao = await versoesDeGrupo.ObterComParticipantesAsync(roteiro.IdVersaoDoGrupo, cancellationToken);
        // A política vale só da versão íntegra e congelada no roteiro (o executor confere a integridade antes).
        if (versao is null || versao.HashDaConfiguracao != roteiro.HashDaVersaoDoGrupo ||
            versao.Configuracao?.Continuidade is not { } politica)
            return null;
        return (execucao, etapa, politica);
    }

    // O que o destinatário precisa para escrever neste passo, conferido de novo a cada fronteira: participante com
    // escrita no snapshot, versão íntegra e igual à congelada, escrita, capacidade implementar, modo padrão de escrita
    // e confinamento autorizado pelo host para o driver (AD-79). Revisor nunca entra (a política não o aceita).
    private static string? Recusa(string papel, ParticipanteDaExecucao? participante, VersaoDoAgente? versao,
        ConfinamentoDeEscrita confinamento)
    {
        if (participante is null) return $"o papel {papel} não está no snapshot";
        if (!participante.PodeEscrever) return $"o papel {papel} não escreve no grupo";
        if (versao is null || !versao.Integra || versao.HashDaConfiguracao != participante.HashDaConfiguracaoDoAgente)
            return $"a versão de {participante.HandleDoAgente} não confere com a congelada";
        if (!versao.PodeEscrever) return $"{participante.HandleDoAgente} não tem escrita";
        if (!versao.Capacidades.Contains(CapacidadeDoAgente.Implementar))
            return $"{participante.HandleDoAgente} não declara implementar";
        if (versao.PerfilPadrao == AgentPermissionProfile.Plan)
            return $"{participante.HandleDoAgente} não tem modo padrão de escrita";
        return confinamento.Recusa(versao.Driver) is { } recusa ? $"{participante.HandleDoAgente}: {recusa}" : null;
    }

    private async Task<LeituraDeCota> LerAsync(AgentKind driver, int limiar, CancellationToken cancellationToken)
    {
        try
        {
            var relatorio = await cotas.ReadAsync(driver, cancellationToken);
            var janelas = new List<JanelaDeCota>();
            var faltam = new List<string>();
            Janela("sessão", relatorio.Session);
            Janela("semana", relatorio.Weekly);
            foreach (var adicional in relatorio.Additional)
                janelas.Add(new JanelaDeCota(adicional.Label ?? "outra janela", adicional.UsedPercent, adicional.ResetsAt));
            return LeituraDeCota.Avaliar(janelas, faltam, relatorio.QueriedAt, fila.Agora, limiar);

            void Janela(string nome, QuotaMetric metrica)
            {
                if (metrica.Window is { } janela) janelas.Add(new JanelaDeCota(nome, janela.UsedPercent, janela.ResetsAt));
                else faltam.Add(nome);
            }
        }
        catch (UsageQueryException exception)
        {
            return LeituraDeCota.Indisponivel(exception.Failure.ToString());
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return LeituraDeCota.Indisponivel(exception.GetType().Name);
        }
    }

    private async Task<ResumoDaWorktreeDto?> ResumirWorktreeAsync(Guid idExecucao, CancellationToken cancellationToken)
    {
        var principal = (await reservas.ListarDaExecucaoAsync(idExecucao, cancellationToken))
            .FirstOrDefault(r => r.Ativa && r.Principal);
        if (principal is null) return null;
        var dto = WorktreeDaExecucaoDto.De(principal);
        try
        {
            var alteracoes = await gerenciador.ResumirAlteracoesAsync(dto.Planejada, LimiteDoDiffDoCheckpoint, cancellationToken);
            var arquivos = ArquivoDoDiffGit.Matches(alteracoes.Diff).Select(m => m.Groups[1].Value)
                .Concat(alteracoes.NaoRastreados).Distinct(StringComparer.Ordinal).ToArray();
            return new ResumoDaWorktreeDto(principal.Id, principal.Alias, principal.Branch, principal.ShaBase,
                alteracoes.Hash, arquivos);
        }
        catch (WorktreeInvalidaException)
        {
            // Sem leitura confiável da worktree: o checkpoint registra a reserva sem a lista, e a worktree não é tocada.
            return new ResumoDaWorktreeDto(principal.Id, principal.Alias, principal.Branch, principal.ShaBase, null, []);
        }
    }

    private static void Encerrar(EtapaDaExecucao etapa, bool interrompida, string motivo, DateTimeOffset agora)
    {
        if (interrompida) etapa.Falhar($"Interrompida pela continuidade por cota: {motivo}.", null, agora);
        else etapa.Ignorar($"Continuidade por cota: {motivo}.");
    }

    // Etapa do mesmo passo e rodada, com o papel que continua e a versão congelada dele, numerada depois das existentes
    // e com as mesmas dependências da que ela substitui (que já estavam concluídas).
    private async Task<EtapaDaExecucao> ContinuacaoAsync(Execucao execucao, EtapaDaExecucao anterior, string papel,
        CancellationToken cancellationToken, DateTimeOffset agora, string? encerrar = null)
    {
        if (encerrar is not null) Encerrar(anterior, true, encerrar, agora);
        var participante = (await participantes.ListarDaExecucaoAsync(execucao.Id, cancellationToken)).Single(p => p.Papel == papel);
        var versao = await versoesDeAgente.ObterPorIdAsync(participante.IdVersaoDoAgente, cancellationToken) ??
            throw new InvalidOperationException($"Versão do agente {participante.HandleDoAgente} não registrada.");
        var lista = await etapas.ListarDaExecucaoAsync(execucao.Id, cancellationToken);
        var nova = EtapaDaExecucao.DoRoteiro(execucao, lista.Max(e => e.Numero) + 1, anterior.Passo!.Value,
            anterior.Rodada!.Value, agora, papel, participante.IdVersaoDoAgente, versao.Driver, versao.Modelo, versao.Esforco);
        await etapas.AdicionarAsync(nova, cancellationToken);
        var requeridas = (await dependencias.ListarDaExecucaoAsync(execucao.Id, cancellationToken))
            .Where(d => d.IdEtapa == anterior.Id).Select(d => d.IdEtapaRequerida).ToHashSet();
        foreach (var requerida in lista.Where(e => requeridas.Contains(e.Id)))
            await dependencias.AdicionarAsync(new DependenciaDeEtapa(nova, requerida), cancellationToken);
        return nova;
    }

    private async Task<int> CheckpointAsync(Execucao execucao, EtapaDaExecucao etapa, EtapaDaExecucao? continuacao,
        MotivoDoCheckpoint motivo, string? de, string? para, AvaliacaoDaContinuidadeDto avaliacao, string proximaAcao,
        DateTimeOffset agora, CancellationToken cancellationToken)
    {
        var numero = (await checkpoints.ListarDaExecucaoAsync(execucao.Id, cancellationToken)).Count + 1;
        var worktree = avaliacao.Worktree;
        await checkpoints.AdicionarAsync(new CheckpointDeContinuidade(execucao, etapa, continuacao, numero, motivo, de, para,
            worktree?.IdReserva, worktree?.Alias, worktree?.Branch, worktree?.ShaBase, worktree?.Hash,
            worktree?.Arquivos ?? [], avaliacao.Leituras, proximaAcao, agora), cancellationToken);
        return numero;
    }

    private static string ProximaAcao(EtapaDaExecucao etapa, string papel, bool interrompida) =>
        interrompida
            ? $"{papel} continua {Nome(etapa)} a partir das alterações já presentes na worktree, sem recomeçar."
            : $"{papel} executa {Nome(etapa)} na worktree da execução.";

    private Task EventoAsync(Execucao execucao, EtapaDaExecucao? etapa, TipoDeEventoDeOrquestracao tipo, DateTimeOffset agora,
        CancellationToken cancellationToken, params (string Chave, string? Valor)[] dados) =>
        eventos.AdicionarAsync(EventoDeOrquestracao.DaExecucao(execucao, tipo,
            JsonSerializer.Serialize(dados.ToDictionary(d => d.Chave, d => d.Valor)), agora, etapa), cancellationToken);

    private Task TransicaoAsync(Execucao execucao, EtapaDaExecucao? etapa, Enum de, Enum para, DateTimeOffset quando,
        CancellationToken cancellationToken) =>
        Equals(de, para) ? Task.CompletedTask : eventos.AdicionarAsync(EventoDeOrquestracao.DaExecucao(execucao,
            etapa is null ? TipoDeEventoDeOrquestracao.ExecucaoTransitou : TipoDeEventoDeOrquestracao.EtapaTransitou,
            JsonSerializer.Serialize(new Dictionary<string, string?> { ["de"] = de.ToString(), ["para"] = para.ToString() }),
            quando, etapa), cancellationToken);

    // Chave única por etapa e instante: cada espera ou continuação é um trabalho novo (a tentativa não é consumida).
    private static string Chave(Execucao execucao, EtapaDaExecucao etapa, DateTimeOffset agora) =>
        $"roteiro:{execucao.Id:N}:{etapa.Numero}:cota:{agora.UtcTicks.ToString(CultureInfo.InvariantCulture)}";

    private static string Nome(EtapaDaExecucao etapa) =>
        $"{(etapa.Passo == TipoDePassoDoRoteiro.Corrigir ? "corrigir" : "implementar")} (rodada {etapa.Rodada})";

    private static string Instante(DateTimeOffset instante) =>
        instante.UtcDateTime.ToString("yyyy-MM-dd HH:mm 'UTC'", CultureInfo.InvariantCulture);

    private static string? Texto(int? valor) => valor?.ToString(CultureInfo.InvariantCulture);

    private static readonly Regex ArquivoDoDiffGit = new(@"^diff --git a/.+ b/(.+)$",
        RegexOptions.Multiline | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(5));
}
