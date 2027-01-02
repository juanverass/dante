namespace Dante.Application.IntegracaoDeCi;

// Reúne o que o provedor diz sobre as falhas do commit atual da PR e classifica cada job (#239, AD-155). Poucos jobs, só o final de cada log.
// No fim, relê a PR: um commit novo descarta tudo o que foi lido, para um diagnóstico antigo nunca passar pelo do commit atual.
public sealed class DiagnosticoDeCiAppService(
    IAcompanhamentoDeCiAppService acompanhamento,
    IProvedorDeCi provedor,
    HistoricoDeDiagnosticosDeCi historico,
    TimeProvider? relogio = null) : IDiagnosticoDeCiAppService
{
    private const int MaximoDeJobs = 4;
    private static readonly PoliticaDeConsultaDeCi Politica = PoliticaDeConsultaDeCi.Padrao;
    private readonly TimeProvider relogio = relogio ?? TimeProvider.System;

    public async Task<DiagnosticoDeCiDto> DiagnosticarPullRequestAsync(PedidoDeCiDoPullRequestDto pedido, CancellationToken cancellationToken = default)
    {
        var situacao = await acompanhamento.ConsultarPullRequestAsync(pedido, cancellationToken);
        var agora = relogio.GetUtcNow();
        if (situacao.PullRequest is not { } pr || situacao.Check is not { } check) return Sem(EstadoDoDiagnosticoDeCi.Indisponivel);

        var falhos = check.Execucoes.SelectMany(e => e.Jobs.Where(j => j.Estado is EstadoDaExecucao.Falha or EstadoDaExecucao.Expirada)
            .Select(j => (Execucao: e, Job: j))).ToArray();
        // Só o job que o provedor diz esperar runner, e só pela espera desta tentativa: job à espera de aprovação ou de environment na mesma
        // tentativa não é runner indisponível, e a criação do run original não mede a espera de uma reexecução (#242).
        var presos = check.Execucoes.Where(e => e.Estado == EstadoDaExecucao.AguardandoRunner)
            .SelectMany(e => e.Jobs.Where(j => j.Estado == EstadoDaExecucao.AguardandoRunner)
                .Select(j => (Execucao: e, Job: j, Espera: agora - EsperaDesde(e, j))))
            .Where(p => p.Espera >= Politica.EsperaSemRunnerAteSinalizar).ToArray();
        if (falhos.Length == 0 && presos.Length == 0)
            return Sem(check.Estado switch
            {
                EstadoDoCheckDeCi.NaFila or EstadoDoCheckDeCi.AguardandoRunner or EstadoDoCheckDeCi.EmAndamento => EstadoDoDiagnosticoDeCi.EmAndamento,
                EstadoDoCheckDeCi.Indisponivel or EstadoDoCheckDeCi.SemPermissao => EstadoDoDiagnosticoDeCi.Indisponivel,
                // Falhou e nenhum job diz onde: não dá para afirmar causa nenhuma.
                EstadoDoCheckDeCi.Falha or EstadoDoCheckDeCi.Expirado => EstadoDoDiagnosticoDeCi.Indisponivel,
                _ => EstadoDoDiagnosticoDeCi.SemFalha
            });

        var jobs = presos.Take(MaximoDeJobs).Select(p => ClassificacaoDaFalhaDeCi.SemRunner(p.Execucao, p.Job, p.Espera)).ToList();
        foreach (var (execucao, job) in falhos.Take(MaximoDeJobs))
        {
            // Uma tentativa ainda em curso pode ter job já terminado; a falha dele é diagnosticada quando a execução terminar.
            if (!TransicoesDaExecucaoDeCi.Final(execucao.Estado)) continue;
            var identidade = new IdentidadeDoJobDeCi(execucao.Identidade, job.IdDoJob);
            jobs.Add(ClassificacaoDaFalhaDeCi.Classificar(execucao, job, await LerAsync(() => provedor.ObterAnotacoesDoJobAsync(identidade, cancellationToken)),
                await LerAsync(() => provedor.ObterLogDoJobAsync(identidade, Politica.LimiteDoLogEmBytes, cancellationToken))));
        }
        if (jobs.Count == 0) return Sem(EstadoDoDiagnosticoDeCi.EmAndamento);

        try
        {
            if ((await provedor.ObterPullRequestAsync(pr.Repositorio, pr.Numero, cancellationToken)).ShaDoHead != pr.ShaDoHead)
                return Sem(EstadoDoDiagnosticoDeCi.CommitMudou);
        }
        catch (FalhaNaConsultaDeCiException)
        {
            // Sem a releitura, não dá para dizer que este ainda é o commit atual.
            return Sem(EstadoDoDiagnosticoDeCi.Indisponivel);
        }
        var anteriores = historico.Registrar(situacao.Alias!, pr.Numero, new(pr.ShaDoHead, agora, jobs.Select(j => j.Falha.Categoria).ToArray()));
        return Sem(EstadoDoDiagnosticoDeCi.Concluido) with
        {
            Jobs = jobs, JobsNaoLidos = Math.Max(0, falhos.Length - MaximoDeJobs) + Math.Max(0, presos.Length - MaximoDeJobs), Anteriores = anteriores
        };

        DiagnosticoDeCiDto Sem(EstadoDoDiagnosticoDeCi estado) =>
            new() { Situacao = situacao, Estado = estado, ObtidoEm = agora, ShaDoHead = situacao.PullRequest?.ShaDoHead };
    }

    // Desde quando o job espera runner: a entrada dele na fila; senão, o início da tentativa; a criação do run só vale na primeira tentativa,
    // quando coincide com ela. Sem referência da tentativa, a espera não é afirmada (MaxValue nunca passa do limite).
    private static DateTimeOffset EsperaDesde(ExecucaoDeCiDto execucao, JobDeCiDto job) =>
        job.CriadoEm ?? execucao.TentativaIniciadaEm ?? (execucao.Identidade.Tentativa == 1 ? execucao.CriadaEm : DateTimeOffset.MaxValue);

    private static async Task<T?> LerAsync<T>(Func<Task<T>> ler) where T : class?
    {
        try { return await ler(); }
        catch (FalhaNaConsultaDeCiException) { return null; }
    }
}
