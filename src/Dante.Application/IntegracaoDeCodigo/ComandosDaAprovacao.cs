using System.Globalization;
using System.Text.Json;
using Dante.Application.Execucoes;
using Dante.Domain.Execucoes;

namespace Dante.Application.IntegracaoDeCodigo;

// Comando de mutação a partir de uma aprovação gravada (#350): exatamente os parâmetros do payload, com a autorização
// (ID e hash) do pedido. O repositório é o confirmado no provedor e precisa ser o do payload (alias e ID).
public static class ComandosDaAprovacao
{
    public static DefinicaoDeAcao Acao(OperacaoDeEscritaDeCodigo operacao) => operacao switch
    {
        OperacaoDeEscritaDeCodigo.ReivindicarIssue => CatalogoDeAcoes.ReivindicarIssue,
        OperacaoDeEscritaDeCodigo.PublicarBranch => CatalogoDeAcoes.PublicarBranch,
        OperacaoDeEscritaDeCodigo.AbrirPullRequest => CatalogoDeAcoes.AbrirPullRequest,
        OperacaoDeEscritaDeCodigo.ComentarRevisao => CatalogoDeAcoes.ComentarRevisao,
        OperacaoDeEscritaDeCodigo.EncaminharParaRevisao => CatalogoDeAcoes.EncaminharParaRevisao,
        OperacaoDeEscritaDeCodigo.DispararCi => CatalogoDeAcoes.DispararCi,
        OperacaoDeEscritaDeCodigo.AtualizarBranch => CatalogoDeAcoes.AtualizarBranch,
        _ => throw new ArgumentOutOfRangeException(nameof(operacao))
    };

    public static ComandoDeMutacaoDeCodigo Montar(AprovacaoDeAcao aprovacao, RepositorioDeCodigo repositorio)
    {
        ArgumentNullException.ThrowIfNull(aprovacao);
        ArgumentNullException.ThrowIfNull(repositorio);
        string P(string nome) => PayloadDaAcao.Parametro(aprovacao.Payload, nome) ??
            throw new InvalidOperationException($"Pedido sem {nome}.");
        int I(string nome) => int.Parse(P(nome), NumberStyles.None, CultureInfo.InvariantCulture);
        long L(string nome) => long.Parse(P(nome), NumberStyles.None, CultureInfo.InvariantCulture);

        if (aprovacao.Alvo != repositorio.Alias || L("repositorio_id") != repositorio.IdNoProvedor)
            throw new InvalidOperationException("O repositório confirmado não é o do pedido.");
        var autorizacao = new AutorizacaoDeMutacao(aprovacao.Id, aprovacao.Hash);
        return aprovacao.Acao switch
        {
            "github.reivindicar_issue" => new ReivindicacaoDeIssue(repositorio, autorizacao, I("issue"), L("issue_id"),
                P("remover"), P("adicionar"), P("comentario"), P("base_branch"), P("base_sha"), I("politica_versao"),
                P("politica_hash")),
            "github.publicar_branch" => new PublicacaoDeBranch(repositorio, autorizacao, I("issue"), P("branch"), P("commit"),
                P("base"), P("base_branch"), I("commits"), I("arquivos")),
            "github.abrir_pull_request" => new AberturaDePullRequest(repositorio, autorizacao, I("issue"), L("issue_id"),
                P("branch"), P("commit"), P("base_branch"), P("titulo"), P("corpo")),
            "github.comentar_revisao" => new ComentarioDeRevisao(repositorio, autorizacao, I("pull_request"),
                L("pull_request_id"), P("head"), P("corpo")),
            "github.encaminhar_para_revisao" => new EncaminhamentoParaRevisao(repositorio, autorizacao, I("issue"),
                L("issue_id"), I("pull_request"), L("pull_request_id"), P("head"), P("remover"), P("adicionar"),
                P("comentario")),
            "github.disparar_ci" => new DisparoDeCiDoPullRequest(repositorio, autorizacao, I("pull_request"), L("pull_request_id"),
                P("branch"), P("head"), P("workflow")),
            "github.atualizar_branch" => new AtualizacaoDeBranch(repositorio, autorizacao, I("issue"), I("pull_request"),
                L("pull_request_id"), P("branch"), P("head"), P("commit"), P("base"), P("base_branch"), I("commits"),
                I("arquivos")),
            _ => throw new InvalidOperationException("Ação fora das mutações de código.")
        };
    }

