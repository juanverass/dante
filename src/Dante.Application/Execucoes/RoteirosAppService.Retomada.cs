using Dante.Domain.Execucoes;
using Dante.Domain.Grupos;

namespace Dante.Application.Execucoes;

// Recuperação sob autorização prévia (#450, AD-142). Mesma execução, worktree e branch; a contagem vem dos eventos do ledger, então
// o limite vale depois de um reinício.
public sealed partial class RoteirosAppService
{
    private LimitesDeRecuperacao LimitesDaRecuperacao => limitesDeRecuperacao ?? new();

    public async Task<RecuperacaoPossivelDto?> ObterRecuperacaoAsync(Guid idExecucao, CancellationToken cancellationToken = default) =>
        await execucoes.ObterPorIdAsync(idExecucao, cancellationToken) is { } execucao
            ? (await AvaliarRecuperacaoAsync(execucao, cancellationToken))?.Possivel : null;

    public async Task<string?> RecuperarAsync(Guid idExecucao, CancellationToken cancellationToken = default)
    {
        if (await ConferirIntegridadeAsync(idExecucao, cancellationToken) is { } adulterado) return adulterado;
        string? recusa = null;
        await fila.ExecutarEmTransacaoAsync(async token =>
        {
            // Mesma ordem das demais gravações: trabalhos, depois a execução.
            if ((await fila.TravarAtivosDaExecucaoAsync(idExecucao, token)).Count > 0)
            {
                recusa = "a execução tem trabalho em curso";
                return;
            }
            var execucao = await execucoes.ObterParaAtualizarAsync(idExecucao, token) ??
                throw new InvalidOperationException("Execução não registrada no ledger.");
            if (await AvaliarRecuperacaoAsync(execucao, token) is not { } avaliada)
            {
                recusa = "não há recuperação possível neste estado";
                return;
            }
            if (await issuesDaEsteira.ObterDaExecucaoAsync(idExecucao, token) is not { } vinculo ||
                await autorizacoes.ObterPorIdAsync(vinculo.IdAutorizacao, token) is not { } autorizacao ||
                !autorizacao.Cobre(AutorizacaoPrevia.DecidirArtefato, vinculo.Alias, fila.Agora))
            {
                recusa = "nenhuma autorização prévia em vigor cobre a recuperação";
                return;
            }
            var (possivel, etapa, veredito) = avaliada;
            var reserva = (await reservas.ListarDaExecucaoAsync(idExecucao, token)).SingleOrDefault(r => r.Principal);
            recusa = await RecusaDaWorktreeAsync(execucao, reserva, veredito, token);
            if (recusa is not null) return;

            var roteiro = await roteiros.ObterDaExecucaoAsync(idExecucao, token) ??
                throw new InvalidOperationException("O roteiro da execução não está registrado.");
            var agora = fila.Agora;
            var antes = execucao.Estado;
            var causa = execucao.Motivo ?? execucao.Erro;
            EtapaDaExecucao continua;
            if (antes == EstadoDaExecucao.Interrompida)
            {
                // A própria etapa ganha outra tentativa, como na retomada confirmada por uma pessoa.
                continua = etapa;
                continua.Retomar();
                await Transicao(execucao, continua, EstadoDaEtapa.Interrompida, continua.Estado, agora, token);
                execucao.Retomar();
            }
            else if (antes == EstadoDaExecucao.Falhou)
            {
                execucao.ReabrirParaEscrita();
                reserva!.ReabrirParaEscrita();
                await eventos.AdicionarAsync(LiberacaoDeWorktrees.Evento(execucao, reserva,
                    TipoDeEventoDeOrquestracao.WorktreeAguardandoDecisao, agora), token);
                // A que falhou é final; a que continua depende do mesmo que ela.
                var requeridas = (await dependencias.ListarDaExecucaoAsync(idExecucao, token))
                    .Where(d => d.IdEtapa == etapa.Id).Select(d => d.IdEtapaRequerida).ToHashSet();
                continua = await NovaEtapaAsync(execucao, (await etapas.ListarDaExecucaoAsync(idExecucao, token))
                    .Where(e => requeridas.Contains(e.Id)).ToArray(), etapa.Passo!.Value, etapa.Rodada!.Value, roteiro, agora, token);
            }
            else
            {
                execucao.Retomar();
                continua = await NovaEtapaAsync(execucao, etapa, TipoDePassoDoRoteiro.Corrigir, etapa.Rodada!.Value + 1, roteiro, agora,
                    token);
            }
            await Transicao(execucao, null, antes, execucao.Estado, agora, token);
            await fila.EnfileirarAsync(TrabalhoDaFila.AvancarExecucao(execucao, continua, Chave(execucao, continua), agora), token);
            await eventos.AdicionarAsync(EventoDeOrquestracao.DaExecucao(execucao, TipoDoEvento(possivel.Tipo), Json(new()
            {
                ["autorizacaoPrevia"] = autorizacao.Id.ToString("D"),
                ["rodada"] = Numero(continua.Rodada!.Value),
                ["numero"] = Numero(possivel.Numero),
                ["limite"] = Numero(possivel.Limite),
                ["causa"] = causa
            }), agora, continua), token);
            await unidade.SalvarAlteracoesAsync(token);
        }, cancellationToken);
        return recusa;
    }

