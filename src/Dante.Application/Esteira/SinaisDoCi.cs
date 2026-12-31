using System.Collections.Concurrent;
using Dante.Application.Execucoes;
using Dante.Application.IntegracaoDeCi;
using Dante.Application.IntegracaoDeCodigo;
using Dante.Domain.Execucoes;

namespace Dante.Application.Esteira;

// O CI de uma PR da esteira, só para mostrar (#497, AD-163): nunca muda o desfecho da execução nem gera ação de código.
public enum SinalDoCi
{
    // Nenhuma execução do CI no head (inclusive a fila fantasma que some sem job).
    NaoComecou,
    Pendente,
    Verde,
    Vermelho,
    // O provedor não respondeu, não há permissão, ou o head da PR não é o que a esteira publicou: nada a mostrar.
    Indisponivel
}

// Desde: quando este host leu o sinal pela primeira vez; uma leitura igual não o troca.
public sealed record SinalDoCiDaPr(SinalDoCi Sinal, string Descricao, DateTimeOffset Desde)
{
    // O head da PR a que o sinal se refere; nulo quando nenhum head desta execução foi lido. Outro head na PR torna o sinal obsoleto.
    public string? Head { get; init; }
}

// Uma PR cujo sinal mudou nesta leitura. Anterior nulo: primeira leitura desde que o host subiu.
public sealed record MudancaDoSinalDoCi(ProprietarioDaExecucao Dono, string Alias, int Issue, int PullRequest, SinalDoCiDaPr? Anterior,
    SinalDoCiDaPr Atual);

public static class ClassificacaoDoCi
{
    public static SinalDoCi De(EstadoDoCheckDeCi? estado, bool completo) => estado switch
    {
        EstadoDoCheckDeCi.Sucesso when completo => SinalDoCi.Verde,
        EstadoDoCheckDeCi.Falha or EstadoDoCheckDeCi.Cancelado or EstadoDoCheckDeCi.Expirado => SinalDoCi.Vermelho,
        EstadoDoCheckDeCi.Sucesso or EstadoDoCheckDeCi.NaFila or EstadoDoCheckDeCi.AguardandoRunner or EstadoDoCheckDeCi.EmAndamento =>
            SinalDoCi.Pendente,
        EstadoDoCheckDeCi.SemExecucao or EstadoDoCheckDeCi.SemWorkflowConfigurado or null => SinalDoCi.NaoComecou,
        _ => SinalDoCi.Indisponivel
    };

    public static string Texto(SinalDoCi sinal) => sinal switch
    {
        SinalDoCi.NaoComecou => "CI não começou",
        SinalDoCi.Pendente => "CI pendente",
        SinalDoCi.Verde => "CI verde",
        SinalDoCi.Vermelho => "CI vermelho",
        _ => "CI indisponível"
    };
}

// O último sinal lido de cada PR, na memória do host: não é ledger e não decide nada. Um reinício lê de novo. PR fechada, mesclada ou
// de fork sai da leitura até o host reiniciar; a que deixa de ser acompanhada perde o sinal na leitura completa seguinte.
public sealed class SinaisDoCiDasPrs
{
    private readonly ConcurrentDictionary<(string Alias, int Pr), SinalDoCiDaPr> sinais = new();
    private readonly ConcurrentDictionary<(string Alias, int Pr), byte> encerradas = new();
    // As PRs que a leitura da devolução (#240, AD-165) viu mesclada, fechada ou de fork, com o motivo de não corrigir quando uma revisão
    // pedia alterações nela (nulo sem pedido) e até quando a conclusão vale (nulo: para sempre). Separada da leitura do CI: a PR que o CI
    // viu encerrada antes ainda é lida pela devolução, que só então guarda a conclusão dela. Mesclada e de fork não voltam; a fechada sem
    // merge pode ser reaberta e receber outro pedido, e é relida quando o prazo da conclusão passa.
    private readonly ConcurrentDictionary<(string Alias, int Pr), (string? Aviso, DateTimeOffset? Ate)> devolucoesEncerradas = new();

