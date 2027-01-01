using System.Text.Json.Nodes;
using Microsoft.OpenApi;

namespace Dante.WebApi.ConsultasWeb;

// Os parâmetros de uma listagem (#515, AD-137), conferidos por inteiro antes de qualquer leitura: limite, cursor e os filtros da
// rota, cada um no máximo uma vez. Desconhecido, repetido, vazio ou fora da forma vira um erro com o nome do parâmetro e o que se
// espera (400, ProblemDetails de validação); nenhum é ignorado. Nenhum parâmetro escolhe o dono nem alarga a leitura.
internal sealed class ConsultaWeb
{
    public const string Limite = "limite";
    public const string Cursor = "cursor";
    private const string Verdadeiro = "true";
    private const string Falso = "false";

    private readonly Dictionary<string, string> filtros;

    private ConsultaWeb(PedidoDePagina pagina, Dictionary<string, string> filtros)
    {
        Pagina = pagina;
        this.filtros = filtros;
    }

    public PedidoDePagina Pagina { get; }

    public string? Texto(string nome) => filtros.GetValueOrDefault(nome);

    public bool Booleano(string nome) => filtros.GetValueOrDefault(nome) == Verdadeiro;

    public T? Enumeracao<T>(string nome) where T : struct, Enum =>
        filtros.TryGetValue(nome, out var valor) ? Enum.Parse<T>(valor) : null;

    // Os filtros aceitos são exatamente os declarados na rota (ParametrosDaListagem): a mesma declaração que o OpenAPI documenta.
    public static (ConsultaWeb Consulta, Dictionary<string, string[]> Erros) Ler(IQueryCollection consulta,
        ParametrosDaListagem parametros)
    {
        var nomes = parametros.Filtros.Select(f => f.Nome).ToArray();
        var erros = new Dictionary<string, string[]>(StringComparer.Ordinal);
        var lidos = new Dictionary<string, string>(StringComparer.Ordinal);
        var limite = PaginacaoWeb.LimitePadrao;
        ChaveDaPagina? depois = null;
        foreach (var (chave, valores) in consulta)
        {
            var nome = ConsultasDaWeb.Curto(chave);
            if (chave != Limite && chave != Cursor && !nomes.Contains(chave))
            {
                erros[nome] = [nomes.Length == 0
                    ? "Parâmetro desconhecido: esta listagem aceita só limite e cursor."
                    : $"Parâmetro desconhecido: esta listagem aceita {string.Join(", ", nomes)}, limite e cursor."];
                continue;
            }
            if (valores.Count != 1 || string.IsNullOrEmpty(valores[0]))
            {
                erros[nome] = ["Informe o parâmetro uma vez só, com valor."];
                continue;
            }
            var valor = valores[0]!;
            switch (chave)
            {
                case Limite:
                    if (EventosWeb.FormaDosEventosWeb.TentarLerNumero(valor, out var numero) && numero is >= 1 and <= PaginacaoWeb.LimiteMaximo)
                        limite = (int)numero;
                    else erros[nome] = [$"O limite da página é um número inteiro de 1 a {PaginacaoWeb.LimiteMaximo}."];
                    break;
                case Cursor:
                    if (PaginacaoWeb.LerCursor(valor) is { } posicao) depois = posicao;
                    else erros[nome] = ["Cursor inválido: use o proximoCursor devolvido pela página anterior."];
                    break;
                default:
                    var forma = parametros.Filtros.First(f => f.Nome == chave).Forma;
                    if (forma.Aceita(valor)) lidos[chave] = valor;
                    else erros[nome] = [forma.Esperado];
                    break;
            }
        }
        return (new ConsultaWeb(new PedidoDePagina(limite, depois), lidos), erros);
    }

    public static readonly FormaDoFiltro Booleana = new(valor => valor is Verdadeiro or Falso, "Use true ou false.",
        () => new OpenApiSchema { Type = JsonSchemaType.Boolean, Default = JsonValue.Create(false) });

    // Limite e cursor, comuns a toda listagem, na forma que Ler confere.
    public static IEnumerable<FiltroDaConsulta> Paginacao() =>
    [
        new(Limite, $"Itens por página, de 1 a {PaginacaoWeb.LimiteMaximo} (padrão {PaginacaoWeb.LimitePadrao}).",
            new(_ => true, "", () => new OpenApiSchema
            {
                Type = JsonSchemaType.Integer, Format = "int32", Minimum = "1",
                Maximum = PaginacaoWeb.LimiteMaximo.ToString(System.Globalization.CultureInfo.InvariantCulture),
                Default = JsonValue.Create(PaginacaoWeb.LimitePadrao)
            })),
        new(Cursor, "O proximoCursor da página anterior, opaco; ausente na primeira página.",
            new(_ => true, "", () => new OpenApiSchema
            {
                Type = JsonSchemaType.String, MinLength = 1, MaxLength = PaginacaoWeb.TamanhoMaximoDoCursor, Pattern = "^[A-Za-z0-9_-]+$"
            }))
    ];
}

// A forma aceita de um filtro, a mensagem do erro quando o valor não a tem e o esquema que o OpenAPI publica para ela.
internal sealed record FormaDoFiltro(Func<string, bool> Aceita, string Esperado, Func<OpenApiSchema> Esquema);

// Um filtro de listagem: nome do parâmetro de consulta, descrição publicada e forma.
internal sealed record FiltroDaConsulta(string Nome, string Descricao, FormaDoFiltro Forma);

// Metadado da rota com os filtros da listagem. É a única declaração deles: a validação (ConsultaWeb.Ler) e o documento OpenAPI
// (ParametrosDaListagem.Documentar) leem daqui, então um filtro aceito não fica fora do contrato nem o contrato anuncia um ignorado.
internal sealed record ParametrosDaListagem(IReadOnlyList<FiltroDaConsulta> Filtros)
{
    public Task Documentar(OpenApiOperation operacao)
    {
        operacao.Parameters ??= [];
        foreach (var filtro in Filtros.Concat(ConsultaWeb.Paginacao()))
            operacao.Parameters.Add(new OpenApiParameter
            {
                Name = filtro.Nome, In = ParameterLocation.Query, Required = false, Description = filtro.Descricao,
                Schema = filtro.Forma.Esquema()
            });
        return Task.CompletedTask;
    }
}