    // Também a etapa que voltou à fila porque o provider recusou a credencial na sessão anterior (#511, AD-168): a worktree tem o
    // que aquela sessão escreveu.
    public async Task<bool> EscritaRetomadaAsync(Guid idEtapa, CancellationToken cancellationToken = default) =>
        await etapas.ObterPorIdAsync(idEtapa, cancellationToken) is { } etapa &&
        ((await eventos.ConsultarDoTipoAsync([etapa.IdExecucao], TipoDeEventoDeOrquestracao.EscritaRetomada, cancellationToken))
         .Any(e => e.IdEtapa == idEtapa) ||
         (await eventos.ConsultarDoTipoAsync([etapa.IdExecucao], TipoDeEventoDeOrquestracao.CredencialRecusada, cancellationToken))
         .Any(e => e.IdEtapa == idEtapa));

    // O estado diz o que parou; a última etapa, por quê. Pedido de cancelamento do dono encerra o assunto.
    private async Task<(RecuperacaoPossivelDto Possivel, EtapaDaExecucao Etapa, VereditoRegistrado? Veredito)?> AvaliarRecuperacaoAsync(
        Execucao execucao, CancellationToken cancellationToken)
    {
        if (execucao.Tipo != TipoDeExecucao.Roteiro || execucao.Estado is not
                (EstadoDaExecucao.Bloqueada or EstadoDaExecucao.Interrompida or EstadoDaExecucao.Falhou)) return null;
        var limites = LimitesDaRecuperacao;
        if (limites is { RodadasAdicionais: 0, RetomadasDeEscrita: 0 }) return null;
        if ((await eventos.ConsultarDoTipoAsync([execucao.Id], TipoDeEventoDeOrquestracao.CancelamentoSolicitado, cancellationToken))
            .Count > 0) return null;
        var ultima = (await etapas.ListarDaExecucaoAsync(execucao.Id, cancellationToken)).MaxBy(e => e.Numero);
        if (ultima is null) return null;
        if (execucao.Estado == EstadoDaExecucao.Bloqueada)
        {
            // Só o limite de rodadas: revisão concluída que pediu correções. O veredito Bloqueado é do revisor e fica com a pessoa.
            if (ultima is not { Passo: TipoDePassoDoRoteiro.Revisar, Estado: EstadoDaEtapa.Concluida } ||
                await vereditos.ObterDaEtapaAsync(ultima.Id, cancellationToken) is not { Veredito: VereditoDeRevisao.RequerCorrecoes } veredito ||
                await roteiros.ObterDaExecucaoAsync(execucao.Id, cancellationToken) is not { TemCorrecao: true }) return null;
            return await ComContagemAsync(TipoDeRecuperacao.RodadaAdicional, limites.RodadasAdicionais, veredito);
        }
        if (!ultima.Escrita || ultima.Estado != (execucao.Estado == EstadoDaExecucao.Falhou ? EstadoDaEtapa.Falhou : EstadoDaEtapa.Interrompida) ||
            execucao.Estado == EstadoDaExecucao.Falhou && !FalhaDeEscritaRecuperavel(ultima.Erro)) return null;
        return await ComContagemAsync(TipoDeRecuperacao.RetomadaDaEscrita, limites.RetomadasDeEscrita, null);

        async Task<(RecuperacaoPossivelDto, EtapaDaExecucao, VereditoRegistrado?)?> ComContagemAsync(TipoDeRecuperacao tipo, int limite,
            VereditoRegistrado? veredito)
        {
            var feitas = (await eventos.ConsultarDoTipoAsync([execucao.Id], TipoDoEvento(tipo), cancellationToken)).Count;
            return feitas >= limite ? null : (new(tipo, feitas + 1, limite), ultima, veredito);
        }
    }