    public SinalDoCiDaPr? Obter(string alias, int pullRequest) => sinais.GetValueOrDefault((alias, pullRequest));

    // Os avisos de impedimento da devolução (#240, AD-165) já mostrados no resumo de cada projeto, com a ordem da última exibição. O resumo
    // de uma escolha tem limite; o aviso nunca mostrado vem antes, e depois o que está há mais tempo sem aparecer, para que o motivo de cada
    // impedimento apareça numa escolha seguinte, por mais avisos antigos que se repitam (de PRs mescladas com pedido pendente, por exemplo).
    private readonly ConcurrentDictionary<string, Dictionary<string, long>> avisosExibidos = new(StringComparer.OrdinalIgnoreCase);
    private long exibicoes;

    // Até limite avisos para o resumo desta escolha, em rodízio: os nunca mostrados primeiro, na ordem da leitura, depois os mostrados há
    // mais tempo. Os escolhidos contam como mostrados agora; o aviso que deixou de existir sai do registro, e volta como novo se reaparecer.
    public IReadOnlyList<string> AvisosDaEscolha(string alias, IReadOnlyList<string> avisos, int limite)
    {
        ArgumentNullException.ThrowIfNull(avisos);
        ArgumentOutOfRangeException.ThrowIfNegative(limite);
        var exibidos = avisosExibidos.GetOrAdd(alias, _ => new Dictionary<string, long>(StringComparer.Ordinal));
        lock (exibidos)
        {
            var distintos = avisos.Distinct(StringComparer.Ordinal).ToArray();
            foreach (var antigo in exibidos.Keys.Except(distintos, StringComparer.Ordinal).ToArray()) exibidos.Remove(antigo);
            var escolhidos = distintos.Select((aviso, indice) => (aviso, indice))
                .OrderBy(a => exibidos.TryGetValue(a.aviso, out var ordem) ? ordem : long.MinValue).ThenBy(a => a.indice)
                .Take(limite).Select(a => a.aviso).ToArray();
            foreach (var aviso in escolhidos) exibidos[aviso] = Interlocked.Increment(ref exibicoes);
            return escolhidos;
        }
    }


    public bool Encerrada(string alias, int pullRequest) => encerradas.ContainsKey((alias, pullRequest));

    // A conclusão que ainda vale agora; a vencida sai, e a PR é lida de novo.
    public bool DevolucaoEncerrada(string alias, int pullRequest, DateTimeOffset agora, out string? aviso)
    {
        aviso = null;
        if (!devolucoesEncerradas.TryGetValue((alias, pullRequest), out var encerrada)) return false;
        if (encerrada.Ate is { } ate && agora >= ate)
        {
            devolucoesEncerradas.TryRemove(KeyValuePair.Create((alias, pullRequest), encerrada));
            return false;
        }
        aviso = encerrada.Aviso;
        return true;
    }

    // Mudou: o sinal ou a descrição não são os da leitura anterior (nula na primeira). A leitura igual mantém o registro de antes.
    internal (bool Mudou, SinalDoCiDaPr? Anterior) Registrar(string alias, int pullRequest, SinalDoCiDaPr atual)
    {
        var anterior = sinais.GetValueOrDefault((alias, pullRequest));
        if (anterior is not null && anterior.Sinal == atual.Sinal && anterior.Descricao == atual.Descricao)
        {
            // O mesmo sinal no head novo não é mudança a avisar, mas o registro passa a ser deste head.
            if (anterior.Head != atual.Head) sinais[(alias, pullRequest)] = anterior with { Head = atual.Head };
            return (false, anterior);
        }
        sinais[(alias, pullRequest)] = atual;
        return (true, anterior);
    }

    // As confirmações do CI verde ainda não gravadas no ledger (#478, AD-153), uma por projeto, PR e head, com a Issue e o instante da
    // primeira confirmação: a reconsulta não troca o instante, e a confirmação fica até ser gravada, mesmo que a PR saia da leitura.
    private readonly ConcurrentDictionary<(string Alias, int Pr, string Head), (IssueDaEsteira Issue, DateTimeOffset Quando)> verdesPorGravar = new();

