using System.Text.Json;
using Dante.Application.Comum;
using Dante.Domain.Execucoes;
using Dante.Domain.Grupos;

namespace Dante.Application.Execucoes;

// Revisão sem veredito (#369, AD-95): o diagnóstico gravado com a falha e a decisão do dono de refazer só a revisão.
public sealed partial class RoteirosAppService
{
    // Texto exato da falha que pode ser refeita. Também reconhece as anteriores ao diagnóstico: não mude sem tratar essas.
    public const string ErroSemVeredito = "O revisor terminou sem registrar o veredito pela ferramenta; nada é aprovado.";
    public const int MaximoDeRevisoesRefeitas = 2;

    // Numa gravação própria, logo antes da falha: se o Worker cair entre as duas, sobra um evento a mais, nunca uma falha
    // sem explicação. A elegibilidade para refazer vem da etapa, não deste evento.
    private Task GravarDiagnosticoAsync(PosseDoTrabalho posse, Guid idEtapa, DiagnosticoDaRevisaoDto diagnostico,
        CancellationToken cancellationToken) =>
        fila.GravarComPosseAsync(posse, async token =>
        {
            var etapa = await etapas.ObterPorIdAsync(idEtapa, token) ??
                throw new InvalidOperationException("Etapa não registrada no ledger.");
            var execucao = await execucoes.ObterPorIdAsync(etapa.IdExecucao, token) ??
                throw new InvalidOperationException("Execução não registrada no ledger.");
            if (etapa.Passo != TipoDePassoDoRoteiro.Revisar || !HashValido(diagnostico.HashDoArtefato))
                throw new InvalidOperationException("Só uma revisão tem diagnóstico de veredito ausente.");
            await eventos.AdicionarAsync(EventoDeOrquestracao.DaExecucao(execucao, TipoDeEventoDeOrquestracao.RevisaoSemVeredito,
                Json(new()
                {
                    ["artefato"] = diagnostico.HashDoArtefato,
                    ["rodada"] = Numero(diagnostico.Rodada),
                    ["causa"] = diagnostico.Causa.ToString(),
                    ["turnos"] = Numero(diagnostico.Turnos),
                    ["consultasDeEstado"] = Numero(diagnostico.ConsultasDeEstado),
                    ["entregasTentadas"] = Numero(diagnostico.EntregasTentadas),
                    ["entregasRecusadas"] = Numero(diagnostico.EntregasRecusadas),
                    ["comandos"] = Numero(diagnostico.Comandos),
                    ["outrasFerramentas"] = Numero(diagnostico.OutrasFerramentas),
                    ["aprovacoesNegadas"] = Numero(diagnostico.AprovacoesNegadas),
                    ["caracteresDaUltimaMensagem"] = Numero(diagnostico.CaracteresDaUltimaMensagem)
                }), fila.Agora, etapa), token);
            await unidade.SalvarAlteracoesAsync(token);
        }, null, cancellationToken: cancellationToken);

