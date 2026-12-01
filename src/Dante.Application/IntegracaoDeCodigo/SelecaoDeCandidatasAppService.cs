namespace Dante.Application.IntegracaoDeCodigo;

// Seleção de candidatas da esteira (#346, Epic #334), sobre a porta neutra de código. Ordem fixa, toda ela de leitura:
// 1. política do alias, lida do host com hash (ausente: NaoConfigurado);
// 2. identidade de código do alias (cadastro + única conexão), conferida contra o repositório da política;
// 3. repositório no provedor: ID confirmado e SHA atual da branch padrão (a base de origem, nunca o checkout local);
// 4. Issues abertas com as labels exigidas; lista incompleta encerra como Incompleta, sem avaliar;
// 5. cada Issue nomeada, em ordem crescente de número, é relida sozinha (a lista só nomeia) e passa pelos gates:
//    labels, dependências declaradas, autorização humana pelo histórico de labels e dependências concluídas.
//
// Qualquer falha do provedor encerra a seleção inteira como Falhou (exceto NaoEncontrado de um item, que é fato sobre
// ele): pular uma Issue por erro transitório trocaria a ordem. Dados incompletos de uma Issue tornam a seleção
// Incompleta, sem próxima candidata.
public sealed class SelecaoDeCandidatasAppService(IPoliticasDaEsteira politicas, IRepositoriosDeCodigo repositorios,
    IProvedorDeCodigo provedor, TimeProvider? relogio = null) : ISelecaoDeCandidatasAppService
{
    private readonly TimeProvider relogio = relogio ?? TimeProvider.System;

    public async Task<SelecaoDeCandidatasDto> SelecionarAsync(string alias, CancellationToken cancellationToken = default)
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

            var lista = await provedor.ListarIssuesAbertasAsync(confirmado, politica.LabelsExigidas, cancellationToken);
            ExigirDoRepositorio(confirmado, lista.Repositorio);
            if (!lista.Completo)
                return Resultado(normalizado, SituacaoDaSelecao.Incompleta, politica, baseLida) with
                {
                    Mensagem = "A lista de Issues passou do limite de leitura; nenhuma Issue foi avaliada."
                };

            return await AvaliarAsync(normalizado, politica, baseLida, Nomeadas(confirmado, lista), cancellationToken);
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
        var repositorio = baseLida.Repositorio;
        var candidatas = new List<CandidataDaEsteiraDto>();
        var excluidas = new List<ExclusaoDaCandidataDto>();
        var dependencias = new Dictionary<int, IssueDeCodigoDto?>();
        var incompleta = false;

        foreach (var (nomeada, indice) in nomeadas.Select((n, i) => (n, i)))
        {
            if (indice >= politica.MaximoDeCandidatasAvaliadas)
            {
                excluidas.Add(new(nomeada.Numero, MotivoDaExclusaoDaCandidata.NaoAvaliada));
                incompleta = true;
                continue;
            }

            var atual = await Reler(repositorio, nomeada.Numero, cancellationToken);
            if (atual is not null && atual.IdNoProvedor != nomeada.IdNoProvedor)
                throw Inconsistente("A Issue relida tem outro identificador no provedor.");
            if (atual is not { EhPullRequest: false, Estado: EstadoDoItemDeCodigo.Aberto })
            {
                excluidas.Add(new(nomeada.Numero, MotivoDaExclusaoDaCandidata.MudouDuranteALeitura));
                continue;
            }

            if (ElegibilidadeDaIssue.Labels(atual.Labels, politica) is { } motivoDeLabel)
            {
                excluidas.Add(new(atual.Numero, motivoDeLabel));
                continue;
            }

            var declaracao = DependenciasDaIssue.Extrair(atual.CorpoNaoConfiavel, repositorio.NomeCompleto, atual.Numero);
            if (MotivoDasDependencias(declaracao.Situacao) is { } motivoDeDependencia)
            {
                excluidas.Add(new(atual.Numero, motivoDeDependencia, declaracao.Referencia));
                continue;
            }

            var historico = await provedor.ObterHistoricoDeLabelsAsync(repositorio, atual.Numero, cancellationToken);
            if (historico.NumeroDaIssue != atual.Numero) throw Inconsistente("O histórico de labels é de outra Issue.");
            if (!historico.Completo)
            {
                excluidas.Add(new(atual.Numero, MotivoDaExclusaoDaCandidata.HistoricoIncompleto));
                incompleta = true;
                continue;
            }

            if (ElegibilidadeDaIssue.AutorizadaPorHumano(historico, politica) is not { } autorizadores)
            {
                excluidas.Add(new(atual.Numero, MotivoDaExclusaoDaCandidata.NaoAutorizadaPorHumano));
                continue;
            }

            var pendente = await PrimeiraDependenciaPendente(repositorio, declaracao.Numeros, dependencias, cancellationToken);
            if (pendente is { } bloqueio)
            {
                excluidas.Add(new(atual.Numero, bloqueio.Motivo, bloqueio.Numero));
                continue;
            }

            candidatas.Add(new CandidataDaEsteiraDto
            {
                Identidade = new IdentidadeDaCandidata(repositorio, atual.Numero, atual.IdNoProvedor, atual.AtualizadaEm,
                    baseLida.BranchPadrao, baseLida.ShaDaBranchPadrao, politica.Versao, politica.Hash),
                Titulo = atual.Titulo,
                UrlOficial = atual.UrlOficial,
                Labels = atual.Labels,
                Dependencias = declaracao.Numeros,
                AutorizadaPor = autorizadores
            });
        }

        return Resultado(alias, incompleta ? SituacaoDaSelecao.Incompleta : SituacaoDaSelecao.Concluida, politica, baseLida) with
        {
            Mensagem = incompleta ? "Parte das Issues não pôde ser avaliada por inteiro; nenhuma é a próxima." : null,
            Candidatas = candidatas,
            Excluidas = excluidas
        };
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