    // Quantas confirmações pendentes o host guarda com o banco fora do ar: as mais antigas saem primeiro.
    internal const int MaximoDeVerdesPendentes = 1024;

    internal void GuardarVerde(IssueDaEsteira issue, int pullRequest, string head, DateTimeOffset quando)
    {
        verdesPorGravar.TryAdd((issue.Alias, pullRequest, head.ToLowerInvariant()), (issue, quando));
        foreach (var antiga in verdesPorGravar.OrderBy(v => v.Value.Quando).Take(Math.Max(0, verdesPorGravar.Count - MaximoDeVerdesPendentes))
                     .ToArray())
            verdesPorGravar.TryRemove(antiga);
    }

    internal IReadOnlyList<(string Alias, int Pr, string Head, IssueDaEsteira Issue, DateTimeOffset Quando)> VerdesPorGravar() =>
        verdesPorGravar.OrderBy(v => v.Value.Quando).Select(v => (v.Key.Alias, v.Key.Pr, v.Key.Head, v.Value.Issue, v.Value.Quando)).ToArray();

    internal void VerdeGravado(string alias, int pullRequest, string head) => verdesPorGravar.TryRemove((alias, pullRequest, head), out _);

    internal void Encerrar(string alias, int pullRequest)
    {
        encerradas[(alias, pullRequest)] = 0;
        sinais.TryRemove((alias, pullRequest), out _);
    }

    // A devolução leu a PR encerrada, e o motivo (se havia pedido) fica visível. Mesclada ou de fork (ate nulo): nenhuma das duas leituras
    // a lê de novo. Fechada sem merge: só a devolução guarda a conclusão, até ate; a leitura do CI decide sozinha sobre ela.
    internal void EncerrarDevolucao(string alias, int pullRequest, string? aviso, DateTimeOffset? ate = null)
    {
        devolucoesEncerradas[(alias, pullRequest)] = (aviso, ate);
        if (ate is null) Encerrar(alias, pullRequest);
    }

    // Depois de uma leitura completa, só fica o sinal das PRs que ela acompanhou: nenhum sinal sobrevive à PR que saiu de cena.
    internal void Manter(IReadOnlySet<(string Alias, int Pr)> acompanhadas)
    {
        foreach (var chave in sinais.Keys.Where(k => !acompanhadas.Contains(k)).ToArray()) sinais.TryRemove(chave, out _);
    }
}

// Leitura determinística e periódica do CI das PRs da esteira (#497, AD-163), sem sessão de agente: quem marca o ritmo é o host. Só lê.
public interface ILeituraDoCiDasPrs
{
    // Cada mudança vai a aoMudar no instante em que o sinal é gravado, antes de qualquer outra consulta: uma falha mais adiante na
    // leitura não perde o que já mudou (a próxima leitura, com o mesmo sinal, não o devolveria de novo). O retorno repete as mudanças.
    Task<IReadOnlyList<MudancaDoSinalDoCi>> LerAsync(Action<MudancaDoSinalDoCi>? aoMudar = null,
        CancellationToken cancellationToken = default);
}

