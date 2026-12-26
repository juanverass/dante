using System.Globalization;
using System.Net;
using System.Text.Json;
using Dante.Application.IntegracaoDeCi;
using Dante.Application.IntegracaoDeCodigo;
using Dante.Infrastructure.Contextos;
using Dante.Infrastructure.IntegracaoDeCi;

namespace Dante.Infrastructure.IntegracaoDeCodigo;

// Primeiro provedor da porta de código (#346): GitHub pela API REST, somente leitura, autenticado como instalação de
// GitHub App dedicada. Reaproveita o transporte da AD-76 (ClienteDaApiDoGitHub: só GET, timeout, repetição com backoff
// e jitter de timeout, rede, 5xx e limite de taxa, 403 de limite separado do 403 de permissão, sem seguir redirect),
// mas é uma porta separada da de CI, com conexões, credencial e erros próprios.
//
// Toda chamada passa pela mesma porta de entrada, sem rede até o fim:
// 1. a conexão está configurada no host, é exatamente a configurada e libera o alias (ConexoesDeCodigoAutorizadas);
// 2. o alias está no cadastro (AD-07) com o mesmo dono/repositorio pedido;
// 3. a chave da App é lida do binding do host só então, e vira um token de instalação só de leitura e só deste
//    repositório (TokensDeInstalacaoDoGitHubApp), que vai apenas no cabeçalho da API.
// Respostas são conferidas contra a identidade pedida; o que não confere é recusado inteiro como Inconsistente.
internal sealed class ProvedorDeCodigoGitHub(ConexoesDeCodigoAutorizadas conexoes, RepositoryRegistry cadastro,
    ClienteDaApiDoGitHub api, TokensDeInstalacaoDoGitHubApp tokens, PoliticaDeLeituraDeCodigo politica, TimeProvider relogio)
    : IProvedorDeCodigo
{
    // Uma página de 100 Issues com corpos no limite do GitHub cabe com folga; mais que isso é recusado sem ser lido.
    internal const int TamanhoMaximoDoJson = 16 * 1024 * 1024;

    private readonly PoliticaDeLeituraDeCodigo politica = politica.Validada();

    public async Task<RepositorioNoProvedorDto> ObterRepositorioAsync(RepositorioDeCodigo repositorio,
        CancellationToken cancellationToken = default)
    {
        var acesso = await AutorizarAsync(repositorio, cancellationToken);
        var (dados, _) = await ObterJsonAsync(acesso, acesso.Caminho, Rota.Repositorio, cancellationToken);
        var (confirmado, branch) = MapeamentoDeCodigoDoGitHub.Repositorio(repositorio, dados);
        var (referencia, _) = await ObterJsonAsync(acesso, $"{acesso.Caminho}/git/ref/heads/{Segmentos(branch)}", Rota.Repositorio,
            cancellationToken);
        return new RepositorioNoProvedorDto(confirmado, branch, MapeamentoDeCodigoDoGitHub.ShaDaBranch(branch, referencia),
            relogio.GetUtcNow());
    }

    public async Task<ListaDeIssuesDeCodigoDto> ListarIssuesAbertasAsync(RepositorioDeCodigo repositorio,
        IReadOnlyCollection<string> comLabels, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(comLabels);
        var confirmado = ExigirConfirmado(repositorio);
        var labels = comLabels.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        if (labels.Any(l => string.IsNullOrWhiteSpace(l) || l.Contains(',') || l.Length > 100))
            throw new ArgumentException("Label de filtro vazia, longa demais ou com vírgula.", nameof(comLabels));
        var acesso = await AutorizarAsync(confirmado, cancellationToken);
        var filtro = labels.Length == 0 ? string.Empty : "&labels=" + string.Join(',', labels.Select(Uri.EscapeDataString));
        var (itens, completo) = await ListarAsync(acesso,
            $"{acesso.Caminho}/issues?state=open{filtro}&sort=created&direction=asc", politica.PaginasMaximasDeIssues,
            cancellationToken);

        var issues = itens.Select(i => MapeamentoDeCodigoDoGitHub.Issue(confirmado, i)).ToArray();
        if (issues.Any(i => i.Estado != EstadoDoItemDeCodigo.Aberto))
            throw MapeamentoDeCodigoDoGitHub.Inconsistente("O GitHub devolveu item fechado numa lista de abertos.");
        // A paginação por página pode repetir um item que mudou de posição entre duas páginas: o mesmo número com o
        // mesmo ID conta uma vez; com outro ID a lista é incoerente.
        if (issues.GroupBy(i => i.Numero).Any(g => g.Select(i => i.IdNoProvedor).Distinct().Count() > 1))
            throw MapeamentoDeCodigoDoGitHub.Inconsistente("O GitHub devolveu o mesmo número com identificadores diferentes.");
        return new ListaDeIssuesDeCodigoDto
        {
            Repositorio = confirmado,
            Completo = completo,
            ObtidaEm = relogio.GetUtcNow(),
            Itens = issues.DistinctBy(i => i.Numero).ToArray()
        };
    }

    public async Task<IssueDeCodigoDto> ObterIssueAsync(RepositorioDeCodigo repositorio, int numero,
        CancellationToken cancellationToken = default)
    {
        var confirmado = ExigirConfirmado(repositorio);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(numero);
        var acesso = await AutorizarAsync(confirmado, cancellationToken);
        var (dados, _) = await ObterJsonAsync(acesso, $"{acesso.Caminho}/issues/{numero}", Rota.Item, cancellationToken);
        var issue = MapeamentoDeCodigoDoGitHub.Issue(confirmado, dados);
        return issue.Numero == numero
            ? issue
            : throw MapeamentoDeCodigoDoGitHub.Inconsistente("O GitHub devolveu outra Issue que não a pedida.");
    }

    public async Task<HistoricoDeLabelsDto> ObterHistoricoDeLabelsAsync(RepositorioDeCodigo repositorio, int numero,
        CancellationToken cancellationToken = default)
    {
        var confirmado = ExigirConfirmado(repositorio);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(numero);
        var acesso = await AutorizarAsync(confirmado, cancellationToken);
        var (eventos, completo) = await ListarAsync(acesso, $"{acesso.Caminho}/issues/{numero}/events",
            politica.PaginasMaximasDeEventos, cancellationToken, Rota.Item);
        var deLabel = eventos.Select(MapeamentoDeCodigoDoGitHub.EventoDeLabel).OfType<EventoDeLabelDto>().ToArray();
        if (deLabel.GroupBy(e => e.Id).Any(g => g.Count() > 1 && g.Distinct().Count() > 1))
            throw MapeamentoDeCodigoDoGitHub.Inconsistente("O GitHub devolveu o mesmo evento com conteúdos diferentes.");
        return new HistoricoDeLabelsDto
        {
            NumeroDaIssue = numero,
            Completo = completo,
            Eventos = deLabel.DistinctBy(e => e.Id).OrderBy(e => e.Em).ThenBy(e => e.Id).ToArray()
        };
    }

    public async Task<string?> ObterShaDaBranchAsync(RepositorioDeCodigo repositorio, string branch,
        CancellationToken cancellationToken = default)
    {
        var confirmado = ExigirConfirmado(repositorio);
        var nome = RepositorioNoProvedorDto.ExigirBranch(branch);
        var acesso = await AutorizarAsync(confirmado, cancellationToken);
        try
        {
            var (referencia, _) = await ObterJsonAsync(acesso, $"{acesso.Caminho}/git/ref/heads/{Segmentos(nome)}", Rota.Item,
                cancellationToken);
            var sha = MapeamentoDeCodigoDoGitHub.ShaDaBranch(nome, referencia);
            return System.Text.RegularExpressions.Regex.IsMatch(sha, "^([0-9a-f]{40}|[0-9a-f]{64})$")
                ? sha
                : throw MapeamentoDeCodigoDoGitHub.Inconsistente("O GitHub devolveu um SHA de branch inválido.");
        }
        catch (FalhaNoProvedorDeCodigoException ex) when (ex.Motivo == MotivoDaFalhaDeCodigo.NaoEncontrado)
        {
            return null;
        }
    }

    internal static string Segmentos(string branch) => string.Join('/', branch.Split('/').Select(Uri.EscapeDataString));

    public async Task<PullRequestDeCodigoDto> ObterPullRequestAsync(RepositorioDeCodigo repositorio, int numero,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(repositorio);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(numero);
        var acesso = await AutorizarAsync(repositorio, cancellationToken);
        var (dados, _) = await ObterJsonAsync(acesso, $"{acesso.Caminho}/pulls/{numero}", Rota.Item, cancellationToken);
        return MapeamentoDeCodigoDoGitHub.PullRequest(repositorio, numero, dados);
    }

    public async Task<ListaDeRevisoesDto> ListarRevisoesAsync(RepositorioDeCodigo repositorio, int pullRequest,
        CancellationToken cancellationToken = default)
    {
        var confirmado = ExigirConfirmado(repositorio);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(pullRequest);
        var acesso = await AutorizarAsync(confirmado, cancellationToken);
        var (itens, completa) = await ListarAsync(acesso, $"{acesso.Caminho}/pulls/{pullRequest}/reviews",
            politica.PaginasMaximasDeEventos, cancellationToken, Rota.Item);
        var revisoes = itens.Select(MapeamentoDeCodigoDoGitHub.Revisao).ToArray();
        if (revisoes.GroupBy(r => r.Id).Any(g => g.Count() > 1 && g.Distinct().Count() > 1))
            throw MapeamentoDeCodigoDoGitHub.Inconsistente("O GitHub devolveu a mesma revisão com conteúdos diferentes.");
        return new ListaDeRevisoesDto(revisoes.DistinctBy(r => r.Id).ToArray(), completa);
    }

    // Portas 1 e 2 do comentário da classe, depois a chave e o token. Nada de rede antes da emissão do token.
    private async Task<Acesso> AutorizarAsync(RepositorioDeCodigo repositorio, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(repositorio);
        var conexao = conexoes.ExigirAutorizada(repositorio);
        if (cadastro.Get(repositorio.Alias)?.GitHub is not { } cadastrado
            || !string.Equals(cadastrado, repositorio.NomeCompleto, StringComparison.OrdinalIgnoreCase))
            throw new FalhaNoProvedorDeCodigoException(MotivoDaFalhaDeCodigo.NaoAutorizado,
                "O repositório não está cadastrado no D.A.N.T.E. com este nome no GitHub.");
        var token = await tokens.ObterAsync(conexao, () => conexoes.LerChavePrivada(conexao), repositorio, cancellationToken);
        var partes = repositorio.NomeCompleto.Split('/');
        return new Acesso(conexao, repositorio, token,
            $"repos/{Uri.EscapeDataString(partes[0])}/{Uri.EscapeDataString(partes[1])}");
    }

    private static RepositorioDeCodigo ExigirConfirmado(RepositorioDeCodigo repositorio)
    {
        ArgumentNullException.ThrowIfNull(repositorio);
        return repositorio.IdNoProvedor is not null
            ? repositorio
            : throw new ArgumentException("Leia o repositório no provedor antes de listar ou ler itens.", nameof(repositorio));
    }

    // Paginação até o limite. Completo só quando a última página foi lida: página cheia com rel="next" no limite é
    // resultado incompleto, nunca "não há mais".
    private async Task<(IReadOnlyList<JsonElement> Itens, bool Completo)> ListarAsync(Acesso acesso, string recurso,
        int paginasMaximas, CancellationToken cancellationToken, Rota rota = Rota.Lista)
    {
        var itens = new List<JsonElement>();
        var separador = recurso.Contains('?') ? '&' : '?';
        for (var pagina = 1; pagina <= paginasMaximas; pagina++)
        {
            var (corpo, haMais) = await ObterJsonAsync(acesso,
                $"{recurso}{separador}per_page={politica.ItensPorPagina}&page={pagina.ToString(CultureInfo.InvariantCulture)}",
                rota, cancellationToken);
            if (corpo.ValueKind != JsonValueKind.Array)
                throw MapeamentoDeCodigoDoGitHub.Inconsistente("Resposta do GitHub sem a lista esperada.");
            if (corpo.GetArrayLength() > politica.ItensPorPagina)
                throw MapeamentoDeCodigoDoGitHub.Inconsistente("O GitHub devolveu mais itens que o tamanho da página.");
            itens.AddRange(corpo.EnumerateArray());
            if (!haMais || corpo.GetArrayLength() < politica.ItensPorPagina) return (itens, true);
        }

        return (itens, false);
    }

    private async Task<(JsonElement Corpo, bool HaMais)> ObterJsonAsync(Acesso acesso, string recurso, Rota rota,
        CancellationToken cancellationToken)
    {
        try
        {
            return await api.ObterAsync(new Uri(ClienteDaApiDoGitHub.Base, recurso), acesso.Token, async (resposta, token) =>
            {
                if (!resposta.IsSuccessStatusCode) throw FalhaHttp(acesso, resposta.StatusCode, rota);
                var haMais = resposta.Headers.TryGetValues("Link", out var links)
                             && links.Any(l => l.Contains("rel=\"next\"", StringComparison.Ordinal));
                return (await LerJsonAsync(resposta, token), haMais);
            }, cancellationToken);
        }
        catch (FalhaNaConsultaDeCiException ex)
        {
            // O transporte é o da AD-76; a falha volta com o vocabulário e as mensagens desta porta.
            throw ex.Motivo switch
            {
                MotivoDaFalhaNaConsultaDeCi.LimiteDeTaxa => new FalhaNoProvedorDeCodigoException(MotivoDaFalhaDeCodigo.LimiteDeTaxa,
                    "O GitHub limitou a taxa de consultas; tente de novo mais tarde.", ex.RepetirApos),
                MotivoDaFalhaNaConsultaDeCi.Indisponivel => new FalhaNoProvedorDeCodigoException(MotivoDaFalhaDeCodigo.Indisponivel,
                    "O GitHub está indisponível ou não respondeu dentro do tempo limite.", ex.RepetirApos),
                _ => MapeamentoDeCodigoDoGitHub.Inconsistente("O GitHub respondeu de forma inesperada.")
            };
        }
    }

    private static async Task<JsonElement> LerJsonAsync(HttpResponseMessage resposta, CancellationToken cancellationToken)
    {
        if (resposta.Content.Headers.ContentLength > TamanhoMaximoDoJson) throw GrandeDemais();
        await using var fluxo = await resposta.Content.ReadAsStreamAsync(cancellationToken);
        using var buffer = new MemoryStream();
        var bloco = new byte[81920];
        int lidos;
        while ((lidos = await fluxo.ReadAsync(bloco, cancellationToken)) > 0)
        {
            if (buffer.Length + lidos > TamanhoMaximoDoJson) throw GrandeDemais();
            buffer.Write(bloco, 0, lidos);
        }

        try
        {
            using var documento = JsonDocument.Parse(buffer.ToArray(), new JsonDocumentOptions { MaxDepth = 32 });
            return documento.RootElement.Clone();
        }
        catch (JsonException)
        {
            throw MapeamentoDeCodigoDoGitHub.Inconsistente("O GitHub devolveu uma resposta que não é JSON válido.");
        }

        static FalhaNoProvedorDeCodigoException GrandeDemais() =>
            MapeamentoDeCodigoDoGitHub.Inconsistente("O GitHub devolveu uma resposta maior que o limite de leitura.");
    }

    // 401: o token foi recusado e sai do cache. 403 de permissão (o de limite de taxa o transporte já separou). 404 e
    // 410 são o item que não existe; o redirect de um item é Issue transferida (NaoEncontrado), o do repositório é
    // renomeação ou transferência (Inconsistente: o cadastro precisa ser atualizado).
    private FalhaNoProvedorDeCodigoException FalhaHttp(Acesso acesso, HttpStatusCode codigo, Rota rota)
    {
        if (codigo == HttpStatusCode.Unauthorized) tokens.Descartar(acesso.Conexao, acesso.Repositorio);
        return (int)codigo switch
        {
            401 => new(MotivoDaFalhaDeCodigo.NaoAutorizado, "O GitHub recusou a credencial da App."),
            403 => new(MotivoDaFalhaDeCodigo.SemPermissao, "A credencial da App não tem permissão de leitura para isto."),
            404 or 410 when rota != Rota.Repositorio => new(MotivoDaFalhaDeCodigo.NaoEncontrado,
                "O GitHub não encontrou o item neste repositório."),
            404 or 410 => new(MotivoDaFalhaDeCodigo.NaoEncontrado, "O GitHub não encontrou o repositório ou a branch padrão."),
            >= 300 and < 400 when rota == Rota.Item => new(MotivoDaFalhaDeCodigo.NaoEncontrado,
                "O item foi transferido para outro repositório."),
            >= 300 and < 400 => MapeamentoDeCodigoDoGitHub.Inconsistente(
                "O repositório mudou de nome ou de dono no GitHub; atualize o cadastro."),
            _ => new(MotivoDaFalhaDeCodigo.Indisponivel, "O GitHub recusou a consulta.")
        };
    }

    private enum Rota
    {
        Repositorio,
        Lista,
        Item
    }

    // O token nunca aparece em ToString (log, exceção, depuração).
    private sealed record Acesso(ConexaoDeAppDoGitHub Conexao, RepositorioDeCodigo Repositorio, string Token, string Caminho)
    {
        public override string ToString() => $"Acesso {{ Repositorio = {Repositorio.NomeCompleto} }}";
    }
}
