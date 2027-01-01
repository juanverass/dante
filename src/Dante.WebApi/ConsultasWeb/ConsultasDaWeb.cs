using System.Data.Common;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Dante.Application.Agentes;
using Dante.Application.Demandas;
using Dante.Application.Execucoes;
using Dante.Application.Grupos;
using Dante.Infrastructure.AcessoWeb;
using Dante.WebApi.EventosWeb;
using Microsoft.OpenApi;

namespace Dante.WebApi.ConsultasWeb;

// Consultas da interface web (#515, AD-137), todas GET sob /api/web/v1 e atrás da sessão do dono (AD-136), no mesmo ramo da
// ConfiguracaoDoAcessoWeb: sem sessão, 401 antes de chegar aqui.
//   GET projetos[?arquivados=]        GET projetos/{chave}      projetos operacionais do dono
//   GET equipes[?arquivados=]         GET equipes/{nome}        equipes (grupos de agentes) do cadastro do host
//   GET agentes[?arquivados=]         GET agentes/{handle}      agentes registrados do cadastro do host
//   GET demandas[?projeto=&estado=]   GET demandas/{codigo}     demandas do dono
//   GET execucoes[?todas=]            GET execucoes/{codigo}    execuções do dono, com as etapas no detalhe
//   GET aprovacoes                                              pedidos que esperam a decisão do dono
// Listagens aceitam limite (1 a 100, padrão 50) e cursor (o ProximoCursor da página anterior). Parâmetro desconhecido, repetido
// ou fora da forma: 400 com o nome dele e o que se espera; nada é ignorado. O dono vem só do vínculo do host (DonoDaWeb), nunca da
// requisição: recurso de outro dono é 404, como o inexistente. Só leitura pelos casos de uso da Application: nenhum processo de
// agente, nenhuma composição do Worker. Sem dono web, sem orquestração composta ou com o banco fora: 503, sem alternativa.
internal static partial class ConsultasDaWeb
{
    private const string Arquivados = "arquivados";
    private const string Projeto = "projeto";
    private const string Estado = "estado";
    private const string Todas = "todas";
    // Estado do pedido de ação que ainda espera o dono (EstadoDaAprovacaoDeAcao.Pendente).
    private const string Pendente = "Pendente";

    public static void Mapear(RouteGroupBuilder grupo, object exigeSessao)
    {
        grupo.MapGet("/projetos", ProjetosAsync).WithMetadata(exigeSessao).WithName("ProjetosDoDono")
            .WithSummary("Projetos operacionais do dono.").Produces<PaginaWebDto<ProjetoWebDto>>().Listagem(FiltrosDeCadastro).Recusas();
        grupo.MapGet("/projetos/{chave}", ProjetoAsync).WithMetadata(exigeSessao).WithName("ProjetoDoDono")
            .WithSummary("Um projeto operacional do dono.").Produces<ProjetoWebDto>().Recusas(detalhe: true);
        grupo.MapGet("/equipes", EquipesAsync).WithMetadata(exigeSessao).WithName("EquipesDoHost")
            .WithSummary("Equipes de agentes do cadastro do host.").Produces<PaginaWebDto<EquipeWebDto>>().Listagem(FiltrosDeCadastro).Recusas();
        grupo.MapGet("/equipes/{nome}", EquipeAsync).WithMetadata(exigeSessao).WithName("EquipeDoHost")
            .WithSummary("Uma equipe de agentes.").Produces<EquipeWebDto>().Recusas(detalhe: true);
        grupo.MapGet("/agentes", AgentesAsync).WithMetadata(exigeSessao).WithName("AgentesDoHost")
            .WithSummary("Agentes registrados do cadastro do host.").Produces<PaginaWebDto<AgenteWebDto>>().Listagem(FiltrosDeCadastro).Recusas();
        grupo.MapGet("/agentes/{handle}", AgenteAsync).WithMetadata(exigeSessao).WithName("AgenteDoHost")
            .WithSummary("Um agente registrado.").Produces<AgenteWebDto>().Recusas(detalhe: true);
        grupo.MapGet("/demandas", DemandasAsync).WithMetadata(exigeSessao).WithName("DemandasDoDono")
            .WithSummary("Demandas do dono, da mais prioritária para a menos.").Produces<PaginaWebDto<DemandaWebDto>>().Listagem(FiltrosDasDemandas).Recusas();
        grupo.MapGet("/demandas/{codigo}", DemandaAsync).WithMetadata(exigeSessao).WithName("DemandaDoDono")
            .WithSummary("Uma demanda do dono.").Produces<DemandaWebDto>().Recusas(detalhe: true);
        grupo.MapGet("/execucoes", ExecucoesAsync).WithMetadata(exigeSessao).WithName("ExecucoesDoDono")
            .WithSummary("Execuções do dono, da mais recente para a mais antiga.").Produces<PaginaWebDto<ExecucaoWebDto>>().Listagem(FiltrosDasExecucoes).Recusas();
        grupo.MapGet("/execucoes/{codigo}", ExecucaoAsync).WithMetadata(exigeSessao).WithName("ExecucaoDoDono")
            .WithSummary("Uma execução do dono, com as etapas.").Produces<DetalheDaExecucaoWebDto>().Recusas(detalhe: true);
        grupo.MapGet("/aprovacoes", AprovacoesAsync).WithMetadata(exigeSessao).WithName("AprovacoesPendentesDoDono")
            .WithSummary("Pedidos que esperam a decisão do dono.").Produces<PaginaWebDto<AprovacaoPendenteWebDto>>().Listagem(SemFiltros).Recusas();
    }