public sealed class LeituraDoCiDasPrs(
    IAutorizacaoPreviaRepository autorizacoes,
    IIssueDaEsteiraRepository issues,
    IAprovacaoDeAcaoRepository aprovacoes,
    IAcompanhamentoDeCiAppService ci,
    SinaisDoCiDasPrs sinais,
    IFilaDeTrabalho fila,
    IMutacoesDeCodigoAppService mutacoes,
    IRegistroDaEsteira? registro = null) : ILeituraDoCiDasPrs
{
    public async Task<IReadOnlyList<MudancaDoSinalDoCi>> LerAsync(Action<MudancaDoSinalDoCi>? aoMudar = null,
        CancellationToken cancellationToken = default)
    {
        var mudancas = new List<MudancaDoSinalDoCi>();
        var lidas = new HashSet<(string Alias, int Pr)>();
        // O verde confirmado antes e não gravado vai primeiro, no instante da confirmação: não depende do sinal desta leitura, nem de a PR
        // ainda estar aberta, nem de a leitura chegar até ela.
        await GravarVerdesAsync(cancellationToken);
        // A pausada também: pausar para a esteira, não a PR que já está na revisão humana, e o sinal dela não some na pausa.
        foreach (var autorizacao in await autorizacoes.ListarEmVigorAsync(cancellationToken))
        {
            var dono = new ProprietarioDaExecucao(autorizacao.CanalDoDono, autorizacao.IdDoDono);
            // As do dono que esta autorização acompanha, inclusive as entregues em revisão que uma troca deixou nas encerradas.
            var doProjeto = await EntregasHerdadas.AcompanhadasAsync(issues, autorizacoes, autorizacao, cancellationToken);
            foreach (var issue in doProjeto.Where(i => i.PullRequest is not null && Acompanhada(i)))
            {
                var pr = issue.PullRequest!.Value;
                if (sinais.Encerrada(issue.Alias, pr) || !lidas.Add((issue.Alias, pr))) continue;
                SituacaoDoCiDoPullRequestDto situacao;
                try
                {
                    situacao = await ci.ConsultarPullRequestAsync(new(dono.IdDoUsuario, pr, issue.Alias), cancellationToken);
                }
                catch (Exception) when (!cancellationToken.IsCancellationRequested)
                {
                    // Inclusive o tempo esgotado de uma consulta (TaskCanceledException): só o cancelamento da leitura a interrompe.
                    // O sinal de antes não vale mais: sem leitura, nada a mostrar até a próxima.
                    situacao = new SituacaoDoCiDoPullRequestDto { NumeroDoPr = pr };
                }
                // O que a resposta já diz de conclusivo vale antes de qualquer limite de taxa: a PR mesclada, fechada ou de fork sai da
                // leitura mesmo que só a consulta dos checks tenha sido limitada.
                if (situacao.PullRequest is { } lida && (lida.Estado != EstadoDoPullRequestDeCi.Aberto || lida.DeFork))
                {
                    sinais.Encerrar(issue.Alias, pr);
                    continue;
                }
                if (situacao.RepetirApos is not null)
                {
                    // Limite de taxa: o resto espera a próxima volta. Antes, o sinal que a PR relida desmente (outro head) deixa de valer.
                    if (situacao.PullRequest is { } relida && sinais.Obter(issue.Alias, pr) is { } visto &&
                        !string.Equals(visto.Head, relida.ShaDoHead, StringComparison.OrdinalIgnoreCase))
                        Registrar(dono, issue, pr, new(SinalDoCi.Indisponivel, "o CI do head atual da PR ainda não foi lido", fila.Agora)
                        {
                            Head = relida.ShaDoHead
                        }, mudancas, aoMudar);
                    return mudancas;
                }
                SinalDoCiDaPr atual;
                try
                {
                    atual = await SinalAsync(issue, situacao, cancellationToken);
                }
                catch (Exception) when (!cancellationToken.IsCancellationRequested)
                {
                    // O ledger desta PR não pôde ser lido: sem saber se o head é da esteira, nada a mostrar até a próxima leitura, e as
                    // outras PRs seguem.
                    atual = new(SinalDoCi.Indisponivel, "a PR não pôde ser conferida", fila.Agora) { Head = situacao.PullRequest?.ShaDoHead };
                }
                // O verde fica guardado antes de qualquer aviso, no instante da leitura: o aviso pode demorar, e o relógio de depois dele
                // não é o da confirmação.
                GuardarVerde(issue, pr, atual);
                Registrar(dono, issue, pr, atual, mudancas, aoMudar);
                await GravarVerdesAsync(cancellationToken);
            }
        }
        sinais.Manter(lidas);
        return mudancas;
    }

    private void Registrar(ProprietarioDaExecucao dono, IssueDaEsteira issue, int pr, SinalDoCiDaPr atual, List<MudancaDoSinalDoCi> mudancas,
        Action<MudancaDoSinalDoCi>? aoMudar)
    {
        var (mudou, anterior) = sinais.Registrar(issue.Alias, pr, atual);
        if (!mudou) return;
        var mudanca = new MudancaDoSinalDoCi(dono, issue.Alias, issue.Issue, pr, anterior, atual);
        mudancas.Add(mudanca);
        aoMudar?.Invoke(mudanca);
    }

    // O verde confirmado no head da esteira vai ao ledger para o relatório da operação (#478, AD-153), no instante da primeira confirmação
    // e uma vez por head. O instante é o da leitura (atual.Desde) ou, se o mesmo verde no mesmo head já tinha sido lido, o da primeira
    // leitura dele: a reconsulta não o troca. Fica pendente no host até ser gravado; sem gravar, a leitura segue, e a próxima o tenta de
    // novo com o mesmo instante, antes de qualquer consulta.
    private void GuardarVerde(IssueDaEsteira issue, int pr, SinalDoCiDaPr atual)
    {
        if (registro is null || atual is not { Sinal: SinalDoCi.Verde, Head: { } head }) return;
        var quando = sinais.Obter(issue.Alias, pr) is { Sinal: SinalDoCi.Verde } visto && Igual(visto.Head, head) &&
                     visto.Descricao == atual.Descricao ? visto.Desde : atual.Desde;
        sinais.GuardarVerde(issue, pr, head, quando);
    }

    private async Task GravarVerdesAsync(CancellationToken cancellationToken)
    {
        if (registro is null) return;
        foreach (var (alias, pr, head, issue, quando) in sinais.VerdesPorGravar())
        {
            try
            {
                await registro.RegistrarCiVerdeAsync(issue, pr, head, quando, cancellationToken);
            }
            catch (ArgumentException)
            {
                // Recusada por inválida, nunca seria gravada.
            }
            catch (Exception) when (!cancellationToken.IsCancellationRequested)
            {
                continue;
            }
            sinais.VerdeGravado(alias, pr, head);
        }
    }

    // A entregue fica em revisão humana até a PR ser mesclada ou fechada, por mais que demore: é a leitura que a encerra, não o tempo.
    private static bool Acompanhada(IssueDaEsteira issue) =>
        issue.Estado is EstadoDaIssueDaEsteira.Entregue or EstadoDaIssueDaEsteira.EmAndamento or EstadoDaIssueDaEsteira.AguardandoPessoa;

    // O sinal só vale para o head que a esteira publicou: commit de outro autor na PR não é mostrado como o CI desta entrega.
    private async Task<SinalDoCiDaPr> SinalAsync(IssueDaEsteira issue, SituacaoDoCiDoPullRequestDto situacao,
        CancellationToken cancellationToken)
    {
        if (situacao.PullRequest is not { } lida) return new(SinalDoCi.Indisponivel, "a PR não pôde ser lida", fila.Agora);
        // Todas as vezes da Issue nesta PR: a correção devolvida pela revisão (#240, AD-165) avança a branch que outra vez publicou.
        var vezes = await ContinuacaoDaPr.VezesAsync(issues, issue.Alias, issue.Issue, issue.PullRequest!.Value, cancellationToken);
        var ledger = await ContinuacaoDaPr.LedgerAsync(aprovacoes, vezes.Any(v => v.Id == issue.Id) ? vezes : [issue, .. vezes], issue.Alias,
            cancellationToken);
        if (!Igual(await PublicadoAsync(ledger, lida.ShaDoHead, cancellationToken), lida.ShaDoHead))
            return new(SinalDoCi.Indisponivel, "a PR tem commits que não são da esteira", fila.Agora) { Head = lida.ShaDoHead };
        var sinal = ClassificacaoDoCi.De(situacao.Check?.Estado, situacao.Check?.Completo == true);
        return new(sinal, ClassificacaoDoCi.Texto(sinal), fila.Agora) { Head = lida.ShaDoHead };
    }

    // A mesma cadeia que o encaminhamento confere (#416, AD-144): sem o head lido nela, as publicações e os avanços incertos que levariam
    // a ele só contam com a prova do efeito no provedor (a branch remota exatamente no commit aprovado). O head da PR, sozinho, não prova
    // nada: o SHA lido só é comparado com o fim da cadeia.
    private async Task<string?> PublicadoAsync(IReadOnlyList<AprovacaoDeAcao> ledger, string head, CancellationToken cancellationToken)
    {
        var publicado = CadeiaDePublicacao.HeadDaPr(ledger);
        if (Igual(publicado, head)) return publicado;
        var confirmadas = new HashSet<Guid>();
        foreach (var incerta in ledger.Where(a => a.Estado == EstadoDaAprovacaoDeAcao.Incerto &&
                                                  (a.Acao == CatalogoDeAcoes.PublicarBranch.Nome || a.Acao == CatalogoDeAcoes.AtualizarBranch.Nome) &&
                                                  Igual(PayloadDaAcao.Parametro(a.Payload, "commit"), head)))
        {
            try
            {
                if (await mutacoes.EfeitoConfirmadoAsync(incerta, cancellationToken) == true) confirmadas.Add(incerta.Id);
            }
            catch (Exception falha) when (falha is not OperationCanceledException)
            {
                // Sem a prova, o avanço continua sem contar: nada a mostrar até a próxima leitura.
            }
        }
        return confirmadas.Count == 0 ? publicado : CadeiaDePublicacao.HeadDaPr(ledger, confirmadas);
    }

    private static bool Igual(string? a, string? b) => a is not null && string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
}

