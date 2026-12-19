namespace Dante.Application.IntegracaoDeCodigo;

// Seleção de candidatas da esteira (#346, Epic #334), sobre a porta neutra de código. Ordem fixa, toda ela de leitura:
// 1. política do alias, lida do host com hash (ausente: NaoConfigurado);
// 2. identidade de código do alias (cadastro + única conexão), conferida contra o repositório da política;
// 3. repositório no provedor: ID confirmado e SHA atual da branch padrão (a base de origem, nunca o checkout local);
// 4. Issues abertas com as labels exigidas; lista incompleta encerra como Incompleta, sem avaliar;
// 5. cada Issue nomeada, por prioridade da política e depois por número crescente, é relida sozinha (a lista só nomeia) e passa pelos gates:
//    labels, dependências declaradas, autorização humana pelo histórico de labels e dependências concluídas.
//
// Qualquer falha do provedor encerra a seleção inteira como Falhou (exceto NaoEncontrado de um item, que é fato sobre
// ele): pular uma Issue por erro transitório trocaria a ordem. Dados incompletos de uma Issue tornam a seleção
// Incompleta, sem próxima candidata.
public sealed class SelecaoDeCandidatasAppService(IPoliticasDaEsteira politicas, IRepositoriosDeCodigo repositorios,
    IProvedorDeCodigo provedor, TimeProvider? relogio = null) : ISelecaoDeCandidatasAppService
{
    private readonly TimeProvider relogio = relogio ?? TimeProvider.System;

    public Task<SelecaoDeCandidatasDto> SelecionarAsync(string alias, CancellationToken cancellationToken = default) =>
        LerAsync(alias, async (normalizado, politica, baseLida) =>
        {
            var confirmado = baseLida.Repositorio;
            var lista = await provedor.ListarIssuesAbertasAsync(confirmado, politica.LabelsExigidas, cancellationToken);
            ExigirDoRepositorio(confirmado, lista.Repositorio);
            if (!lista.Completo)
                return Resultado(normalizado, SituacaoDaSelecao.Incompleta, politica, baseLida) with
                {
                    Mensagem = "A lista de Issues passou do limite de leitura; nenhuma Issue foi avaliada."
                };

            // Prioridade da política, depois número (#369). A ordem vem da lista, e a Issue relida passa pelos mesmos gates.
            var ordenadas = Nomeadas(confirmado, lista).OrderBy(i => politica.OrdemDe(i.Labels)).ThenBy(i => i.Numero).ToArray();
            return await AvaliarAsync(normalizado, politica, baseLida, ordenadas, cancellationToken);
        }, cancellationToken);

    public Task<SelecaoDeCandidatasDto> ReavaliarAsync(string alias, int numero, CancellationToken cancellationToken = default) =>
        LerAsync(alias, async (normalizado, politica, baseLida) =>
        {
            CodigoValidator.ExigirNumero(numero, nameof(numero));
            var avaliacao = await AvaliarUmaAsync(politica, baseLida, numero, null, new Dictionary<int, IssueDeCodigoDto?>(),
                cancellationToken);
            return Resultado(normalizado, avaliacao.Incompleta ? SituacaoDaSelecao.Incompleta : SituacaoDaSelecao.Concluida,
                politica, baseLida) with
            {
                Mensagem = avaliacao.Incompleta ? "A Issue não pôde ser avaliada por inteiro." : null,
                Candidatas = avaliacao.Candidata is { } candidata ? [candidata] : [],
                Excluidas = avaliacao.Exclusao is { } exclusao ? [exclusao] : []
            };
        }, cancellationToken);

    // Passos 1 a 3 do comentário da classe, comuns à seleção e à reavaliação, e a tradução de toda falha em resultado.
    private async Task<SelecaoDeCandidatasDto> LerAsync(string alias,
        Func<string, PoliticaDaEsteira, RepositorioNoProvedorDto, Task<SelecaoDeCandidatasDto>> avaliar,
        CancellationToken cancellationToken)
    {
        string? normalizado = null;
        PoliticaDaEsteira? politica = null;
        RepositorioNoProvedorDto? baseLida = null;
        try
        {
            normalizado = CodigoValidator.ExigirAlias(alias?.Trim().ToLowerInvariant());
            politica = politicas.Obter(normalizado);
            var repositorio = repositorios.Resolver(normalizado);
            if (politica.Alias != repositorio.Alias
                || !string.Equals(politica.NomeCompleto, repositorio.NomeCompleto, StringComparison.OrdinalIgnoreCase))
                throw new FalhaNoProvedorDeCodigoException(MotivoDaFalhaDeCodigo.NaoAutorizado,
                    "A política da esteira é de outro repositório que não o cadastrado neste alias.");

            baseLida = await provedor.ObterRepositorioAsync(repositorio, cancellationToken);
            var confirmado = baseLida.Repositorio;
            if (!repositorio.Corresponde(confirmado) || confirmado.IdNoProvedor is null)
                throw Inconsistente("O provedor devolveu outro repositório.");

            return await avaliar(normalizado, politica, baseLida);
        }
        catch (FalhaNoProvedorDeCodigoException ex)
        {
            return Resultado(normalizado ?? "@", SituacaoDaSelecao.Falhou, politica, baseLida) with
            {
                MotivoDaFalha = ex.Motivo,
                Mensagem = ex.Message,
                RepetirApos = ex.RepetirApos
            };
        }
        catch (ArgumentException)
        {
            // Entrada inválida ou dado do provedor que não forma um contrato válido: nunca vira candidata.
            return Resultado(normalizado ?? "@", SituacaoDaSelecao.Falhou, politica, baseLida) with
            {
                MotivoDaFalha = normalizado is null ? MotivoDaFalhaDeCodigo.NaoConfigurado : MotivoDaFalhaDeCodigo.Inconsistente,
                Mensagem = normalizado is null ? "Alias de repositório inválido." : "O provedor devolveu dados inválidos."
            };
        }
    }

    private async Task<SelecaoDeCandidatasDto> AvaliarAsync(string alias, PoliticaDaEsteira politica,
        RepositorioNoProvedorDto baseLida, IReadOnlyList<IssueDeCodigoDto> nomeadas, CancellationToken cancellationToken)
    {
        var candidatas = new List<CandidataDaEsteiraDto>();
        var excluidas = new List<ExclusaoDaCandidataDto>();
        var bloqueadas = new Dictionary<int, IReadOnlyList<int>>();
        var dependencias = new Dictionary<int, IssueDeCodigoDto?>();
        // Issues que a própria declaração de dependências exclui (qualquer motivo do passo de dependências: sem declaração
        // utilizável, externa, demais, autodependência, ambígua) e Issues listadas que a releitura não encontrou: impedem quem depende delas na contagem do desempate. Ficam fora do cache de dependências, que
        // só decide elegibilidade: uma dependência já lida concluída continua valendo para as demais Issues da seleção.
        var impedidas = new HashSet<int>();
        var incompleta = false;

        foreach (var (nomeada, indice) in nomeadas.Select((n, i) => (n, i)))
        {
            if (indice >= politica.MaximoDeCandidatasAvaliadas)
            {
                excluidas.Add(new(nomeada.Numero, MotivoDaExclusaoDaCandidata.NaoAvaliada));
                incompleta = true;
                continue;
            }

            var avaliacao = await AvaliarUmaAsync(politica, baseLida, nomeada.Numero, nomeada.IdNoProvedor, dependencias,
                cancellationToken);
            incompleta |= avaliacao.Incompleta;
            if (avaliacao.Candidata is { } candidata) candidatas.Add(candidata);
            if (avaliacao.Exclusao is { } exclusao)
            {
                excluidas.Add(exclusao);
                if (avaliacao.Impedida) impedidas.Add(exclusao.Numero);
            }
            if (avaliacao.Bloqueada is { } declaradas) bloqueadas[nomeada.Numero] = declaradas;
        }

        return Resultado(alias, incompleta ? SituacaoDaSelecao.Incompleta : SituacaoDaSelecao.Concluida, politica, baseLida) with
        {
            Mensagem = incompleta ? "Parte das Issues não pôde ser avaliada por inteiro; nenhuma é a próxima." : null,
            Candidatas = candidatas,
            Excluidas = excluidas,
            Bloqueadas = bloqueadas,
            // O que se leu e não se encontrou nesta seleção e as Issues que a própria declaração exclui: quem depende disso,
            // direta ou indiretamente, nunca fica livre.
            Ilegiveis = dependencias.Where(d => d.Value is null).Select(d => d.Key).Union(impedidas).Order().ToArray()
        };
    }

    // Bloqueada: as dependências declaradas da Issue autorizada que só espera dependência. Impedida: a Issue nunca fica livre
    // pelo que esta seleção leu, porque a releitura deu NaoEncontrado ou a própria declaração de dependências a exclui; é a
    // mesma decisão que a exclui, não uma lista de motivos à parte.
    private sealed record Avaliacao(CandidataDaEsteiraDto? Candidata, ExclusaoDaCandidataDto? Exclusao, bool Incompleta,
        IReadOnlyList<int>? Bloqueada = null, bool Impedida = false);

    // Uma Issue relida sozinha e passada pelos gates, em ordem. idEsperado é o ID que a lista nomeou (nulo na reavaliação
    // de uma Issue só): relida com outro ID, a resposta é incoerente.
    private async Task<Avaliacao> AvaliarUmaAsync(PoliticaDaEsteira politica, RepositorioNoProvedorDto baseLida, int numero,
        long? idEsperado, Dictionary<int, IssueDeCodigoDto?> dependencias, CancellationToken cancellationToken)
    {
        var repositorio = baseLida.Repositorio;
        var atual = await Reler(repositorio, numero, cancellationToken);
        if (atual is not null && idEsperado is { } id && atual.IdNoProvedor != id)
            throw Inconsistente("A Issue relida tem outro identificador no provedor.");
        if (atual is null)
            // Listada e não encontrada na releitura: entra nas ilegíveis da contagem, sem nova leitura, mas não toca o cache de
            // dependências; a elegibilidade de quem a declara segue a leitura da dependência, como antes. Uma Issue relida já
            // concluída não entra aqui.
            return new(null, new(numero, MotivoDaExclusaoDaCandidata.MudouDuranteALeitura), false, Impedida: true);
        if (atual is not { EhPullRequest: false, Estado: EstadoDoItemDeCodigo.Aberto })
            return new(null, new(numero, MotivoDaExclusaoDaCandidata.MudouDuranteALeitura), false);

        if (ElegibilidadeDaIssue.Labels(atual.Labels, politica) is { } motivoDeLabel)
            return new(null, new(atual.Numero, motivoDeLabel), false);

        var declaracao = DependenciasDaIssue.Extrair(atual.CorpoNaoConfiavel, repositorio.NomeCompleto, atual.Numero);
        if (MotivoDasDependencias(declaracao.Situacao) is { } motivoDeDependencia)
            // Toda exclusão pela declaração impede quem depende desta Issue na contagem do desempate.
            return new(null, new(atual.Numero, motivoDeDependencia, declaracao.Referencia), false, Impedida: true);

        var historico = await provedor.ObterHistoricoDeLabelsAsync(repositorio, atual.Numero, cancellationToken);
        if (historico.NumeroDaIssue != atual.Numero) throw Inconsistente("O histórico de labels é de outra Issue.");
        if (!historico.Completo)
            return new(null, new(atual.Numero, MotivoDaExclusaoDaCandidata.HistoricoIncompleto), true);

        // Recusa nula com autorizadores nulos não acontece; se acontecesse, continuaria não autorizando.
        var (autorizadores, recusa) = ElegibilidadeDaIssue.AutorizadaPorHumano(historico, politica);
        if (recusa is not null || autorizadores is null)
            return new(null, new(atual.Numero, recusa ?? MotivoDaExclusaoDaCandidata.NaoAutorizadaPorHumano), false);

        var pendente = await PrimeiraDependenciaPendente(repositorio, declaracao.Numeros, dependencias, cancellationToken);
        if (pendente is { } bloqueio)
            // Com uma dependência ilegível, continua no mapa: a contagem a vê impedida e propaga o impedimento a quem depende dela.
            return new(null, new(atual.Numero, bloqueio.Motivo, bloqueio.Numero), false, declaracao.Numeros);

        return new(new CandidataDaEsteiraDto
        {
            Identidade = new IdentidadeDaCandidata(repositorio, atual.Numero, atual.IdNoProvedor, atual.AtualizadaEm,
                baseLida.BranchPadrao, baseLida.ShaDaBranchPadrao, politica.Versao, politica.Hash),
            Titulo = atual.Titulo,
            UrlOficial = atual.UrlOficial,
            Labels = atual.Labels,
            Dependencias = declaracao.Numeros,
            AutorizadaPor = autorizadores,
            ProntaDesde = ElegibilidadeDaIssue.ProntaDesde(historico)
        }, null, false);
    }

    // Só Issues (a lista do provedor traz PRs), uma por número, em ordem crescente. O mesmo número com outro ID no
    // provedor é resposta incoerente, nunca deduplicação silenciosa.
    private static IReadOnlyList<IssueDeCodigoDto> Nomeadas(RepositorioDeCodigo repositorio, ListaDeIssuesDeCodigoDto lista)
    {
        var porNumero = new SortedDictionary<int, IssueDeCodigoDto>();
        foreach (var item in lista.Itens)
        {
            ExigirDoRepositorio(repositorio, item.Repositorio);
            if (item.EhPullRequest) continue;
            if (porNumero.TryGetValue(item.Numero, out var anterior) && anterior.IdNoProvedor != item.IdNoProvedor)
                throw Inconsistente("A lista de Issues trouxe o mesmo número com identificadores diferentes.");
            porNumero.TryAdd(item.Numero, item);
        }

        return porNumero.Values.ToArray();
    }

    private async Task<IssueDeCodigoDto?> Reler(RepositorioDeCodigo repositorio, int numero, CancellationToken cancellationToken)
    {
        try
        {
            var issue = await provedor.ObterIssueAsync(repositorio, numero, cancellationToken);
            ExigirDoRepositorio(repositorio, issue.Repositorio);
            return issue.Numero == numero ? issue : throw Inconsistente("O provedor devolveu outra Issue.");
        }
        catch (FalhaNoProvedorDeCodigoException ex) when (ex.Motivo == MotivoDaFalhaDeCodigo.NaoEncontrado)
        {
            return null;
        }
    }

    // A primeira dependência (em ordem) que não está concluída: Issue fechada como concluída ou PR mesclado. Uma
    // dependência lida numa seleção vale para todas as Issues dessa mesma seleção.
    private async Task<(MotivoDaExclusaoDaCandidata Motivo, int Numero)?> PrimeiraDependenciaPendente(
        RepositorioDeCodigo repositorio, IReadOnlyList<int> numeros, Dictionary<int, IssueDeCodigoDto?> lidas,
        CancellationToken cancellationToken)
    {
        foreach (var numero in numeros)
        {
            if (!lidas.TryGetValue(numero, out var dependencia))
                lidas[numero] = dependencia = await Reler(repositorio, numero, cancellationToken);
            if (dependencia is null) return (MotivoDaExclusaoDaCandidata.DependenciaNaoEncontrada, numero);
            if (dependencia.Estado != EstadoDoItemDeCodigo.Concluido)
                return (MotivoDaExclusaoDaCandidata.DependenciaNaoConcluida, numero);
        }

        return null;
    }

    private static MotivoDaExclusaoDaCandidata? MotivoDasDependencias(SituacaoDasDependencias situacao) => situacao switch
    {
        SituacaoDasDependencias.Nenhuma or SituacaoDasDependencias.Declaradas => null,
        SituacaoDasDependencias.NaoDeclaradas => MotivoDaExclusaoDaCandidata.DependenciasNaoDeclaradas,
        SituacaoDasDependencias.Externas => MotivoDaExclusaoDaCandidata.DependenciaExterna,
        SituacaoDasDependencias.Demais => MotivoDaExclusaoDaCandidata.DependenciasDemais,
        SituacaoDasDependencias.AutoDependencia => MotivoDaExclusaoDaCandidata.AutoDependencia,
        _ => MotivoDaExclusaoDaCandidata.DependenciasAmbiguas
    };

    private static void ExigirDoRepositorio(RepositorioDeCodigo esperado, RepositorioDeCodigo observado)
    {
        if (!esperado.Corresponde(observado) || observado.IdNoProvedor != esperado.IdNoProvedor)
            throw Inconsistente("O provedor devolveu dado de outro repositório.");
    }

    private SelecaoDeCandidatasDto Resultado(string alias, SituacaoDaSelecao situacao, PoliticaDaEsteira? politica,
        RepositorioNoProvedorDto? baseLida) => new()
    {
        Alias = alias,
        Situacao = situacao,
        ObtidaEm = relogio.GetUtcNow(),
        Base = baseLida,
        VersaoDaPolitica = politica?.Versao,
        HashDaPolitica = politica?.Hash
    };

    private static FalhaNoProvedorDeCodigoException Inconsistente(string mensagem) =>
        new(MotivoDaFalhaDeCodigo.Inconsistente, mensagem + " A seleção foi descartada.");
}
