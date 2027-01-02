using System.Collections.Concurrent;
using System.Collections.Immutable;
using Dante.Application.Contextos;
using Dante.Application.Esteira;
using Dante.Application.Execucoes;
using Dante.Domain.Agentes;
using Dante.Domain.Execucoes;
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
// projeto não atrasa os outros. Para o relatório da operação (#478, AD-153), grava no ledger o início, um sinal de vida periódico e o
// fim desta esteira, as vagas de cada provedor e cada mudança do motivo da seleção; nada em arquivo local.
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
    // As seleções vistas e ainda não gravadas no ledger, por projeto e na ordem em que foram vistas (#478, AD-153): gravadas a cada volta
    // até dar certo, cada uma com o seu instante, sem esperar a próxima seleção nem refazer a consulta ao provedor. Uma seleção nova entra
    // depois das pendentes, nunca no lugar delas.
    private readonly ConcurrentDictionary<string, ImmutableList<SelecaoPorGravar>> porGravar = new();
    // As esperas vistas no avanço de cada Issue e ainda não gravadas, na ordem em que foram vistas: gravadas a cada volta, antes de a
    // Issue avançar de novo e mesmo depois de ela sair do andamento.
    private readonly ConcurrentDictionary<Guid, ImmutableList<EsperaObservada>> esperasPorGravar = new();
    // Quantas mudanças pendentes cada projeto ou Issue guarda com o banco fora do ar: as mais antigas saem primeiro.
    internal const int MaximoDePendentes = 256;
    // Validações refeitas agora, uma por Issue: duram minutos e não seguram a volta dos outros projetos (#469, AD-148).
    private readonly ConcurrentDictionary<Guid, Task> revalidacoes = new();
    private DateTimeOffset proximaLimpeza;
    // O Boot deste processo nos marcos: o mesmo das sessões e da fila, quando o host o informa.
    private readonly Guid boot = identidade?.Boot ?? Guid.NewGuid();
    private bool iniciada;
    private readonly SemaphoreSlim vidaEmCurso = new(1, 1);
    private DateTimeOffset proximaPresenca;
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

    // IdAutorizacao nulo: o projeto saiu da operação (SemAutorizacao).
    private sealed record SelecaoPorGravar(Guid? IdAutorizacao, IReadOnlyList<CausaDaSelecao> Causas, DateTimeOffset Quando)
    {
        public bool ForaDaOperacao => Causas is [{ Motivo: MotivoDaOciosidade.SemAutorizacao }];
    }

    // Os projetos que esta esteira viu em operação (seleção com autorização em vigor) e ainda não viu sair dela: a saída entra na fila do
    // projeto no instante em que foi vista, mesmo com o banco fora do ar e mesmo que a autorização volte antes da gravação.
    private readonly ConcurrentDictionary<string, byte> emOperacao = new(StringComparer.Ordinal);

    public IReadOnlyList<SituacaoDaSelecaoDaEsteira> Selecoes => selecoes.Values.OrderBy(s => s.Alias, StringComparer.Ordinal).ToArray();

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!opcoes.Habilitada) return;
        using var ritmo = new PeriodicTimer(TimeSpan.FromSeconds(opcoes.RitmoSegundos));
        // O sinal de vida tem relógio próprio: a volta pode vir a cada 300 s, mais que a folga do relatório, ou demorar num passo. Ele
        // termina junto com o laço, por qualquer saída: sem volta, a esteira não se declara viva.
        using var fimDaVida = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        var vida = ManterVidaAsync(fimDaVida.Token);
        try
        {
            do
            {
                try
                {
                    await VoltaAsync(stoppingToken);
                }
                // Só o encerramento do host para o laço: um cancelamento independente (o tempo esgotado de uma consulta, por exemplo, que
                // chega como TaskCanceledException) é uma falha como outra qualquer, e a volta seguinte tenta de novo.
                catch (Exception falha) when (!stoppingToken.IsCancellationRequested)
                {
                    logger.LogWarning("Volta da esteira falhou ({ErrorType}); nova tentativa na próxima.", falha.GetType().Name);
                }
            } while (await ritmo.WaitForNextTickAsync(stoppingToken));
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
        finally
        {
            await fimDaVida.CancelAsync();
            await vida;
        }
    }

    // De quanto em quanto o sinal de vida é conferido, fora da volta. Com o intervalo do sinal, cabe na folga do relatório: um sinal que
    // falha ao gravar é tentado de novo nesse prazo, sem abrir buraco.
    internal static readonly TimeSpan VerificacaoDaPresenca = TimeSpan.FromSeconds(15);

    private async Task ManterVidaAsync(CancellationToken cancellationToken)
    {
        try
        {
            using var pulso = new PeriodicTimer(VerificacaoDaPresenca);
            while (await pulso.WaitForNextTickAsync(cancellationToken)) await PulsarAsync(cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
    }

    // Um pulso do relógio da vida: grava o início, se ainda falta, ou o sinal, se já é hora. Nunca derruba a esteira.
    internal async Task PulsarAsync(CancellationToken cancellationToken)
    {
        try
        {
            await MarcarVidaAsync(cancellationToken);
        }
        // Só o fim do pulso o interrompe: um cancelamento independente não encerra a presença.
        catch (Exception falha) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning("Sinal de vida da esteira falhou ({ErrorType}); nova tentativa no próximo pulso.", falha.GetType().Name);
        }
    }

    // Uma validação refeita tem processo próprio no sandbox: o encerramento espera ela ser cancelada e o scope dela parar.
    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        await base.StopAsync(cancellationToken);
        try { await Task.WhenAll(revalidacoes.Values.Append(leituraDoCi)).WaitAsync(cancellationToken); }
        catch (OperationCanceledException) { }
        // O fim exato: sem ele, a parada vale como indisponível só depois da folga do último sinal.
        // Com o prazo de parada esgotado, fica sem: o relatório usa a folga do último sinal.
        if (iniciada)
        {
            try { await RegistrarAsync((r, _) => r.EncerrarAsync(boot, relogio.GetUtcNow(), cancellationToken), cancellationToken); }
            catch (OperationCanceledException) { }
        }
    }

    internal async Task VoltaAsync(CancellationToken cancellationToken)
    {
        await MarcarVidaAsync(cancellationToken);
        // O que a volta anterior viu e não gravou vai primeiro, no instante em que foi visto, antes de qualquer mudança nova.
        foreach (var alias in porGravar.Keys.ToArray()) await GravarSelecoesAsync(alias, cancellationToken);
        foreach (var id in esperasPorGravar.Keys.ToArray()) await GravarEsperasAsync(id, cancellationToken);
        var emAndamento = await EmEscopoAsync(async s => (await s.GetRequiredService<IIssueDaEsteiraRepository>()
            .ListarEmAndamentoAsync(cancellationToken)).Select(i => i.Id).ToArray());
        foreach (var id in emAndamento) await IsolarAsync(id, () => AvancarAsync(id, cancellationToken), cancellationToken);
        var instante = relogio.GetUtcNow();
        var ativas = await EmEscopoAsync(async s => (await s.GetRequiredService<IAutorizacaoPreviaRepository>()
            .ListarAtivasAsync(cancellationToken)).Select(a => (a.Id, Alias: a.Alias!, Dono: new ProprietarioDaExecucao(a.CanalDoDono, a.IdDoDono),
                Vigente: a.Vigente(instante))).ToArray());
        foreach (var (id, alias, dono, _) in ativas)
            await IsolarAsync(id, () => EscolherAsync(id, alias, dono, cancellationToken), cancellationToken);
        // O projeto que saiu da operação não fica com o motivo de quando estava nela. Ativa não basta: a autorização temporária vencida
        // continua Ativa no banco e não opera mais; o projeto segue em vigor só se outra dele (a substituta) ainda vale.
        var emVigor = ativas.Where(a => a.Vigente).Select(a => a.Alias).ToHashSet(StringComparer.Ordinal);
        await EncerrarForaDeVigorAsync(emVigor, cancellationToken);
        await LimparWorktreesAsync(cancellationToken);
        LerCi(cancellationToken);
        // O que saiu de cena não fica na memória.
        foreach (var id in proximas.Keys.Except(emAndamento).Except(ativas.Select(a => a.Id)).ToArray()) proximas.TryRemove(id, out _);
        foreach (var alias in selecoes.Keys.Except(ativas.Select(a => a.Alias)).ToArray()) selecoes.TryRemove(alias, out _);
        // A seleção pendente do projeto que saiu da operação fica até ser gravada: vale no instante em que foi vista.
    }

    private async Task AvancarAsync(Guid id, CancellationToken cancellationToken)
    {
        if (!Vez(id)) return;
        for (var i = 0; i < PassosPorVolta; i++)
        {
            // Com esperas da Issue ainda por gravar, a deste passo entra atrás delas: gravada direto, seria comparada com um banco sem as
            // anteriores, e o fim de uma espera não gravada seria descartado (a espera entraria depois, sem fim).
            var pendentes = esperasPorGravar.TryGetValue(id, out var fila) && !fila.IsEmpty;
            var avanco = await EmEscopoAsync(s => s.GetRequiredService<IEsteiraAppService>().AvancarAsync(id, pendentes, cancellationToken));
            if (avanco.Mudou) logger.LogInformation("Esteira: {Passo}: {Motivo}.", avanco.Passo, avanco.Motivo);
            if (avanco.Passo == TipoDePassoDaEsteira.Revalidar) Revalidar(id, cancellationToken);
            if (avanco.Passo is TipoDePassoDaEsteira.LiberarRoteiro or TipoDePassoDaEsteira.Recuperar) sinal.Sinalizar();
            // A espera que não foi gravada fica para a volta seguinte, com o instante dela; o avanço não espera por ela.
            foreach (var observada in avanco.EsperasPorGravar) EnfileirarEspera(id, observada);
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
            catch (Exception falha) when (!cancellationToken.IsCancellationRequested)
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
        catch (Exception falha) when (!cancellationToken.IsCancellationRequested)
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
        // Fora da vez, a seleção e o provedor não são consultados de novo antes da hora; o que falhou ao gravar já foi refeito no começo
        // da volta.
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
        var causas = escolha.Causas;
        if (escolha.Reaberta) proximas[id] = relogio.GetUtcNow() + TimeSpan.FromSeconds(opcoes.RitmoSegundos);
        else if (escolha is { Issue: { } issue, Grupo: { } grupo, Objetivo: { } objetivo })
        {
            // A correção de uma PR devolvida (#240, AD-165) recebe, além do pedido da revisão, o diagnóstico do CI do head atual, quando
            // houver: lido uma vez aqui, como entrada da correção. Nada depois da publicação consulta ou espera o CI.
            if (escolha is { Devolucao: { } devolucao, HeadDevolvido: { } head })
                objetivo = ObjetivoDaDevolucao.ComDiagnostico(objetivo, await DiagnosticoAsync(alias, dono, devolucao.PullRequest, cancellationToken), head);
            var (texto, assumida) = await CriarAsync(id, alias, dono, issue, escolha.Tentativa, escolha.Prioridade, grupo, objetivo, cancellationToken,
                escolha.Devolucao);
            motivo = $"{motivo}: {texto}";
            // A Issue elegível que não virou execução deixa ociosa, com trabalho, só a vaga dos provedores do grupo escolhido.
            if (!assumida) causas = [CausaDaSelecao.DoGrupo(MotivoDaOciosidade.Outro, grupo)];
            // Criada ou recusada, a próxima Issue espera uma volta: a vaga e a cota já mudaram.
            proximas[id] = relogio.GetUtcNow() + TimeSpan.FromSeconds(opcoes.RitmoSegundos);
        }
        else proximas[id] = relogio.GetUtcNow() + (escolha.RepetirApos is { } espera && espera > Selecao ? espera : Selecao);
        // Só a mudança vai ao ledger; a que não foi gravada é tentada na volta seguinte, mesmo antes da próxima seleção, e a vista depois
        // dela entra na fila atrás, sem substituí-la.
        var selecao = new SelecaoPorGravar(id, causas, relogio.GetUtcNow());
        if (!selecao.ForaDaOperacao) emOperacao[alias] = 0;
        Enfileirar(porGravar, alias, selecao);
        await GravarSelecoesAsync(alias, cancellationToken);
        if (selecoes.GetValueOrDefault(alias)?.Motivo != motivo) logger.LogInformation("Esteira em {Alias}: {Motivo}.", alias, motivo);
        selecoes[alias] = new(alias, motivo, relogio.GetUtcNow());
    }

    // A saída da operação é uma mudança da seleção como as outras: entra na fila do projeto, atrás das pendentes e no instante em que foi
    // vista, e só sai dela gravada. Gravada à parte, com o retorno ignorado, uma falha a perderia, e a autorização retomada antes da
    // repetição deixaria o motivo de antes da pausa valendo durante ela. Os projetos vêm do que esta esteira viu em operação e, depois de
    // um reinício, do banco (a última seleção gravada não é SemAutorizacao); sem o banco, ficam só os vistos.
    private async Task EncerrarForaDeVigorAsync(IReadOnlySet<string> emVigor, CancellationToken cancellationToken)
    {
        var agora = relogio.GetUtcNow();
        IReadOnlyList<string> doBanco = [];
        await RegistrarAsync(async (r, _) => doBanco = await r.ProjetosEmOperacaoAsync(cancellationToken), cancellationToken);
        var pendentes = porGravar.Where(p => !p.Value.IsEmpty && !p.Value[^1].ForaDaOperacao).Select(p => p.Key);
        foreach (var alias in emOperacao.Keys.Union(doBanco).Union(pendentes).Distinct(StringComparer.Ordinal).Except(emVigor).ToArray())
        {
            emOperacao.TryRemove(alias, out _);
            // Já na fila: a saída vista antes vale, e esta volta não a repete.
            if (porGravar.TryGetValue(alias, out var fila) && !fila.IsEmpty && fila[^1].ForaDaOperacao) continue;
            Enfileirar(porGravar, alias, new SelecaoPorGravar(null, [CausaDaSelecao.Sem(MotivoDaOciosidade.SemAutorizacao)], agora));
            await GravarSelecoesAsync(alias, cancellationToken);
        }
    }

    // Grava as seleções vistas do projeto, em ordem e cada uma no instante em que foi vista; cada uma só sai da memória depois de gravada.
    // A primeira que falha segura as seguintes até a próxima volta.
    private async Task GravarSelecoesAsync(string alias, CancellationToken cancellationToken)
    {
        while (porGravar.TryGetValue(alias, out var fila) && !fila.IsEmpty)
        {
            var pendente = fila[0];
            if (!await RegistrarAsync((r, _) => Valida(() => r.RegistrarSelecaoAsync(alias, pendente.IdAutorizacao, pendente.Causas,
                    pendente.Quando, cancellationToken)), cancellationToken)) return;
            Retirar(porGravar, alias, pendente);
        }
    }

    // Grava as esperas vistas da Issue, em ordem e cada uma no instante em que foi vista. A Issue que não existe mais não tem o que gravar.
    private async Task GravarEsperasAsync(Guid id, CancellationToken cancellationToken)
    {
        while (esperasPorGravar.TryGetValue(id, out var fila) && !fila.IsEmpty)
        {
            var pendente = fila[0];
            var gravada = await RegistrarAsync(async (r, s) =>
            {
                if (await s.GetRequiredService<IIssueDaEsteiraRepository>().ObterPorIdAsync(id, cancellationToken) is { } issue)
                    await Valida(() => r.RegistrarEsperaAsync(issue, pendente.Motivo, pendente.Provedores, pendente.Quando, cancellationToken));
            }, cancellationToken);
            if (!gravada) return;
            Retirar(esperasPorGravar, id, pendente);
        }
    }

    // Na fila atrás das pendentes da Issue. A repetição da última da fila (mesmo motivo e provedores) no mesmo andamento não muda nada e
    // não ocupa lugar. Em outro andamento (a Issue parou e foi retomada entre as duas), ou sem saber o andamento, ela entra: a de antes não
    // vale depois da retomada, e o registro, que compara cada uma com o banco no instante dela, descarta a que de fato não muda nada.
    private void EnfileirarEspera(Guid id, EsperaObservada observada)
    {
        if (esperasPorGravar.TryGetValue(id, out var fila) && !fila.IsEmpty && fila[^1].Motivo == observada.Motivo &&
            fila[^1].Provedores.Order().SequenceEqual(observada.Provedores.Order()) &&
            observada.Andamento is { } andamento && fila[^1].Andamento == andamento)
            return;
        Enfileirar(esperasPorGravar, id, observada);
    }

    // A mudança que o registro recusa por inválida nunca seria gravada: sai da fila, para não segurar as seguintes.
    private async Task Valida(Func<Task> gravar)
    {
        try
        {
            await gravar();
        }
        catch (ArgumentException falha)
        {
            logger.LogWarning("Marco da esteira recusado ({ErrorType}); descartado.", falha.GetType().Name);
        }
    }

    private static void Enfileirar<TChave, T>(ConcurrentDictionary<TChave, ImmutableList<T>> pendentes, TChave chave, T item)
        where TChave : notnull =>
        pendentes.AddOrUpdate(chave, _ => [item], (_, fila) =>
        {
            var nova = fila.Add(item);
            return nova.Count > MaximoDePendentes ? nova.RemoveRange(0, nova.Count - MaximoDePendentes) : nova;
        });

    private static void Retirar<TChave, T>(ConcurrentDictionary<TChave, ImmutableList<T>> pendentes, TChave chave, T item)
        where TChave : notnull
    {
        while (pendentes.TryGetValue(chave, out var fila))
        {
            var restante = fila.Remove(item);
            if (restante.IsEmpty ? pendentes.TryRemove(KeyValuePair.Create(chave, fila)) : pendentes.TryUpdate(chave, restante, fila)) return;
        }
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

    private async Task<(string Texto, bool Assumida)> CriarAsync(Guid idAutorizacao, string alias, ProprietarioDaExecucao dono, int issue, int tentativa,
        int? prioridade, Dante.Application.Grupos.ResolucaoDeGrupoDto grupo, string objetivo, CancellationToken cancellationToken,
        DevolucaoDaPrDto? devolucao = null)
    {
        var contexto = await EmEscopoAsync(s => Task.FromResult(new AgentContextResolver(s.GetRequiredService<IWorkspaceGeral>(),
            s.GetRequiredService<ICatalogoDeRepositorios>()).ResolveContext(dono.IdDoUsuario, AgentKind.Codex, alias)));
        if (!contexto.Succeeded || contexto.Context is null) return ($"o repositório {alias} não está disponível no Worker", false);
        // Uma chave por autorização, Issue e vez dela: se o processo cair entre criar e ver o resultado, a volta seguinte acha a mesma execução,
        // e a mesma revisão nunca vira uma segunda correção. A correção devolvida também espera o claim: é a retomada que tira a Issue de
        // status:review (#240, AD-165), e nada escreve antes dela.
        var criada = await executor.CriarAsync(grupo, objetivo, contexto.Context, dono,
            ChaveDoRoteiroComClaim.De(dono, alias, issue, idAutorizacao, tentativa), jobs.LastNumber, aguardarClaim: true,
            cancellationToken, new OrigemNaEsteira(idAutorizacao, issue, tentativa, prioridade, devolucao));
        if (devolucao is not null)
            return criada.Codigo is { } correcao ? ($"PR #{devolucao.PullRequest} da Issue #{issue} em correção em {correcao} com {grupo.Nome}", true)
                : ($"PR #{devolucao.PullRequest} da Issue #{issue} não entrou em correção: {criada.Recusa}", false);
        return criada.Codigo is { } codigo ? ($"Issue #{issue} assumida em {codigo} com {grupo.Nome}", true)
            : ($"Issue #{issue} não assumida: {criada.Recusa}", false);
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

    // O início (com as vagas de cada provedor neste Boot) até ser gravado, e depois um sinal a cada intervalo.
    // Chamado pela volta e pelo pulso, um de cada vez: o início não é gravado duas vezes.
    private async Task MarcarVidaAsync(CancellationToken cancellationToken)
    {
        await vidaEmCurso.WaitAsync(cancellationToken);
        try
        {
            var agora = relogio.GetUtcNow();
            if (!iniciada)
            {
                iniciada = await RegistrarAsync((r, s) => r.IniciarAsync(boot, Capacidades(s), agora, cancellationToken), cancellationToken);
                proximaPresenca = agora + RelatorioDaEsteira.IntervaloDaPresenca;
                return;
            }
            if (agora >= proximaPresenca && await RegistrarAsync((r, _) => r.PresencaAsync(boot, agora, cancellationToken), cancellationToken))
                proximaPresenca = agora + RelatorioDaEsteira.IntervaloDaPresenca;
        }
        finally
        {
            vidaEmCurso.Release();
        }
    }

    // As vagas e a reserva para pessoas de cada conta: o relatório não conta a vaga reservada como apta ao trabalho da esteira.
    private static IReadOnlyList<CapacidadeDoProvedor> Capacidades(IServiceProvider servicos) =>
        servicos.GetService<ControleDeContas>()?.Situacao().Select(c => new CapacidadeDoProvedor(c.Conta, c.SessoesSimultaneas,
            c.ReservaParaPessoas)).ToArray() ?? [];

    // Falso quando o host não grava marcos ou a gravação falhou: o relatório nunca impede a esteira de andar.
    // Só o cancelamento pedido em cancellationToken sobe: um cancelamento independente (tempo esgotado do banco) é falha de gravação, e a
    // mudança fica para a próxima tentativa.
    private async Task<bool> RegistrarAsync(Func<IRegistroDaEsteira, IServiceProvider, Task> gravar, CancellationToken cancellationToken)
    {
        try
        {
            return await EmEscopoAsync(async s =>
            {
                if (s.GetService<IRegistroDaEsteira>() is not { } registro) return false;
                await gravar(registro, s);
                return true;
            });
        }
        catch (Exception falha) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning("Marco da esteira não gravado ({ErrorType}); nova tentativa na próxima volta.", falha.GetType().Name);
            return false;
        }
    }

    private bool Vez(Guid id) => !proximas.TryGetValue(id, out var quando) || quando <= relogio.GetUtcNow();

    private async Task<T> EmEscopoAsync<T>(Func<IServiceProvider, Task<T>> acao)
    {
        await using var escopo = escopos.CreateAsyncScope();
        return await acao(escopo.ServiceProvider);
    }
}