// As Issues do projeto que a autorização em vigor acompanha na leitura do CI e na consulta (#497, AD-163), sempre do mesmo dono: as
// dela e, de autorizações já encerradas do mesmo dono, as entregues com PR. A troca não transfere a entregue (Transferir exclui
// entregues), mas a revisão humana dela continua, e ela segue à vista sem mudar de autorização. A permanente acompanha o projeto do dono
// inteiro, como antes; a Issue de outro dono nunca entra.
public static class EntregasHerdadas
{
    public static async Task<IReadOnlyList<IssueDaEsteira>> AcompanhadasAsync(IIssueDaEsteiraRepository issues,
        IAutorizacaoPreviaRepository autorizacoes, AutorizacaoPrevia emVigor, CancellationToken cancellationToken)
    {
        if (!EmVigor(emVigor)) return [];
        var doDono = new Dictionary<Guid, bool> { [emVigor.Id] = true };
        var acompanhadas = new List<IssueDaEsteira>();
        foreach (var issue in await issues.ListarDoProjetoAsync(emVigor.Alias ?? "", cancellationToken))
        {
            if (issue.IdAutorizacao != emVigor.Id && !emVigor.EhPermanente && !Entregue(issue)) continue;
            if (!doDono.TryGetValue(issue.IdAutorizacao, out var acompanha))
                doDono[issue.IdAutorizacao] = acompanha = await autorizacoes.ObterPorIdAsync(issue.IdAutorizacao, cancellationToken) is { } origem &&
                    origem.CanalDoDono == emVigor.CanalDoDono && origem.IdDoDono == emVigor.IdDoDono && (emVigor.EhPermanente || !EmVigor(origem));
            if (acompanha) acompanhadas.Add(issue);
        }
        return acompanhadas;
    }

    // Só as herdadas: entregues com PR de outra autorização (encerrada) do mesmo dono.
    public static async Task<IReadOnlyList<IssueDaEsteira>> ListarAsync(IIssueDaEsteiraRepository issues,
        IAutorizacaoPreviaRepository autorizacoes, AutorizacaoPrevia emVigor, CancellationToken cancellationToken) =>
        (await AcompanhadasAsync(issues, autorizacoes, emVigor, cancellationToken)).Where(i => i.IdAutorizacao != emVigor.Id && Entregue(i))
        .ToArray();

    private static bool Entregue(IssueDaEsteira issue) => issue is { Estado: EstadoDaIssueDaEsteira.Entregue, PullRequest: not null };

    private static bool EmVigor(AutorizacaoPrevia autorizacao) =>
        autorizacao.Estado is EstadoDaAutorizacaoPrevia.Ativa or EstadoDaAutorizacaoPrevia.Pausada;
}
