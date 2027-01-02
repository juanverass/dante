using System.Collections.Concurrent;
using Dante.Application.Contextos;
using Dante.Application.Esteira;
using Dante.Application.Execucoes;
using Dante.Domain.Agentes;
using Dante.Worker.Jobs;
using Dante.Worker.Telegram;

namespace Dante.Worker.Execucoes;

// Orquestracao:Esteira:{Habilitada, RitmoSegundos, SelecaoSegundos}. Desligada por padrão; ligada, só age sob autorização prévia
// confirmada pelo dono.
public sealed record OpcoesDaEsteira(bool Habilitada = false, int RitmoSegundos = 10, int SelecaoSegundos = 120)
{
    public void Validar()
    {
        if (RitmoSegundos is < 1 or > 300) throw new ArgumentException("Orquestracao:Esteira:RitmoSegundos vai de 1 a 300.");
        if (SelecaoSegundos is < 1 or > 3600) throw new ArgumentException("Orquestracao:Esteira:SelecaoSegundos vai de 1 a 3600.");
    }
}

// O que a esteira viu na última volta de um projeto, só para consulta: a fonte continua sendo o ledger.
public sealed record SituacaoDaSelecaoDaEsteira(string Alias, string Motivo, DateTimeOffset Quando);

// Ritmo da execução contínua (#369, AD-99). A cada volta, avança cada Issue assumida e, com vaga na autorização, escolhe a próxima de
// cada projeto. Nenhum estado próprio além de quando olhar de novo: um reinício recomeça do ledger. Uma falha numa Issue ou num
// projeto não atrasa os outros.
public sealed class EsteiraContinua(
    IServiceScopeFactory escopos,
    ExecutorDeRoteirosDaFila executor,
    JobRegistry jobs,
    SinalDaFila sinal,
    OpcoesDaEsteira opcoes,
    ILogger<EsteiraContinua> logger,
    TimeProvider? relogio = null,
    IValidacaoDoArtefato? validacao = null,
    IdentidadeDoProcessador? identidade = null,
    ITelegramBotApi? telegram = null) : BackgroundService
{
    // Passos seguidos da mesma Issue numa volta: pedir, aprovar e executar cada ação sem esperar a volta seguinte.
    private const int PassosPorVolta = 12;
    private static readonly TimeSpan EsperaAposFalha = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan IntervaloDaLimpeza = TimeSpan.FromMinutes(5);
    // Leitura do CI das PRs, só para mostrar (#497, AD-163): determinística, sem sessão de agente, e nunca segura uma Issue.
    internal static readonly TimeSpan IntervaloDoCi = TimeSpan.FromMinutes(2);

    private readonly TimeProvider relogio = relogio ?? TimeProvider.System;
    private readonly ConcurrentDictionary<Guid, DateTimeOffset> proximas = new();
    private readonly ConcurrentDictionary<string, SituacaoDaSelecaoDaEsteira> selecoes = new();
    // Validações refeitas agora, uma por Issue: duram minutos e não seguram a volta dos outros projetos (#469, AD-148).
    private readonly ConcurrentDictionary<Guid, Task> revalidacoes = new();
    private DateTimeOffset proximaLimpeza;
    private DateTimeOffset proximaLeituraDoCi;
    // A leitura do CI roda fora da volta, uma por vez: uma consulta lenta não segura avançar nem escolher Issues (#497, AD-163).
    private Task leituraDoCi = Task.CompletedTask;
    // O último sinal avisado de cada PR: o mesmo sinal não é avisado de novo, nem depois de uma leitura sem resposta no meio.
    private readonly ConcurrentDictionary<(string Alias, int Pr), SinalDoCi> avisados = new();
    // Os avisos ainda não enviados, um por PR (o mais novo): ficam até o envio dar certo.
    private readonly ConcurrentDictionary<(string Alias, int Pr), AvisoDoCi> pendentes = new();

    // O aviso vale enquanto o último sinal lido da PR for o dele: outro sinal, ou nenhum (PR fora da leitura), o torna obsoleto. Outro head
    // na PR só o mantém se a leitura desse head der o mesmo sinal; commit alheio dá indisponível e o descarta.
    private sealed record AvisoDoCi(ProprietarioDaExecucao Dono, SinalDoCi Sinal, string Texto);

    public IReadOnlyList<SituacaoDaSelecaoDaEsteira> Selecoes => selecoes.Values.OrderBy(s => s.Alias, StringComparer.Ordinal).ToArray();

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!opcoes.Habilitada) return;
        using var ritmo = new PeriodicTimer(TimeSpan.FromSeconds(opcoes.RitmoSegundos));
        try
        {
            do
            {
                try
                {
                    await VoltaAsync(stoppingToken);
                }
                catch (Exception falha) when (falha is not OperationCanceledException)
                {
                    logger.LogWarning("Volta da esteira falhou ({ErrorType}); nova tentativa na próxima.", falha.GetType().Name);
                }
            } while (await ritmo.WaitForNextTickAsync(stoppingToken));
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }

    // Uma validação refeita tem processo próprio no sandbox: o encerramento espera ela ser cancelada e o scope dela parar.
    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        await base.StopAsync(cancellationToken);
        try { await Task.WhenAll(revalidacoes.Values.Append(leituraDoCi)).WaitAsync(cancellationToken); }
        catch (OperationCanceledException) { }
    }

    internal async Task VoltaAsync(CancellationToken cancellationToken)
    {
        var emAndamento = await EmEscopoAsync(async s => (await s.GetRequiredService<IIssueDaEsteiraRepository>()
            .ListarEmAndamentoAsync(cancellationToken)).Select(i => i.Id).ToArray());
        foreach (var id in emAndamento) await IsolarAsync(id, () => AvancarAsync(id, cancellationToken), cancellationToken);
        var ativas = await EmEscopoAsync(async s => (await s.GetRequiredService<IAutorizacaoPreviaRepository>()
            .ListarAtivasAsync(cancellationToken)).Select(a => (a.Id, Alias: a.Alias!, Dono: new ProprietarioDaExecucao(a.CanalDoDono, a.IdDoDono))).ToArray());
        foreach (var (id, alias, dono) in ativas)
            await IsolarAsync(id, () => EscolherAsync(id, alias, dono, cancellationToken), cancellationToken);
        await LimparWorktreesAsync(cancellationToken);
        LerCi(cancellationToken);
        // O que saiu de cena não fica na memória.
        foreach (var id in proximas.Keys.Except(emAndamento).Except(ativas.Select(a => a.Id)).ToArray()) proximas.TryRemove(id, out _);
        foreach (var alias in selecoes.Keys.Except(ativas.Select(a => a.Alias)).ToArray()) selecoes.TryRemove(alias, out _);
    }

    private async Task AvancarAsync(Guid id, CancellationToken cancellationToken)
    {
        if (!Vez(id)) return;
        for (var i = 0; i < PassosPorVolta; i++)
        {
            var avanco = await EmEscopoAsync(s => s.GetRequiredService<IEsteiraAppService>().AvancarAsync(id, cancellationToken));
            if (avanco.Mudou) logger.LogInformation("Esteira: {Passo}: {Motivo}.", avanco.Passo, avanco.Motivo);
            if (avanco.Passo == TipoDePassoDaEsteira.Revalidar) Revalidar(id, cancellationToken);
            if (avanco.Passo is TipoDePassoDaEsteira.LiberarRoteiro or TipoDePassoDaEsteira.Recuperar) sinal.Sinalizar();
            if (avanco.RepetirApos is { } espera) proximas[id] = relogio.GetUtcNow() + espera;
            if (!avanco.Mudou || avanco.RepetirApos is not null) return;
        }
    }

    private void Revalidar(Guid id, CancellationToken cancellationToken)
    {
        if (validacao is null || revalidacoes.ContainsKey(id)) return;
        var rodando = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!revalidacoes.TryAdd(id, rodando.Task)) return;
        _ = Task.Run(async () =>
        {
            try
            {
                if (await EmEscopoAsync(s => s.GetRequiredService<IEsteiraAppService>().PrepararRevalidacaoAsync(id, cancellationToken)) is not { } pedido)
                    return;
                var resultado = await validacao.ValidarAsync(pedido.Worktree, pedido.HashDoArtefato, cancellationToken);
                await EmEscopoAsync(async s =>
                {
                    await s.GetRequiredService<IEsteiraAppService>().RegistrarRevalidacaoAsync(pedido, resultado, cancellationToken);
                    return true;
                });
                logger.LogInformation("Validação refeita de {Worktree}: {Situacao}, tentativa {Tentativa}.",
                    Path.GetFileName(pedido.Worktree.Caminho), resultado.Situacao, pedido.Tentativa);
            }
            catch (Exception falha) when (falha is not OperationCanceledException)
            {
                logger.LogWarning("Validação refeita não terminou ({ErrorType}); nova tentativa na próxima volta.", falha.GetType().Name);
                proximas[id] = relogio.GetUtcNow() + EsperaAposFalha;
            }
            catch (OperationCanceledException)
            {
                // Encerramento do Worker: o ledger diz que falta validar.
            }
            finally
            {
                revalidacoes.TryRemove(id, out _);
                rodando.SetResult();
            }
        }, CancellationToken.None);
    }

    // Com a fila parada nenhuma etapa termina, e é a limpeza do fim de etapa que devolve disco: a esteira também a faz (#469, AD-148).
    private async Task LimparWorktreesAsync(CancellationToken cancellationToken)
    {
        if (identidade is null || relogio.GetUtcNow() < proximaLimpeza) return;
        proximaLimpeza = relogio.GetUtcNow() + IntervaloDaLimpeza;
        try
        {
            var relatorio = await EmEscopoAsync(s => s.GetRequiredService<IReservasDeWorktreeAppService>().LimparAsync(identidade.Host, cancellationToken));
            if (relatorio.Removidas > 0) logger.LogInformation("Esteira: {Removidas} worktree(s) entregue(s) removida(s) do disco.", relatorio.Removidas);
        }
        catch (Exception falha) when (falha is not OperationCanceledException)
        {
            logger.LogWarning("Limpeza de worktrees falhou ({ErrorType}); nova tentativa em {Minutos} min.", falha.GetType().Name,
                IntervaloDaLimpeza.TotalMinutes);
        }
    }

    // A leitura em curso, para o encerramento e os testes.
    internal Task LeituraDoCi => leituraDoCi;

    // Começa a leitura do CI na hora dela, fora da volta, e só se a anterior terminou: nunca duas ao mesmo tempo. A volta não a espera.
    internal void LerCi(CancellationToken cancellationToken)
    {
        if (!leituraDoCi.IsCompleted || relogio.GetUtcNow() < proximaLeituraDoCi) return;
        proximaLeituraDoCi = relogio.GetUtcNow() + IntervaloDoCi;
        leituraDoCi = Task.Run(() => LerCiAsync(cancellationToken), CancellationToken.None);
    }

    // O sinal do CI de cada PR da esteira, para o painel e a Issue; ao mudar, o dono é avisado. Nada é decidido nem pedido a partir dele.
    private async Task LerCiAsync(CancellationToken cancellationToken)
    {
        try
        {
            // Cada mudança entra na fila de avisos assim que o sinal muda: uma falha mais adiante na leitura (outra PR, o escopo) não
            // a perde. O lote devolvido no fim é enfileirado de novo sem efeito (Enfileirar é idempotente).
            void AoMudar(MudancaDoSinalDoCi mudanca)
            {
                if (telegram is not null && mudanca.Dono.Canal == LedgerChannel.Telegram) Enfileirar(mudanca);
            }
            var mudancas = await EmEscopoAsync(async s => s.GetService<ILeituraDoCiDasPrs>() is { } leitura
                ? await leitura.LerAsync(AoMudar, cancellationToken) : []);
            foreach (var mudanca in mudancas) AoMudar(mudanca);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return;
        }
        catch (Exception falha)
        {
            logger.LogWarning("Leitura do CI das PRs falhou ({ErrorType}); nova tentativa em {Minutos} min.", falha.GetType().Name,
                IntervaloDoCi.TotalMinutes);
        }
        // Os avisos que ficaram de leituras anteriores também vão agora, mesmo que esta leitura tenha falhado ou não mude nada, mas só os
        // que o último sinal lido ainda sustenta: PR mesclada, fechada, de fork, sem leitura ou com outro head descarta o aviso pendente.
        if (telegram is not { } bot) return;
        var sinais = await EmEscopoAsync(s => Task.FromResult(s.GetService<SinaisDoCiDasPrs>()));
        await AvisarPendentesAsync((dono, texto, token) => bot.SendMessageAsync(dono.IdDoUsuario, texto, token), cancellationToken,
            sinais is null ? null : sinais.Obter);
    }

    // Guarda o aviso de uma mudança até ele ser enviado: o sinal novo de cada PR, se ainda não foi avisado, inclusive o da primeira
    // leitura. Um sinal mais novo da mesma PR substitui o pendente; voltar ao sinal já avisado o descarta.
    // Sem leitura (indisponível), o aviso pendente da PR também deixa de valer.
    internal void Enfileirar(MudancaDoSinalDoCi mudanca)
    {
        var chave = (mudanca.Alias, mudanca.PullRequest);
        if (Aviso(mudanca) is not { } texto) pendentes.TryRemove(chave, out _);
        else if (avisados.TryGetValue(chave, out var avisado) && avisado == mudanca.Atual.Sinal) pendentes.TryRemove(chave, out _);
        else pendentes[chave] = new(mudanca.Dono, mudanca.Atual.Sinal, texto);
    }

    // Cada aviso pendente é enviado sozinho: a falha de um não impede os outros, e ele continua pendente até um envio bem-sucedido.
    // Só o enviado conta como avisado, e nunca é enviado de novo. Com o sinal vigente de cada PR, o aviso que ele não sustenta mais (outro
    // sinal, inclusive o indisponível de um head alheio ou sem leitura, ou PR que saiu da leitura) é descartado sem envio.
    internal async Task AvisarPendentesAsync(Func<ProprietarioDaExecucao, string, CancellationToken, Task> enviar,
        CancellationToken cancellationToken, Func<string, int, SinalDoCiDaPr?>? vigente = null)
    {
        foreach (var (chave, aviso) in pendentes.ToArray())
        {
            if (vigente is not null && !Sustenta(vigente(chave.Alias, chave.Pr), aviso))
            {
                pendentes.TryRemove(KeyValuePair.Create(chave, aviso));
                // A PR que saiu da leitura (mesclada, fechada, de fork) não guarda o que foi dito dela.
                if (vigente(chave.Alias, chave.Pr) is null) avisados.TryRemove(chave, out _);
                continue;
            }
            try
            {
                await enviar(aviso.Dono, aviso.Texto, cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception falha)
            {
                logger.LogWarning("Aviso do CI da PR #{Pr} ({Alias}) não foi enviado ({ErrorType}); nova tentativa na próxima leitura.",
                    chave.Pr, chave.Alias, falha.GetType().Name);
                continue;
            }
            avisados[chave] = aviso.Sinal;
            // Só sai o que foi enviado: um sinal mais novo que chegou durante o envio continua pendente.
            pendentes.TryRemove(KeyValuePair.Create(chave, aviso));
        }
    }

    private static bool Sustenta(SinalDoCiDaPr? atual, AvisoDoCi aviso) => atual is not null && atual.Sinal == aviso.Sinal;

    // Os quatro estados do CI vão ao dono: verde, vermelho, pendente e não começou. Sem leitura (indisponível), nada a dizer.
    internal static string? Aviso(MudancaDoSinalDoCi mudanca) => mudanca.Atual.Sinal == SinalDoCi.Indisponivel ? null
        : $"{ClassificacaoDoCi.Texto(mudanca.Atual.Sinal)} na PR #{mudanca.PullRequest} ({mudanca.Alias}, Issue #{mudanca.Issue}). A PR " +
          "segue na sua revisão; o D.A.N.T.E. não age sobre o CI: mesclar ou devolver à fila é com você.";

    private async Task EscolherAsync(Guid id, string alias, ProprietarioDaExecucao dono, CancellationToken cancellationToken)
    {
        if (!Vez(id)) return;
        await EmEscopoAsync(async s =>
        {
            var servico = s.GetRequiredService<IEsteiraAppService>();
            await servico.EncerrarCanceladasAsync(id, cancellationToken);
            // PR mesclada, Issue concluída ou parada só pelo CI: a espera acaba sem ação do dono (#497, AD-163).
            await servico.EncerrarEsperasAsync(id, cancellationToken);
            return true;
        });
        // Retomada e Issue nova disputam a vaga numa escolha só (AD-147). Uma por volta: a vaga já mudou.
        var escolha = await EmEscopoAsync(s => s.GetRequiredService<IEsteiraAppService>().EscolherAsync(id, cancellationToken));
        // Trocada ou pausada durante a volta: o motivo dela esconderia o da autorização em vigor até a próxima seleção (#487).
        if (escolha.ForaDeVigor) return;
        var motivo = escolha.Motivo;
        if (escolha.Reaberta) proximas[id] = relogio.GetUtcNow() + TimeSpan.FromSeconds(opcoes.RitmoSegundos);
        else if (escolha is { Issue: { } issue, Grupo: { } grupo, Objetivo: { } objetivo })
        {
            // A correção de uma PR devolvida (#240, AD-165) recebe, além do pedido da revisão, o diagnóstico do CI do head atual, quando
            // houver: lido uma vez aqui, como entrada da correção. Nada depois da publicação consulta ou espera o CI.
            if (escolha is { Devolucao: { } devolucao, HeadDevolvido: { } head })
                objetivo = ObjetivoDaDevolucao.ComDiagnostico(objetivo, await DiagnosticoAsync(alias, dono, devolucao.PullRequest, cancellationToken), head);
            motivo = $"{motivo}: {await CriarAsync(id, alias, dono, issue, escolha.Tentativa, escolha.Prioridade, grupo, objetivo, cancellationToken, escolha.Devolucao)}";
            // Criada ou recusada, a próxima Issue espera uma volta: a vaga e a cota já mudaram.
            proximas[id] = relogio.GetUtcNow() + TimeSpan.FromSeconds(opcoes.RitmoSegundos);
        }
        else proximas[id] = relogio.GetUtcNow() + (escolha.RepetirApos is { } espera && espera > Selecao ? espera : Selecao);
        if (selecoes.GetValueOrDefault(alias)?.Motivo != motivo) logger.LogInformation("Esteira em {Alias}: {Motivo}.", alias, motivo);
        selecoes[alias] = new(alias, motivo, relogio.GetUtcNow());
    }

    // O diagnóstico do CI da PR (#239, AD-155), só leitura e com prazo curto. Sem diagnóstico (CI não declarado, falha, prazo), a
    // correção segue só com o pedido da revisão.
    private async Task<Dante.Application.IntegracaoDeCi.DiagnosticoDeCiDto?> DiagnosticoAsync(string alias, ProprietarioDaExecucao dono,
        int pullRequest, CancellationToken cancellationToken)
    {
        using var prazo = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        prazo.CancelAfter(TimeSpan.FromSeconds(60));
        try
        {
            return await EmEscopoAsync(async s => s.GetService<Dante.Application.IntegracaoDeCi.IDiagnosticoDeCiAppService>() is { } diagnostico
                ? await diagnostico.DiagnosticarPullRequestAsync(new(dono.IdDoUsuario, pullRequest, alias), prazo.Token) : null);
        }
        catch (Exception falha) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogInformation("Diagnóstico do CI da PR #{Pr} ({Alias}) indisponível ({ErrorType}); a correção segue sem ele.",
                pullRequest, alias, falha.GetType().Name);
            return null;
        }
    }

    private async Task<string> CriarAsync(Guid idAutorizacao, string alias, ProprietarioDaExecucao dono, int issue, int tentativa,
        int? prioridade, Dante.Application.Grupos.ResolucaoDeGrupoDto grupo, string objetivo, CancellationToken cancellationToken,
        DevolucaoDaPrDto? devolucao = null)
    {
        var contexto = await EmEscopoAsync(s => Task.FromResult(new AgentContextResolver(s.GetRequiredService<IWorkspaceGeral>(),
            s.GetRequiredService<ICatalogoDeRepositorios>()).ResolveContext(dono.IdDoUsuario, AgentKind.Codex, alias)));
        if (!contexto.Succeeded || contexto.Context is null) return $"o repositório {alias} não está disponível no Worker";
        // Uma chave por autorização, Issue e vez dela: se o processo cair entre criar e ver o resultado, a volta seguinte acha a mesma execução,
        // e a mesma revisão nunca vira uma segunda correção. A correção devolvida também espera o claim: é a retomada que tira a Issue de
        // status:review (#240, AD-165), e nada escreve antes dela.
        var criada = await executor.CriarAsync(grupo, objetivo, contexto.Context, dono,
            ChaveDoRoteiroComClaim.De(dono, alias, issue, idAutorizacao, tentativa), jobs.LastNumber, aguardarClaim: true,
            cancellationToken, new OrigemNaEsteira(idAutorizacao, issue, tentativa, prioridade, devolucao));
        if (devolucao is not null)
            return criada.Codigo is { } correcao ? $"PR #{devolucao.PullRequest} da Issue #{issue} em correção em {correcao} com {grupo.Nome}"
                : $"PR #{devolucao.PullRequest} da Issue #{issue} não entrou em correção: {criada.Recusa}";
        return criada.Codigo is { } codigo ? $"Issue #{issue} assumida em {codigo} com {grupo.Nome}"
            : $"Issue #{issue} não assumida: {criada.Recusa}";
    }

    private async Task IsolarAsync(Guid id, Func<Task> acao, CancellationToken cancellationToken)
    {
        try
        {
            await acao();
        }
        catch (Exception falha) when (falha is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            proximas[id] = relogio.GetUtcNow() + EsperaAposFalha;
            logger.LogWarning("Esteira: passo falhou ({ErrorType}); nova tentativa em {Segundos}s.", falha.GetType().Name,
                EsperaAposFalha.TotalSeconds);
        }
    }

    private TimeSpan Selecao => TimeSpan.FromSeconds(opcoes.SelecaoSegundos);

    private bool Vez(Guid id) => !proximas.TryGetValue(id, out var quando) || quando <= relogio.GetUtcNow();

    private async Task<T> EmEscopoAsync<T>(Func<IServiceProvider, Task<T>> acao)
    {
        await using var escopo = escopos.CreateAsyncScope();
        return await acao(escopo.ServiceProvider);
    }
}