    // Todos os parâmetros do payload gravado, para a comparação exata com os do comando.
    internal static IReadOnlyDictionary<string, string>? ParametrosDoPayload(string payload)
    {
        using var documento = JsonDocument.Parse(payload);
        if (!documento.RootElement.TryGetProperty("parametros", out var parametros) ||
            parametros.ValueKind != JsonValueKind.Object)
            return null;
        var valores = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var parametro in parametros.EnumerateObject())
        {
            if (parametro.Value.ValueKind != JsonValueKind.String) return null;
            valores[parametro.Name] = parametro.Value.GetString()!;
        }
        return valores;
    }
}

// Conferência da autorização de uma mutação no ledger (#350), chamada pelo adapter de escrita antes de qualquer rede.
public sealed class ConferenciaDeMutacaoAutorizada(IAprovacaoDeAcaoRepository aprovacoes) : IConferenciaDeMutacaoAutorizada
{
    public const string NaoAutorizada = "A mutação não corresponde a uma ação aprovada em execução; nada foi escrito.";

    public async Task<string?> ConferirAsync(ComandoDeMutacaoDeCodigo comando, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(comando);
        var acao = ComandosDaAprovacao.Acao(comando.Operacao);
        var aprovacao = await aprovacoes.ObterPorIdAsync(comando.Autorizacao.IdAprovacao, cancellationToken);
        if (aprovacao is not { Estado: EstadoDaAprovacaoDeAcao.EmExecucao } || aprovacao.Acao != acao.Nome ||
            aprovacao.Hash != comando.Autorizacao.Hash || aprovacao.Alvo != comando.Repositorio.Alias ||
            HashDosBytes(aprovacao.Payload) != aprovacao.Hash)
            return NaoAutorizada;
        var gravados = ComandosDaAprovacao.ParametrosDoPayload(aprovacao.Payload);
        var pedidos = comando.Parametros();
        return gravados is not null && gravados.Count == pedidos.Count &&
               pedidos.All(p => gravados.TryGetValue(p.Key, out var valor) && valor == p.Value)
            ? null
            : NaoAutorizada;
    }

    // O hash do payload gravado é recalculado (como o banco faz): uma linha adulterada não autoriza.
    private static string HashDosBytes(string payload) => Convert.ToHexStringLower(
        System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(payload)));
}

// Estado real de uma mutação que ficou Incerta (#350): o alvo relido no provedor, só por leitura, para as ações do provedor de código.
public sealed class ObservadorDasMutacoesDeCodigo(IRepositoriosDeCodigo? repositorios, IMutacoesDeCodigo? mutacoes)
    : IObservadorDeAcaoProtegida
{
    public IReadOnlyCollection<DefinicaoDeAcao> Acoes => CatalogoDeAcoes.DoProvedorDeCodigo;

    public async Task<string?> ObservarAsync(AprovacaoDeAcao aprovacao, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(aprovacao);
        if (repositorios is null || mutacoes is null || aprovacao.Alvo is not { } alias ||
            !CatalogoDeAcoes.DoProvedorDeCodigo.Any(a => a.Nome == aprovacao.Acao) ||
            PayloadDaAcao.Parametro(aprovacao.Payload, "repositorio_id") is not { } id ||
            !long.TryParse(id, NumberStyles.None, CultureInfo.InvariantCulture, out var idDoRepositorio))
            return null;
        var repositorio = repositorios.Resolver(alias).Confirmado(idDoRepositorio);
        return await mutacoes.ObservarAsync(ComandosDaAprovacao.Montar(aprovacao, repositorio), cancellationToken);
    }
}
