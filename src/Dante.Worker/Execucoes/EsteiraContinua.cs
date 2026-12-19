using System.Collections.Concurrent;
using Dante.Application.Contextos;
using Dante.Application.Esteira;
using Dante.Application.Execucoes;
using Dante.Domain.Agentes;
using Dante.Worker.Jobs;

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
    IdentidadeDoProcessador? identidade = null) : BackgroundService
{
    // Passos seguidos da mesma Issue numa volta: pedir, aprovar e executar cada ação sem esperar a volta seguinte.
    private const int PassosPorVolta = 12;
    private static readonly TimeSpan EsperaAposFalha = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan IntervaloDaLimpeza = TimeSpan.FromMinutes(5);

    private readonly TimeProvider relogio = relogio ?? TimeProvider.System;
    private readonly ConcurrentDictionary<Guid, DateTimeOffset> proximas = new();
    private readonly ConcurrentDictionary<string, SituacaoDaSelecaoDaEsteira> selecoes = new();
    // Validações refeitas agora, uma por Issue: duram minutos e não seguram a volta dos outros projetos (#469, AD-148).
    private readonly ConcurrentDictionary<Guid, Task> revalidacoes = new();
    private DateTimeOffset proximaLimpeza;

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
        try { await Task.WhenAll(revalidacoes.Values).WaitAsync(cancellationToken); }
        catch (OperationCanceledException) { }
    }

    internal async Task VoltaAsync(CancellationToken cancellationToken)
    {
        var emAndamento = await EmEscopoAsync(async s => (await s.GetRequiredService<IIssueDaEsteiraRepository>()
            .ListarEmAndamentoAsync(cancellationToken)).Select(i => i.Id).ToArray());
        foreach (var id in emAndamento) await IsolarAsync(id, () => AvancarAsync(id, cancellationToken), cancellationToken);
        var ativas = await EmEscopoAsync(async s => (await s.GetRequiredService<IAutorizacaoPreviaRepository>()
            .ListarAtivasAsync(cancellationToken)).Select(a => (a.Id, a.Alias, Dono: new ProprietarioDaExecucao(a.CanalDoDono, a.IdDoDono))).ToArray());
        foreach (var (id, alias, dono) in ativas)
            await IsolarAsync(id, () => EscolherAsync(id, alias, dono, cancellationToken), cancellationToken);
        await LimparWorktreesAsync(cancellationToken);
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

    private async Task EscolherAsync(Guid id, string alias, ProprietarioDaExecucao dono, CancellationToken cancellationToken)
    {
        if (!Vez(id)) return;
        await EmEscopoAsync(async s =>
        {
            await s.GetRequiredService<IEsteiraAppService>().EncerrarCanceladasAsync(id, cancellationToken);
            return true;
        });
        // O que já tem trabalho guardado vem antes de Issue nova. Uma por volta: a vaga já mudou.
        if (await EmEscopoAsync(s => s.GetRequiredService<IEsteiraAppService>().ReabrirRecuperavelAsync(id, cancellationToken)) is { } reaberta)
        {
            logger.LogInformation("Esteira em {Alias}: {Motivo}.", alias, reaberta);
            selecoes[alias] = new(alias, reaberta, relogio.GetUtcNow());
            proximas[id] = relogio.GetUtcNow() + TimeSpan.FromSeconds(opcoes.RitmoSegundos);
            return;
        }
        var escolha = await EmEscopoAsync(s => s.GetRequiredService<IEsteiraAppService>().EscolherAsync(id, cancellationToken));
        var motivo = escolha.Motivo;
        if (escolha is { Issue: { } issue, Grupo: { } grupo, Objetivo: { } objetivo })
        {
            motivo = await CriarAsync(id, alias, dono, issue, escolha.Tentativa, grupo, objetivo, cancellationToken);
            // Criada ou recusada, a próxima Issue espera uma volta: a vaga e a cota já mudaram.
            proximas[id] = relogio.GetUtcNow() + TimeSpan.FromSeconds(opcoes.RitmoSegundos);
        }
        else proximas[id] = relogio.GetUtcNow() + (escolha.RepetirApos is { } espera && espera > Selecao ? espera : Selecao);
        if (selecoes.GetValueOrDefault(alias)?.Motivo != motivo) logger.LogInformation("Esteira em {Alias}: {Motivo}.", alias, motivo);
        selecoes[alias] = new(alias, motivo, relogio.GetUtcNow());
    }

    private async Task<string> CriarAsync(Guid idAutorizacao, string alias, ProprietarioDaExecucao dono, int issue, int tentativa,
        Dante.Application.Grupos.ResolucaoDeGrupoDto grupo, string objetivo, CancellationToken cancellationToken)
    {
        var contexto = await EmEscopoAsync(s => Task.FromResult(new AgentContextResolver(s.GetRequiredService<IWorkspaceGeral>(),
            s.GetRequiredService<ICatalogoDeRepositorios>()).ResolveContext(dono.IdDoUsuario, AgentKind.Codex, alias)));
        if (!contexto.Succeeded || contexto.Context is null) return $"o repositório {alias} não está disponível no Worker";
        // Uma chave por autorização, Issue e vez dela: se o processo cair entre criar e ver o resultado, a volta seguinte acha a mesma execução.
        var criada = await executor.CriarAsync(grupo, objetivo, contexto.Context, dono,
            ChaveDoRoteiroComClaim.De(dono, alias, issue, idAutorizacao, tentativa), jobs.LastNumber, aguardarClaim: true, cancellationToken,
            new OrigemNaEsteira(idAutorizacao, issue, tentativa));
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
