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

    public SinalDoCiDaPr? Obter(string alias, int pullRequest) => sinais.GetValueOrDefault((alias, pullRequest));

    public bool Encerrada(string alias, int pullRequest) => encerradas.ContainsKey((alias, pullRequest));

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

    internal void Encerrar(string alias, int pullRequest)
    {
        encerradas[(alias, pullRequest)] = 0;
        sinais.TryRemove((alias, pullRequest), out _);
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
    IMutacoesDeCodigoAppService mutacoes) : ILeituraDoCiDasPrs
{
    public async Task<IReadOnlyList<MudancaDoSinalDoCi>> LerAsync(Action<MudancaDoSinalDoCi>? aoMudar = null,
        CancellationToken cancellationToken = default)
    {
        var mudancas = new List<MudancaDoSinalDoCi>();
        var lidas = new HashSet<(string Alias, int Pr)>();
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
                Registrar(dono, issue, pr, atual, mudancas, aoMudar);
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

    // A entregue fica em revisão humana até a PR ser mesclada ou fechada, por mais que demore: é a leitura que a encerra, não o tempo.
    private static bool Acompanhada(IssueDaEsteira issue) =>
        issue.Estado is EstadoDaIssueDaEsteira.Entregue or EstadoDaIssueDaEsteira.EmAndamento or EstadoDaIssueDaEsteira.AguardandoPessoa;

    // O sinal só vale para o head que a esteira publicou: commit de outro autor na PR não é mostrado como o CI desta entrega.
    private async Task<SinalDoCiDaPr> SinalAsync(IssueDaEsteira issue, SituacaoDoCiDoPullRequestDto situacao,
        CancellationToken cancellationToken)
    {
        if (situacao.PullRequest is not { } lida) return new(SinalDoCi.Indisponivel, "a PR não pôde ser lida", fila.Agora);
        var ledger = (await aprovacoes.ListarDaExecucaoAsync(issue.IdExecucao, cancellationToken)).Where(a => a.Alvo == issue.Alias).ToArray();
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