    public async Task<ResultadoDaDecisaoDto> RefazerRevisaoAsync(ProprietarioDaExecucao proprietario, string codigo,
        string hashDoArtefato, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(proprietario);
        var autorizado = hashDoArtefato?.Trim().ToLowerInvariant();
        if (!HashValido(autorizado)) throw new ArgumentException("Informe o hash completo do artefato (64 hexadecimais).");
        var encontrada = await LocalizarAsync(proprietario, codigo, cancellationToken);
        if (encontrada is null) return new(ResultadoDaDecisao.NaoEncontrada);
        if (await ConferirIntegridadeAsync(encontrada.Id, cancellationToken) is { } recusa)
            throw new InvalidOperationException(recusa);
        ResultadoDaDecisaoDto? resultado = null;
        try
        {
            await fila.ExecutarEmTransacaoAsync(async token =>
            {
                // Mesma ordem das demais gravações: trabalhos, depois a execução. Com ela travada, a contagem das revisões
                // refeitas e o estado não mudam até o commit.
                var ativos = await fila.TravarAtivosDaExecucaoAsync(encontrada.Id, token);
                var execucao = await execucoes.ObterParaAtualizarAsync(encontrada.Id, token) ??
                    throw new InvalidOperationException("Execução não registrada no ledger.");
                var refeitas = await eventos.ConsultarDoTipoAsync([execucao.Id], TipoDeEventoDeOrquestracao.RevisaoReaberta, token);
                var todas = await etapas.ListarDaExecucaoAsync(execucao.Id, token);
                var ultima = todas.MaxBy(e => e.Numero);
                if (refeitas.Count > 0 && refeitas[^1] is var vigente && vigente.IdEtapa == ultima?.Id && !ultima!.Terminal)
                {
                    // Pedido repetido enquanto a revisão dele não terminou: o mesmo resultado, sem gravar nada.
                    resultado = Dado(vigente, "artefato") == autorizado
                        ? new(ResultadoDaDecisao.RevisaoAgendada, execucao.Codigo, ultima.Rodada, autorizado)
                        : throw new InvalidOperationException("Já há uma revisão refeita em curso, de outro artefato.");
                    return;
                }
                if (ativos.Count > 0 || execucao.Estado != EstadoDaExecucao.Falhou || execucao.Erro != ErroSemVeredito ||
                    ultima is not { Passo: TipoDePassoDoRoteiro.Revisar, Estado: EstadoDaEtapa.Falhou, Rodada: { } rodada } ||
                    ultima.Erro != ErroSemVeredito || await vereditos.ObterDaEtapaAsync(ultima.Id, token) is not null)
                    throw new InvalidOperationException($"{execucao.Codigo} não falhou numa revisão sem veredito; nada foi refeito.");
                if (refeitas.Count >= MaximoDeRevisoesRefeitas)
                    throw new InvalidOperationException($"{execucao.Codigo} já teve {MaximoDeRevisoesRefeitas} revisões refeitas; " +
                        "a falha é definitiva.");
                var diagnostico = (await eventos.ConsultarDoTipoAsync([execucao.Id], TipoDeEventoDeOrquestracao.RevisaoSemVeredito,
                    token)).LastOrDefault(e => e.IdEtapa == ultima.Id);
                var revisado = Dado(diagnostico, "artefato");
                if (revisado is not null && revisado != autorizado)
                    throw new InvalidOperationException($"O hash informado não é o do artefato revisado ({revisado[..12]}); nada foi refeito.");
                var reserva = (await reservas.ListarDaExecucaoAsync(execucao.Id, token)).SingleOrDefault(r => r.Principal) ??
                    throw new InvalidOperationException($"{execucao.Codigo} não tem worktree registrada.");
                if (reserva.Estado is not (EstadoDaReservaDeWorktree.Liberada or EstadoDaReservaDeWorktree.Preservada))
                    throw new InvalidOperationException($"A worktree de {execucao.Codigo} não está disponível ({reserva.Estado}).");
                if (reserva.MaquinaDoWorker != (identidade?.Host ?? Environment.MachineName))
                    throw new InvalidOperationException($"A worktree de {execucao.Codigo} está em outro host.");
                var worktree = WorktreeDaExecucaoDto.De(reserva).Planejada;
                await ConferirAutorizadoAsync(worktree, autorizado!, token);

                var roteiro = await roteiros.ObterDaExecucaoAsync(execucao.Id, token) ??
                    throw new InvalidOperationException("O roteiro da execução não está registrado.");
                // A etapa nova depende do passo que produziu o artefato, não da revisão que falhou.
                var origem = todas.Where(e => e.Numero < ultima.Numero && e.Estado == EstadoDaEtapa.Concluida &&
                        e.Passo is TipoDePassoDoRoteiro.Implementar or TipoDePassoDoRoteiro.Corrigir).MaxBy(e => e.Numero) ??
                    throw new InvalidOperationException("Nenhum passo de escrita concluído produziu este artefato.");
                var agora = fila.Agora;
                var antes = execucao.Estado;
                execucao.ReabrirParaRevisao();
                await Transicao(execucao, null, antes, execucao.Estado, agora, token);
                reserva.ReabrirParaRevisao();
                await eventos.AdicionarAsync(LiberacaoDeWorktrees.Evento(execucao, reserva,
                    TipoDeEventoDeOrquestracao.WorktreeAguardandoDecisao, agora), token);
                var nova = await NovaEtapaAsync(execucao, origem, TipoDePassoDoRoteiro.Revisar, rodada, roteiro, agora, token);
                await fila.EnfileirarAsync(TrabalhoDaFila.AvancarExecucao(execucao, nova, Chave(execucao, nova), agora), token);
                await eventos.AdicionarAsync(EventoDeOrquestracao.DaExecucao(execucao, TipoDeEventoDeOrquestracao.RevisaoReaberta,
                    Json(new()
                    {
                        ["autor"] = proprietario.Autor,
                        ["artefato"] = autorizado,
                        ["rodada"] = Numero(rodada),
                        ["tentativa"] = Numero(refeitas.Count + 1),
                        ["limite"] = Numero(MaximoDeRevisoesRefeitas),
                        ["etapaFalha"] = Numero(ultima.Numero),
                        // Falha anterior ao diagnóstico: o hash que o revisor recebeu não foi gravado. O dono autoriza o
                        // conteúdo atual; nada é afirmado sobre o que havia antes.
                        ["hashOriginal"] = revisado is null ? "nao_registrado" : "confere"
                    }), agora, nova), token);
                await unidade.SalvarAlteracoesAsync(token);
                // Ainda sem commit: se o conteúdo mudou desde a primeira conferência, tudo é desfeito.
                await ConferirAutorizadoAsync(worktree, autorizado!, token);
                resultado = new(ResultadoDaDecisao.RevisaoAgendada, execucao.Codigo, rodada, autorizado);
            }, cancellationToken);
        }
        catch (ConflitoDeConcorrenciaException)
        {
            throw new InvalidOperationException("A worktree ou a execução mudou ao mesmo tempo (limpeza ou outro pedido); " +
                "nada foi refeito. Consulte o estado e peça de novo.");
        }
        return resultado!;
    }