    // A worktree principal, neste host, no estado em que a parada a deixou. Rodada adicional: com o conteúdo exato que o revisor leu.
    // Falha: com alterações a continuar, sem commit além da base.
    private async Task<string?> RecusaDaWorktreeAsync(Execucao execucao, ReservaDeWorktree? reserva, VereditoRegistrado? veredito,
        CancellationToken cancellationToken)
    {
        // Interrompida antes de reservar: o passo recomeça do zero, e não há nada a conferir.
        if (reserva is null) return execucao.Estado == EstadoDaExecucao.Interrompida ? null : "a execução não tem worktree registrada";
        if (reserva.MaquinaDoWorker != (identidade?.Host ?? Environment.MachineName)) return "a worktree está em outro host";
        var esperada = execucao.Estado switch
        {
            EstadoDaExecucao.Bloqueada => reserva.Estado == EstadoDaReservaDeWorktree.AguardandoDecisao,
            EstadoDaExecucao.Interrompida => reserva.Estado is EstadoDaReservaDeWorktree.Pronta or EstadoDaReservaDeWorktree.AguardandoDecisao,
            _ => reserva.Estado is EstadoDaReservaDeWorktree.Liberada or EstadoDaReservaDeWorktree.Preservada
        };
        if (!esperada) return $"a worktree não está disponível ({reserva.Estado})";
        ArtefatoDaWorktreeDto artefato;
        try
        {
            artefato = await commits.LerArtefatoAsync(WorktreeDaExecucaoDto.De(reserva).Planejada, cancellationToken);
        }
        catch (WorktreeInvalidaException exception)
        {
            return $"a worktree não pôde ser conferida ({exception.Message})";
        }
        if (artefato.Head != reserva.ShaBase) return "a branch da worktree tem commits além da base";
        if (veredito is not null && artefato.Hash != veredito.HashDoArtefato) return "o conteúdo da worktree mudou depois da revisão";
        // Sem alterações, a limpeza remove o diretório: não há o que continuar. A exceção é a escrita que terminou duas vezes sem alterar
        // nada (#496, AD-162): a limpeza preserva a worktree vazia dela, e a retomada pede de novo o trabalho que não veio.
        return execucao.Estado == EstadoDaExecucao.Falhou && artefato.Vazio && !EscritaSemAlteracao(execucao.Erro)
            ? "a worktree não tem alterações a continuar" : null;
    }

    // Fim de sessão conhecido, ou limite real do provider (#494, AD-158): o trabalho na worktree segue válido e a escrita continua
    // depois do reset. A retomada não abre sessão antes dele: a admissão por cota da conta segura o passo na fila. Inclui as
    // execuções que falharam assim antes do reconhecimento, pelo texto gravado na etapa. Texto desconhecido segue sem recuperação.
    // Também a escrita que terminou duas vezes sem alterar a worktree (#496, AD-162): o passo não foi ao revisor, e a retomada pede o
    // trabalho de novo, na mesma worktree e rodada.
    internal static bool FalhaDeEscritaRecuperavel(string? erro) =>
        FimDeSessaoRecuperavel.Parece(erro) || ErroDeLimiteDoProvedor.Parece(erro) || EscritaSemAlteracao(erro);

    // Passo de escrita que terminou duas vezes sem alterar a worktree (#496, AD-162). O texto gravado no erro do passo é a marca: o
    // executor o compõe, e a retomada e a limpeza o reconhecem.
    public const string ErroSemAlteracao = "o implementador terminou duas vezes sem alterar a worktree";

    public static bool EscritaSemAlteracao(string? erro) => erro?.Contains(ErroSemAlteracao, StringComparison.Ordinal) == true;

    private static TipoDeEventoDeOrquestracao TipoDoEvento(TipoDeRecuperacao tipo) => tipo == TipoDeRecuperacao.RodadaAdicional
        ? TipoDeEventoDeOrquestracao.RodadaAdicionalConcedida : TipoDeEventoDeOrquestracao.EscritaRetomada;
}
