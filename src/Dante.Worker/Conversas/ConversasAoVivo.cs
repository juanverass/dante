using System.Collections.Concurrent;
using Dante.Application.Agentes;
using Dante.Application.Contextos;
using Dante.Application.Conversas;
using Dante.Application.Execucoes;
using Dante.Domain.Agentes;
using Dante.Worker.Execucoes;
using Dante.Worker.Jobs;
using Dante.Worker.Sessions;

namespace Dante.Worker.Conversas;

// Resposta a uma mensagem da conversa: o texto gravado do agente, ou a recusa exibível. JaRespondida: a mesma chave já
// tinha resposta, devolvida sem novo turno.
public sealed record RespostaDaConversa(string? Texto, string? Recusa, bool JaRespondida = false)
{
    public bool Respondida => Texto is not null;
}

// Runtime das conversas individuais persistentes (#415, AD-122). O histórico está no banco; a sessão é descartável, como
// toda sessão do SessionRegistry (AD-20). Cada mensagem do dono é gravada antes do turno e respondida pela sessão viva da
// conversa; sem ela (primeira mensagem, sessão que acabou, turno que falhou ou Worker reiniciado), abre outra, reservada, com
// o resumo das mensagens recentes desta conversa. Cada conversa tem uma sessão própria e um turno por vez; o turno ocupa uma
// vaga da conta do agente (AD-96) até terminar. A resposta só é gravada inteira, no fim do turno; um turno que falha não grava
// nada e a sessão é encerrada. Falta de vaga, de sandbox ou de agente utilizável recusa a mensagem, sem alternativa: a
// mensagem do dono fica gravada, e reenviá-la com a mesma chave responde uma vez. O texto não vai ao ledger: o espelho da
// sessão projeta só metadados (AD-66), e a sessão não recebe o Brain.
public sealed class ConversasAoVivo(
    IServiceScopeFactory escopos,
    ControleDeContas contas,
    ILogger<ConversasAoVivo> logger,
    Func<SessionRegistry> registroDeSessoes)
{
    public const string TurnoEmAndamento =
        "Esta conversa ainda está respondendo a mensagem anterior; aguarde o fim do turno e envie de novo.";

    private readonly ConcurrentDictionary<Guid, SemaphoreSlim> turnos = new();
    private readonly ConcurrentDictionary<Guid, SessaoDaConversa> vivas = new();

    // Sessões vivas, para diagnóstico e testes: nunca o conteúdo.
    public int SessoesVivas => vivas.Count;

    public async Task<RespostaDaConversa> EnviarAsync(ProprietarioDaExecucao dono, Guid idConversa, string texto,
        string chave, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(dono);
        ArgumentNullException.ThrowIfNull(texto);
        // O Claude executaria a mensagem iniciada por "/" como comando da própria CLI (AD-32): recusada antes de gravar.
        if (AgentInput.StartsWithCommand(texto)) return Recusada(AgentInput.CommandRefusal(AgentKind.Claude));
        var turno = turnos.GetOrAdd(idConversa, _ => new SemaphoreSlim(1, 1));
        if (!await turno.WaitAsync(0, cancellationToken)) return Recusada(TurnoEmAndamento);
        try
        {
            MensagemRecebidaDto recebida;
            try
            {
                await using var escopo = escopos.CreateAsyncScope();
                recebida = await escopo.ServiceProvider.GetRequiredService<IConversasAppService>()
                    .ReceberAsync(dono, idConversa, texto, chave, cancellationToken);
            }
            catch (Exception exception) when (exception is ArgumentException or InvalidOperationException)
            {
                return Recusada(exception.Message);
            }
            if (recebida.Resposta is { } respondida) return new RespostaDaConversa(respondida.Texto, null, JaRespondida: true);
            // O turno manda o texto gravado, que um reenvio com a mesma chave recupera mesmo se o recebido agora for outro:
            // ele também é conferido antes de chegar à sessão.
            if (RegrasDaConversa.RecusaDaMensagemDoDono(recebida.Mensagem.Texto) is { } recusa) return Recusada(recusa);
            if (AgentInput.StartsWithCommand(recebida.Mensagem.Texto))
                return Recusada(AgentInput.CommandRefusal(AgentKind.Claude));
            // Mensagem nova, ou a mesma chave ainda sem resposta (turno anterior que falhou, Worker derrubado): responde uma vez.
            return await ResponderAsync(dono, idConversa, recebida.Mensagem, cancellationToken);
        }
        finally
        {
            turno.Release();
        }
    }

    public async Task<string?> EncerrarAsync(ProprietarioDaExecucao dono, Guid idConversa,
        CancellationToken cancellationToken = default) =>
        await SemTurnoAsync(dono, idConversa, (conversas, token) => conversas.EncerrarAsync(dono, idConversa, token),
            cancellationToken);

    // Apaga a conversa e o texto; a sessão viva dela é encerrada antes.
    public async Task<string?> ExcluirAsync(ProprietarioDaExecucao dono, Guid idConversa,
        CancellationToken cancellationToken = default) =>
        await SemTurnoAsync(dono, idConversa, (conversas, token) => conversas.ExcluirAsync(dono, idConversa, token),
            cancellationToken);

    private async Task<string?> SemTurnoAsync(ProprietarioDaExecucao dono, Guid idConversa,
        Func<IConversasAppService, CancellationToken, Task> operacao, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(dono);
        var turno = turnos.GetOrAdd(idConversa, _ => new SemaphoreSlim(1, 1));
        if (!await turno.WaitAsync(0, cancellationToken)) return TurnoEmAndamento;
        try
        {
            await using var escopo = escopos.CreateAsyncScope();
            var conversas = escopo.ServiceProvider.GetRequiredService<IConversasAppService>();
            // Confere o dono antes de tocar na sessão viva: a conversa de outro dono é inexistente.
            if (await conversas.ObterAsync(dono, idConversa, cancellationToken) is null) return "A conversa não existe.";
            await FecharAsync(idConversa);
            await operacao(conversas, cancellationToken);
            return null;
        }
        catch (Exception exception) when (exception is ArgumentException or InvalidOperationException)
        {
            return exception.Message;
        }
        finally
        {
            turno.Release();
        }
    }

    private async Task<RespostaDaConversa> ResponderAsync(ProprietarioDaExecucao dono, Guid idConversa,
        MensagemDaConversaDto mensagem, CancellationToken cancellationToken)
    {
        var sessoes = registroDeSessoes();
        vivas.TryGetValue(idConversa, out var viva);
        RetomadaDaConversaDto? retomada = null;
        AgenteDaSessao? agente = viva?.Agente;
        if (viva is null)
        {
            string? recusa;
            (retomada, agente, recusa) = await PrepararAsync(dono, idConversa, mensagem.Id, cancellationToken);
            if (recusa is not null) return Recusada(recusa);
        }
        var driver = agente!.Configuracao.Driver;
        IDisposable vaga;
        try
        {
            vaga = await contas.OcuparAsync(driver, escrita: false, conferirCota: true, cancellationToken);
        }
        catch (ContaIndisponivelException exception)
        {
            return Recusada($"A conta {driver} não admite um turno agora ({exception.Message}). A mensagem ficou gravada; " +
                            "envie de novo com a mesma chave para receber a resposta.");
        }
        using (vaga)
        {
            if (viva is not null)
            {
                viva.Observador.ProximoTurno();
                var envio = await sessoes.SubmitReservedAsync(viva.IdDoDono, viva.IdDaSessao,
                    new AgentInput(mensagem.Texto, []), cancellationToken);
                if (envio.Outcome == SubmitOutcome.Rejected)
                {
                    // A sessão viva acabou (processo encerrado, falha): abre outra com o resumo.
                    await FecharAsync(idConversa);
                    viva = null;
                    string? recusa;
                    (retomada, agente, recusa) = await PrepararAsync(dono, idConversa, mensagem.Id, cancellationToken);
                    if (recusa is not null) return Recusada(recusa);
                    if (agente!.Configuracao.Driver != driver) return Recusada("O agente da conversa mudou de conta; envie de novo.");
                }
            }
            if (viva is null)
            {
                viva = await AbrirAsync(sessoes, idConversa, retomada!, agente!, mensagem.Texto, cancellationToken);
                if (viva is null)
                    return Recusada("A sessão do agente não foi aberta (sandbox, ferramenta ou conta indisponível); a " +
                                    "mensagem ficou gravada e o detalhe do driver não é mostrado.");
            }
            (AgentTurnOutcome Desfecho, string? Erro) fim;
            try
            {
                fim = await viva.Observador.Turno.WaitAsync(cancellationToken);
            }
            catch (OperationCanceledException)
            {
                await FecharAsync(idConversa);
                throw;
            }
            // A mensagem final inteira, todos os blocos em ordem: a inspeção de credencial vê o que será gravado.
            var texto = viva.Observador.MensagemFinal;
            if (fim.Desfecho != AgentTurnOutcome.Completed || string.IsNullOrWhiteSpace(texto))
            {
                // Nada parcial é gravado; a próxima mensagem abre uma sessão nova com o resumo.
                await FecharAsync(idConversa);
                return Recusada("O turno do agente não terminou; nada da resposta foi gravado. Envie de novo com a mesma " +
                                "chave para tentar outra vez.");
            }
            try
            {
                await using var escopo = escopos.CreateAsyncScope();
                var resposta = await escopo.ServiceProvider.GetRequiredService<IConversasAppService>()
                    .ResponderAsync(dono, idConversa, mensagem.Id, texto, CancellationToken.None);
                return new RespostaDaConversa(resposta.Texto, null);
            }
            catch (Exception exception) when (exception is ArgumentException or InvalidOperationException)
            {
                // A conversa foi excluída noutro escopo, por exemplo: a sessão não continua sem histórico.
                await FecharAsync(idConversa);
                return Recusada(exception.Message);
            }
        }
    }

    // O resumo do banco e o agente da conversa, conferido antes de qualquer processo (AD-122): o mesmo agente registrado, na
    // versão atual, ainda no catálogo da CLI.
    private async Task<(RetomadaDaConversaDto?, AgenteDaSessao?, string?)> PrepararAsync(ProprietarioDaExecucao dono,
        Guid idConversa, Guid idMensagem, CancellationToken cancellationToken)
    {
        try
        {
            await using var escopo = escopos.CreateAsyncScope();
            var servicos = escopo.ServiceProvider;
            var retomada = await servicos.GetRequiredService<IConversasAppService>()
                .ObterRetomadaAsync(dono, idConversa, idMensagem, cancellationToken);
            var cadastro = servicos.GetRequiredService<ICadastroDeAgentesAppService>();
            var resolucao = await cadastro.ResolverAsync(retomada.Conversa.HandleDoAgente, cancellationToken);
            if (RegrasDaConversa.RecusaDoAgente(resolucao) is { } recusa) return (null, null, recusa);
            if (resolucao.Agente!.Id != retomada.IdAgente)
                return (null, null, $"O agente {retomada.Conversa.HandleDoAgente} não é mais o agente desta conversa.");
            await cadastro.ConferirVersaoNoCatalogoAsync(resolucao.Versao!, cancellationToken);
            var agente = new AgenteDaSessao(resolucao.Handle, resolucao.Versao!, PromptDaConversa.AvisoDaSessao)
            {
                TetoDaExecucao = MontagemDaTarefa.PerfilEfetivo,
                LeituraIsolada = true
            };
            return (retomada, agente, null);
        }
        catch (Exception exception) when (exception is ArgumentException or InvalidOperationException)
        {
            return (null, null, exception.Message);
        }
    }

    private async Task<SessaoDaConversa?> AbrirAsync(SessionRegistry sessoes, Guid idConversa,
        RetomadaDaConversaDto retomada, AgenteDaSessao agente, string mensagem, CancellationToken cancellationToken)
    {
        string workspace;
        await using (var escopo = escopos.CreateAsyncScope())
            workspace = escopo.ServiceProvider.GetRequiredService<IWorkspaceGeral>().Caminho;
        var configuracao = agente.Configuracao;
        var observador = new ObservadorDoRoteiro(sessoes, retomada.IdDoDono, new LimiteDaConta(contas, configuracao.Driver));
        // Só leitura em plan, sem ambiente do Worker, na sessão confinada de leitura isolada (AD-105): sem sandbox, recusada.
        var iniciada = await sessoes.StartAsync(new SessionStartRequest(retomada.IdDoDono, configuracao.Driver,
            JobExecutionContext.General(workspace), new Dictionary<string, string>(), MontagemDaTarefa.PerfilEfetivo,
            new AgentModelSelection(configuracao.Modelo, configuracao.Esforco), RegisteredAgent: agente,
            Observer: observador, Canal: retomada.CanalDoDono), cancellationToken);
        if (!iniciada.Accepted || iniciada.Session is not { } sessao)
        {
            logger.LogWarning("Sessão da conversa {Conversa} não foi aberta.", idConversa);
            return null;
        }
        var viva = new SessaoDaConversa(sessao.Id, retomada.IdDoDono, agente, observador);
        vivas[idConversa] = viva;
        observador.ProximoTurno();
        var envio = await sessoes.SubmitReservedAsync(retomada.IdDoDono, sessao.Id,
            new AgentInput(PromptDaConversa.Abertura(retomada, mensagem), []), cancellationToken);
        if (envio.Outcome != SubmitOutcome.Rejected) return viva;
        await FecharAsync(idConversa);
        return null;
    }

    private async Task FecharAsync(Guid idConversa)
    {
        if (!vivas.TryRemove(idConversa, out var viva)) return;
        await registroDeSessoes().CloseReservedAsync(viva.IdDoDono, viva.IdDaSessao, CancellationToken.None);
    }

    private static RespostaDaConversa Recusada(string motivo) => new(null, motivo);

    private sealed record SessaoDaConversa(string IdDaSessao, long IdDoDono, AgenteDaSessao Agente,
        ObservadorDoRoteiro Observador);
}