    // Os filtros de cada listagem, declarados uma vez: viram metadado da rota, que ListarAsync usa para validar e o OpenAPI
    // publica como parâmetros de consulta (com limite e cursor).
    private static readonly ParametrosDaListagem FiltrosDeCadastro = new(
        [new(Arquivados, "Inclui os arquivados (padrão false).", ConsultaWeb.Booleana)]);

    private static readonly ParametrosDaListagem FiltrosDasDemandas = new(
    [
        new(Projeto, "Só as demandas deste projeto (chave do projeto).", new(valor => ChaveDeProjeto().IsMatch(valor),
            "Informe a chave do projeto: de 2 a 31 caracteres minúsculos (letras, números e -), começando por letra.",
            () => new OpenApiSchema { Type = JsonSchemaType.String, MinLength = 2, MaxLength = 31, Pattern = ChaveDeProjetoPadrao })),
        new(Estado, "Só as demandas neste estado.", new(
            valor => Nome(valor) && Enum.TryParse<EstadoDaDemandaWeb>(valor, out var estado) && Enum.IsDefined(estado),
            $"Estado inválido: use um de {string.Join(", ", Enum.GetNames<EstadoDaDemandaWeb>())}.",
            () => new OpenApiSchema
            {
                Type = JsonSchemaType.String, Enum = Enum.GetNames<EstadoDaDemandaWeb>().Select(n => (JsonNode)JsonValue.Create(n)).ToList()
            }))
    ]);

    private static readonly ParametrosDaListagem FiltrosDasExecucoes = new(
        [new(Todas, DescricaoDeTodas, ConsultaWeb.Booleana)]);

    // O corte é do acompanhamento (AD-137): a descrição sai das mesmas constantes, para não anunciar outra semântica.
    internal static string DescricaoDeTodas =>
        "Quantas execuções terminais incluir. As não terminais vêm sempre todas; das terminais (concluídas, falhas ou " +
        $"canceladas) vêm as {AcompanhamentoDeExecucoesAppService.EncerradasRecentes} mais recentes com false (padrão) ou as " +
        $"{AcompanhamentoDeExecucoesAppService.EncerradasEmTodas} mais recentes com true.";

    private static readonly ParametrosDaListagem SemFiltros = new([]);

    private static RouteHandlerBuilder Listagem(this RouteHandlerBuilder rota, ParametrosDaListagem parametros) =>
        rota.WithMetadata(parametros).AddOpenApiOperationTransformer((operacao, _, _) => parametros.Documentar(operacao));