    public async Task<string?> RecusaDaRevisaoRefeitaAsync(Guid idEtapa, string hashAtual,
        CancellationToken cancellationToken = default)
    {
        var etapa = await etapas.ObterPorIdAsync(idEtapa, cancellationToken) ??
            throw new InvalidOperationException("Etapa não registrada no ledger.");
        // A troca de revisor (#518, AD-173) abre outra etapa no lugar da autorizada: o conteúdo autorizado continua sendo o dela.
        var autorizada = idEtapa;
        var trocas = await eventos.ConsultarDoTipoAsync([etapa.IdExecucao], TipoDeEventoDeOrquestracao.RevisorTrocado, cancellationToken);
        for (var i = 0; i < trocas.Count && trocas.SingleOrDefault(e => e.IdEtapa == autorizada) is { } troca; i++)
            autorizada = Guid.Parse(Dado(troca, ContinuidadeDoRoteiroAppService.EtapaSubstituida)!);
        var evento = (await eventos.ConsultarDoTipoAsync([etapa.IdExecucao], TipoDeEventoDeOrquestracao.RevisaoReaberta,
            cancellationToken)).SingleOrDefault(e => e.IdEtapa == autorizada);
        if (evento is null) return null;
        var autorizado = Dado(evento, "artefato");
        if (!HashValido(autorizado) || autorizado != hashAtual)
            return "o conteúdo da worktree não é mais o autorizado para refazer a revisão.";
        try
        {
            await ConferirAutorizadoAsync(await WorktreeDoArtefatoAsync(etapa.IdExecucao, cancellationToken), autorizado!,
                cancellationToken);
            return null;
        }
        catch (InvalidOperationException exception)
        {
            return exception.Message;
        }
    }

    // A worktree registrada, na branch da execução, com o HEAD na base e o conteúdo com o hash autorizado, pelo mesmo
    // leitor da entrega (que não executa filtro de conteúdo).
    private async Task ConferirAutorizadoAsync(WorktreePlanejada worktree, string autorizado, CancellationToken cancellationToken)
    {
        ArtefatoDaWorktreeDto artefato;
        try
        {
            artefato = await commits.LerArtefatoAsync(worktree, cancellationToken);
        }
        catch (WorktreeInvalidaException exception)
        {
            throw new InvalidOperationException($"A worktree não pôde ser conferida ({exception.Message}); nada foi refeito.");
        }
        if (artefato.Head != worktree.ShaBase)
            throw new InvalidOperationException("A branch da worktree tem commits além da base; nada foi refeito.");
        if (artefato.Vazio) throw new InvalidOperationException("A worktree não tem alterações; nada foi refeito.");
        if (artefato.Hash != autorizado)
            throw new InvalidOperationException($"O conteúdo atual da worktree tem hash {artefato.Hash[..12]}, não o informado; " +
                "nada foi refeito.");
    }

    private static string? Dado(EventoDeOrquestracao? evento, string nome)
    {
        if (evento?.Dados is null) return null;
        using var documento = JsonDocument.Parse(evento.Dados);
        return documento.RootElement.TryGetProperty(nome, out var valor) && valor.ValueKind == JsonValueKind.String
            ? valor.GetString() : null;
    }
}