    private static RouteHandlerBuilder Recusas(this RouteHandlerBuilder rota, bool detalhe = false)
    {
        rota.ProducesValidationProblem().ProducesProblem(StatusCodes.Status401Unauthorized)
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable);
        if (detalhe) rota.ProducesProblem(StatusCodes.Status404NotFound);
        return rota;
    }

    // ---- projetos ----

    private static Task<IResult> ProjetosAsync(HttpContext contexto, CancellationToken token) =>
        ListarAsync(contexto, async (consulta, dono) =>
        {
            var lista = await Ler(() => Servico<IProjetosOperacionaisAppService>(contexto).ListarAsync(dono, consulta.Booleano(Arquivados),
                token));
            return lista.Select(ConsultasWebExibidas.Projeto).Select(p => (p, new ChaveDaPagina(0, 0, p.Chave)));
        });

    private static Task<IResult> ProjetoAsync(string chave, HttpContext contexto, CancellationToken token) =>
        DetalharAsync(contexto, async dono => (await Ler(() => Servico<IProjetosOperacionaisAppService>(contexto)
                .ListarAsync(dono, incluirArquivados: true, token)))
            .Where(p => string.Equals(p.Chave, chave, StringComparison.Ordinal)).Select(ConsultasWebExibidas.Projeto).FirstOrDefault());

    // ---- equipes e agentes (cadastro do host, o mesmo que a CLI lista) ----

    private static Task<IResult> EquipesAsync(HttpContext contexto, CancellationToken token) =>
        ListarAsync(contexto, async (consulta, _) =>
            (await Ler(() => Servico<ICadastroDeGruposAppService>(contexto).ListarAsync(consulta.Booleano(Arquivados), token)))
            .Select(ConsultasWebExibidas.Equipe).Select(e => (e, new ChaveDaPagina(0, 0, e.Nome))));

    private static Task<IResult> EquipeAsync(string nome, HttpContext contexto, CancellationToken token) =>
        DetalharAsync(contexto, async _ => (await Ler(() => Servico<ICadastroDeGruposAppService>(contexto)
                .ListarAsync(incluirArquivados: true, token)))
            .Where(g => string.Equals(g.Nome, nome, StringComparison.OrdinalIgnoreCase)).Select(ConsultasWebExibidas.Equipe)
            .FirstOrDefault());

    // Os embutidos (claude, codex) não são cadastro: ficam fora, como na CLI.
    private static Task<IResult> AgentesAsync(HttpContext contexto, CancellationToken token) =>
        ListarAsync(contexto, async (consulta, _) =>
            (await Ler(() => Servico<ICadastroDeAgentesAppService>(contexto).ListarAsync(consulta.Booleano(Arquivados), token)))
            .Where(a => !a.Embutido).Select(ConsultasWebExibidas.Agente).Select(a => (a, new ChaveDaPagina(0, 0, a.Handle))));

    private static Task<IResult> AgenteAsync(string handle, HttpContext contexto, CancellationToken token) =>
        DetalharAsync(contexto, async _ => (await Ler(() => Servico<ICadastroDeAgentesAppService>(contexto)
                .ListarAsync(incluirArquivados: true, token)))
            .Where(a => !a.Embutido && string.Equals(a.Handle, handle, StringComparison.OrdinalIgnoreCase))
            .Select(ConsultasWebExibidas.Agente).FirstOrDefault());

    // ---- demandas ----

    // O filtro por estado é aplicado aqui, sobre a lista do dono: a forma do estado é a enumeração do contrato.
    private static Task<IResult> DemandasAsync(HttpContext contexto, CancellationToken token) =>
        ListarAsync(contexto, async (consulta, dono) =>
        {
            var estado = consulta.Enumeracao<EstadoDaDemandaWeb>(Estado);
            var lista = await Ler(() => Servico<IDemandasAppService>(contexto).ListarAsync(dono, consulta.Texto(Projeto), null, token));
            return lista.Select(ConsultasWebExibidas.Demanda).Where(d => estado is null || d.Estado == estado)
                .Select(d => (d, new ChaveDaPagina((long)d.Prioridade, d.Numero, "")));
        });

    private static Task<IResult> DemandaAsync(string codigo, HttpContext contexto, CancellationToken token) =>
        DetalharAsync(contexto, async dono => CodigoDeDemanda().IsMatch(codigo) &&
            await Ler(() => Servico<IDemandasAppService>(contexto).ObterAsync(dono, codigo, token)) is { } demanda
                ? ConsultasWebExibidas.Demanda(demanda) : null);

    // ---- execuções ----

    private static Task<IResult> ExecucoesAsync(HttpContext contexto, CancellationToken token) =>
        ListarAsync(contexto, async (consulta, dono) =>
        {
            var lista = await Ler(() => Servico<IAcompanhamentoDeExecucoesAppService>(contexto).ListarAsync(dono, consulta.Booleano(Todas),
                token));
            var esteira = await EsteiraAsync(contexto, dono, token);
            return lista.Select(e => ConsultasWebExibidas.Execucao(e, esteira.GetValueOrDefault(e.Codigo)))
                .Select(e => (e, new ChaveDaPagina(-e.Numero, 0, e.Codigo)));
        });

    private static Task<IResult> ExecucaoAsync(string codigo, HttpContext contexto, CancellationToken token) =>
        DetalharAsync(contexto, async dono =>
        {
            if (!CodigoDeExecucao().IsMatch(codigo)) return null;
            var detalhe = await Ler(() => Servico<IAcompanhamentoDeExecucoesAppService>(contexto).ObterAsync(dono, codigo, token));
            if (detalhe is null) return null;
            var esteira = await EsteiraAsync(contexto, dono, token);
            return ConsultasWebExibidas.Detalhe(detalhe, esteira.GetValueOrDefault(detalhe.Resumo.Codigo));
        });

    // O vínculo de cada execução com a esteira (projeto, Issue e PR), pelas autorizações do dono: a mesma leitura que o painel da
    // CLI faz. Uma execução que aparece em mais de uma autorização fica com a última, como no painel.
    private static async Task<IReadOnlyDictionary<string, IssueDaEsteiraExibida>> EsteiraAsync(HttpContext contexto,
        ProprietarioDaExecucao dono, CancellationToken token)
    {
        var autorizacoes = await Ler(() => Servico<IAutorizacoesPreviasAppService>(contexto).ListarAsync(dono, token));
        return autorizacoes
            .SelectMany(a => a.EmRevisaoHerdadas.Concat(a.IssuesAssumidas).Select(i => (a.Alias, Issue: i)))
            .Where(par => par.Issue.Execucao is not null)
            .GroupBy(par => par.Issue.Execucao!, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => new IssueDaEsteiraExibida(g.Last().Alias, g.Last().Issue.Issue, g.Last().Issue.PullRequest),
                StringComparer.Ordinal);
    }

    // ---- aprovações ----

    // Pedidos de ação protegida pendentes e resultados de roteiro esperando a decisão, os mesmos que o painel da CLI mostra. Um pedido
    // já aprovado e ainda não executado não espera mais o dono e fica fora.
    private static Task<IResult> AprovacoesAsync(HttpContext contexto, CancellationToken token) =>
        ListarAsync(contexto, async (_, dono) =>
        {
            var acoes = (await Ler(() => Servico<IAprovacoesDeAcaoAppService>(contexto).ListarEmAbertoAsync(dono, token)))
                .Where(a => a.Estado.ToString() == Pendente).Select(ConsultasWebExibidas.Acao).ToList();
            var aguardando = (await Ler(() => Servico<IAcompanhamentoDeExecucoesAppService>(contexto).ListarAsync(dono, false, token)))
                .Where(e => e.Estado.ToString() == nameof(EstadoDaExecucaoWeb.AguardandoAprovacao)).ToArray();
            var resultados = new List<AprovacaoPendenteWebDto>();
            if (aguardando.Length > 0)
            {
                var roteiros = Servico<IRoteirosAppService>(contexto);
                foreach (var execucao in aguardando)
                    if (await Ler(() => roteiros.ObterDoProprietarioAsync(dono, execucao.Codigo, token)) is { PedidoPendente: { } pedido })
                        resultados.Add(ConsultasWebExibidas.Resultado(execucao.Codigo, pedido));
            }
            return acoes.Concat(resultados).Select(a => (a, new ChaveDaPagina(a.CriadaEm.UtcTicks, 0, $"{a.Tipo}:{a.Id:D}")));
        });

    // ---- leitura comum ----

    // Os filtros vêm do metadado da rota (Listagem): uma listagem sem ele é erro de composição, não filtro vazio.
    private static async Task<IResult> ListarAsync<T>(HttpContext contexto,
        Func<ConsultaWeb, ProprietarioDaExecucao, Task<IEnumerable<(T Item, ChaveDaPagina Chave)>>> ler)
    {
        var parametros = contexto.GetEndpoint()?.Metadata.GetMetadata<ParametrosDaListagem>() ??
            throw new InvalidOperationException("Listagem web sem ParametrosDaListagem na rota.");
        var (consulta, erros) = ConsultaWeb.Ler(contexto.Request.Query, parametros);
        if (erros.Count > 0) return Results.ValidationProblem(erros);
        var dono = Dono(contexto);
        return Results.Json(PaginacaoWeb.Paginar(await ler(consulta, dono), consulta.Pagina));
    }

    private static async Task<IResult> DetalharAsync<T>(HttpContext contexto, Func<ProprietarioDaExecucao, Task<T?>> ler)
        where T : class
    {
        if (contexto.Request.Query.Count > 0)
        {
            var erros = new Dictionary<string, string[]>(StringComparer.Ordinal);
            foreach (var chave in contexto.Request.Query.Keys) erros[Curto(chave)] = ["O detalhe não aceita parâmetros de consulta."];
            return Results.ValidationProblem(erros);
        }
        var item = await ler(Dono(contexto));
        return item is null ? Results.Problem(statusCode: StatusCodes.Status404NotFound) : Results.Json(item);
    }

    // O dono vem do vínculo do host; sem identidade web, não há de quem ler (503, como nos eventos).
    private static ProprietarioDaExecucao Dono(HttpContext contexto) =>
        contexto.RequestServices.GetRequiredService<DonoDaWeb>().Proprietario ??
        throw new AcessoWebIndisponivelException("consultas sem identidade web no host");

    // Os casos de uso existem sempre; as portas, só com banco e Orquestracao:Habilitada. Sem elas, não há o que ler.
    private static T Servico<T>(HttpContext contexto) where T : notnull
    {
        try { return contexto.RequestServices.GetRequiredService<T>(); }
        catch (InvalidOperationException erro) { throw new AcessoWebIndisponivelException("consultas sem orquestração composta", erro); }
    }

    // Banco fora (conexão, tempo ou falha transitória que o EF embrulha): 503, sem detalhe.
    private static async Task<T> Ler<T>(Func<Task<T>> leitura)
    {
        try { return await leitura(); }
        catch (Exception erro) when (erro is DbException or TimeoutException || erro.InnerException is DbException or TimeoutException)
        {
            throw new AcessoWebIndisponivelException("banco indisponível nas consultas", erro);
        }
    }

    private static bool Nome(string valor) => valor.All(char.IsAsciiLetter);

    internal static string Curto(string texto) => texto.Length <= 40 ? texto : texto[..40];

    private const string ChaveDeProjetoPadrao = "^[a-z][a-z0-9-]{1,30}$";

    [GeneratedRegex(@"\A[a-z][a-z0-9-]{1,30}\z", RegexOptions.CultureInvariant)]
    private static partial Regex ChaveDeProjeto();

    [GeneratedRegex(@"\A[Dd]?[0-9]{1,18}\z", RegexOptions.CultureInvariant)]
    private static partial Regex CodigoDeDemanda();

    [GeneratedRegex(@"\A[JjEe][0-9]{1,18}\z", RegexOptions.CultureInvariant)]
    private static partial Regex CodigoDeExecucao();
}

// O vínculo de uma execução com a esteira, como a web o mostra.
internal sealed record IssueDaEsteiraExibida(string? Projeto, int Issue, int? PullRequest);
