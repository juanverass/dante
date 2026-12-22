using System.ComponentModel;
using System.Diagnostics;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Dante.Application.Conectores;
using Dante.Infrastructure.Agentes;
using Microsoft.Extensions.Logging;

namespace Dante.Infrastructure.Conectores;

// Cliente MCP dos conectores externos (#404, AD-117): initialize, notifications/initialized e tools/list; na chamada de
// uma ferramenta de leitura (#420, AD-124), também um único tools/call, depois de conferir a ferramenta no tools/list.
//
// * Prazo: um só para a conversa inteira (início do processo, handshake e todas as páginas), o do arquivo do conector.
// * Tamanho: todo byte lido do servidor entra no orçamento do arquivo; passou, a conversa acaba.
// * Stdio: o executável fixo é lançado em contenção (scope systemd com prazo, memória e tarefas) e no sandbox de SO
//   (bubblewrap sem rede, sem /home nem estado do D.A.N.T.E.); sem um dos dois, o lançamento é recusado. Ambiente limpo: PATH fixo, HOME e TMPDIR num diretório temporário próprio, LANG e, se
//   declarada, a credencial na variável do arquivo. Nada do ambiente do Worker é herdado. stderr é descartado. Ao fim,
//   com sucesso ou não, o scope é encerrado e conferido vazio; sem essa confirmação, a listagem é descartada.
// * Credencial: além do nome (conferido no catálogo), o valor não pode carregar credencial reservada do Worker e precisa
//   caber no transporte; senão, nada é lançado nem enviado.
// * Http: POST JSON-RPC na URL HTTPS (Streamable HTTP), sem seguir redirect, com a credencial só no Authorization.
// * Mensagens de falha são do D.A.N.T.E.: nenhum texto do servidor, saída do processo, argumento ou credencial chega ao
//   motivo, ao log ou à resposta.
// * Retorno de tools/call (#420) que ecoa a credencial do conector ou uma credencial reservada do Worker é descartado
//   inteiro, antes de qualquer corte.
internal sealed partial class ClienteMcpDosConectores(
    HttpClient http,
    Func<ProcessStartInfo, DefinicaoDeConector, CancellationToken, Task<ProcessoContido>> lancar,
    Func<string, string?>? lerVariavelDoHost = null,
    ILogger<ClienteMcpDosConectores>? logger = null,
    Func<IReadOnlyDictionary<string, string?>>? lerAmbienteDoHost = null,
    Func<DirectoryInfo>? criarTemporario = null) : IClienteMcpDeConectores
{
    internal const string VersaoDoProtocolo = "2025-06-18";
    internal const string PathFixo = "/usr/local/bin:/usr/bin:/bin";
    internal const string LangFixo = "C.UTF-8";
    private const int MaximoDePaginas = 20;
    // Id do tools/call: depois de todos os ids possíveis do initialize (1) e das páginas do tools/list (2 a 21).
    private const int IdDaChamada = 2 + MaximoDePaginas;
    internal const string ConteudoNaoTextual = "[conteúdo não textual omitido]";
    private static readonly TimeSpan PrazoDaLimpeza = TimeSpan.FromSeconds(15);

    private readonly Func<string, string?> lerVariavelDoHost = lerVariavelDoHost ?? Environment.GetEnvironmentVariable;
    private readonly Func<IReadOnlyDictionary<string, string?>> lerAmbienteDoHost =
        lerAmbienteDoHost ?? PoliticaDeAmbienteDosAgentes.DoProcesso;
    private readonly Func<DirectoryInfo> criarTemporario =
        criarTemporario ?? (() => Directory.CreateTempSubdirectory("dante-conector-"));

    public bool CredencialDefinida(DefinicaoDeConector conector) =>
        conector.VariavelDoHost is not { } variavel || lerVariavelDoHost(variavel) is { Length: > 0 };

    public Task<IReadOnlyList<FerramentaOferecida>> ListarFerramentasAsync(DefinicaoDeConector conector,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(conector);
        return ComConectorAsync(conector, ListarAsync, cancellationToken);
    }

    // #420: a mesma conversa e os mesmos limites; a ferramenta é conferida de novo no tools/list antes do tools/call.
    public Task<RetornoDoConector> ChamarFerramentaAsync(DefinicaoDeConector conector, FerramentaDeclarada ferramenta,
        JsonElement argumentos, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(conector);
        ArgumentNullException.ThrowIfNull(ferramenta);
        if (!conector.Ferramentas.Contains(ferramenta))
            throw new ArgumentException("A ferramenta não é declarada por este conector.", nameof(ferramenta));
        if (argumentos.ValueKind != JsonValueKind.Object)
            throw new ArgumentException("Os argumentos de uma ferramenta são um objeto JSON.", nameof(argumentos));
        var copia = JsonNode.Parse(argumentos.GetRawText())!.AsObject();
        return ComConectorAsync(conector, async (canal, ct) =>
        {
            var retorno = await ChamarAsync(canal, ferramenta, copia, ct);
            // O servidor tem a credencial (variável ou Authorization) e pode ecoá-la, no sucesso ou no isError. O
            // retorno com qualquer forma conhecida dela, ou com uma credencial reservada do Worker, é descartado inteiro,
            // antes de qualquer corte: nenhum trecho chega ao agente.
            if (CarregaSegredo(retorno, canal.Credencial))
                throw new FalhaNoConectorException("O conector devolveu uma credencial; o retorno foi descartado.");
            return retorno;
        }, cancellationToken);
    }

    private async Task<T> ComConectorAsync<T>(DefinicaoDeConector conector, Func<Canal, CancellationToken, Task<T>> conversa,
        CancellationToken cancellationToken)
    {
        try
        {
            var credencial = Credencial(conector);
            using var prazo = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            prazo.CancelAfter(conector.Limites.Prazo);
            var orcamento = new OrcamentoDeBytes(conector.Limites.TamanhoMaximoDaRespostaEmBytes);
            try
            {
                return conector.Transporte == TransporteDoConector.Stdio
                    ? await PorStdioAsync(conector, credencial, orcamento, conversa, prazo.Token)
                    : await conversa(new CanalHttp(http, conector.Url!, credencial, orcamento) { Credencial = credencial },
                        prazo.Token);
            }
            catch (OperationCanceledException) when (prazo.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
            {
                throw new FalhaNoConectorException($"O conector não respondeu em {conector.Limites.PrazoSegundos} s; a conversa foi encerrada.");
            }
            // Conexão que cai no meio do corpo HTTP, ou canal já fechado: falha deste conector, nunca do Worker.
            catch (Exception falha) when (falha is IOException or HttpRequestException or ObjectDisposedException
                                              or InvalidOperationException)
            {
                throw new FalhaNoConectorException("O conector encerrou a conversa antes de responder.");
            }
        }
        catch (FalhaNoConectorException falha)
        {
            logger?.LogWarning("Conector {Conector} indisponível: {Motivo}", conector.Id, falha.Message);
            throw;
        }
    }

    // Valor da credencial conferido antes de qualquer lançamento ou envio. O nome já foi conferido no catálogo; aqui
    // vale o valor: uma cópia de credencial reservada do Worker (token do Telegram sob outro nome, por exemplo) recusa,
    // como nos bindings dos agentes. O valor também precisa caber no transporte (Authorization ou variável de ambiente)
    // para que nenhuma exceção de formato escape da consulta. Os motivos nunca citam o valor.
    private string? Credencial(DefinicaoDeConector conector)
    {
        if (conector.VariavelDoHost is not { } variavel) return null;
        if (lerVariavelDoHost(variavel) is not { Length: > 0 } valor)
            throw new FalhaNoConectorException("A credencial do conector não está definida no host; nada foi contatado.");
        if (PoliticaDeAmbienteDosAgentes.CarregaSegredoReservado(valor, lerAmbienteDoHost()))
            throw new FalhaNoConectorException(
                "O valor da credencial do conector contém uma credencial reservada do Worker; nada foi contatado.");
        var valida = conector.Transporte == TransporteDoConector.Http
            ? valor.All(c => c is > ' ' and <= '~')
            : !valor.Contains('\0');
        return valida ? valor
            : throw new FalhaNoConectorException("O valor da credencial do conector tem caracteres inválidos; nada foi contatado.");
    }

    private async Task<T> PorStdioAsync<T>(DefinicaoDeConector conector, string? credencial,
        OrcamentoDeBytes orcamento, Func<Canal, CancellationToken, Task<T>> conversa, CancellationToken prazo)
    {
        // Sem diretório temporário próprio (sem permissão, disco cheio), o conector é recusado com motivo próprio; a
        // consulta dos demais segue.
        DirectoryInfo temporario;
        try { temporario = criarTemporario(); }
        catch (Exception falha) when (falha is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            throw new FalhaNoConectorException("O diretório temporário do conector não pôde ser criado; nada foi executado.");
        }
        try
        {
            var inicio = InicioDoProcesso(conector, credencial, temporario.FullName);
            ProcessoContido contido;
            try { contido = await lancar(inicio, conector, prazo); }
            catch (Exception falha) when (falha is AgentProcessStartException or Win32Exception or IOException or InvalidOperationException)
            {
                throw new FalhaNoConectorException("O conector não pôde ser iniciado em contenção; nada foi executado.");
            }

            T ferramentas;
            var encerrado = false;
            try
            {
                var descarte = DescartarAsync(contido.Erro);
                var canal = new CanalStdio(contido.Entrada, new LinhasLimitadas(contido.Saida, orcamento)) { Credencial = credencial };
                // WaitAsync: o prazo vale mesmo que a leitura do pipe não observe o cancelamento.
                ferramentas = await conversa(canal, prazo).WaitAsync(prazo);
            }
            catch (IOException)
            {
                throw new FalhaNoConectorException("O conector encerrou a conversa antes de responder.");
            }
            finally
            {
                encerrado = await EncerrarAsync(conector, contido);
            }
            // Sem a prova de que o scope ficou vazio, um processo do conector pode seguir vivo: a listagem é descartada.
            return encerrado ? ferramentas
                : throw new FalhaNoConectorException(
                    "Não foi possível confirmar o encerramento do processo do conector; o resultado foi descartado.");
        }
        finally
        {
            try { temporario.Delete(recursive: true); }
            catch (Exception falha) when (falha is IOException or UnauthorizedAccessException) { }
        }
    }

    // Ambiente fechado: nada do Worker. A credencial só existe na variável declarada, nunca no argv.
    internal static ProcessStartInfo InicioDoProcesso(DefinicaoDeConector conector, string? credencial, string temporario)
    {
        var utf8 = new UTF8Encoding(false);
        var inicio = new ProcessStartInfo(conector.Executavel!)
        {
            UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = temporario,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardInputEncoding = utf8, StandardOutputEncoding = utf8, StandardErrorEncoding = utf8
        };
        inicio.Environment.Clear();
        inicio.Environment["PATH"] = PathFixo;
        inicio.Environment["HOME"] = temporario;
        inicio.Environment["TMPDIR"] = temporario;
        inicio.Environment["LANG"] = LangFixo;
        if (conector.VariavelDaCredencial is { } variavel && credencial is not null) inicio.Environment[variavel] = credencial;
        foreach (var argumento in conector.Argumentos) inicio.ArgumentList.Add(argumento);
        return inicio;
    }

    // true só quando a contenção confirmou o scope vazio. Qualquer falha da limpeza (prazo, systemd, processo) vira false,
    // nunca exceção: quem chama recusa o resultado com motivo próprio.
    // A contenção é encerrada primeiro e a entrada só é descartada depois, sem flush: com uma escrita ainda pendente (um
    // servidor que parou de ler stdin), StreamWriter.Close lançaria InvalidOperationException ou bloquearia no flush
    // síncrono, e o scope ficaria vivo. Descartar o fluxo de base não esvazia o buffer do StreamWriter.
    private async Task<bool> EncerrarAsync(DefinicaoDeConector conector, ProcessoContido contido)
    {
        try
        {
            using var limpeza = new CancellationTokenSource(PrazoDaLimpeza);
            await contido.Contencao.EncerrarEConfirmarVaziaAsync(limpeza.Token);
            return true;
        }
        catch (Exception falha)
        {
            logger?.LogWarning("A contenção do conector {Conector} não foi confirmada vazia ({ErrorType}).", conector.Id,
                falha.GetType().Name);
            return false;
        }
        finally
        {
            try { contido.Contencao.Dispose(); }
            catch (Exception falha) when (falha is IOException or InvalidOperationException or Win32Exception) { }
            try { contido.Entrada.BaseStream.Dispose(); }
            catch (Exception falha) when (falha is IOException or InvalidOperationException or ObjectDisposedException) { }
            contido.Processo.Dispose();
        }
    }

    private static async Task DescartarAsync(StreamReader erro)
    {
        var buffer = new char[4096];
        try { while (await erro.ReadAsync(buffer) > 0) { } }
        catch (Exception falha) when (falha is IOException or ObjectDisposedException or InvalidOperationException) { }
    }

    private static async Task<IReadOnlyList<FerramentaOferecida>> ListarAsync(Canal canal, CancellationToken cancellationToken)
    {
        await IniciarAsync(canal, cancellationToken);
        return await PaginasAsync(canal, cancellationToken);
    }

    // #420: só chama a ferramenta que o servidor anuncia agora uma vez, com o mesmo nome e o mesmo hash de schema declarados.
    private static async Task<RetornoDoConector> ChamarAsync(Canal canal, FerramentaDeclarada ferramenta, JsonObject argumentos,
        CancellationToken cancellationToken)
    {
        await IniciarAsync(canal, cancellationToken);
        var anunciadas = (await PaginasAsync(canal, cancellationToken))
            .Where(f => string.Equals(f.Nome, ferramenta.Nome, StringComparison.Ordinal)).ToArray();
        if (anunciadas.Length != 1 || !string.Equals(anunciadas[0].HashDoSchema, ferramenta.HashDoSchema, StringComparison.Ordinal))
            throw new FalhaNoConectorException(
                "A ferramenta não está disponível no conector com o schema declarado; nada foi chamado.");
        var resultado = await canal.PedirAsync(IdDaChamada, "tools/call",
            new JsonObject { ["name"] = ferramenta.Nome, ["arguments"] = argumentos }, cancellationToken);
        return Retorno(resultado);
    }

    // A credencial em claro e em base64 (padrão e URL), e as credenciais reservadas do Worker, conferidas em cada variante
    // do texto: como veio; sem os marcadores entre itens e sem nenhum espaço nem caractere de controle (LF, CR, CRLF, tab,
    // separadores Unicode de linha e parágrafo...), para a credencial partida entre itens, linhas ou espaços; e com os
    // escapes percentuais decodificados (qualquer caixa do hexadecimal, escape parcial, "+" de formulário em
    // cada camada, até DecodificacoesMaximas camadas), porque há muitas codificações URL válidas do mesmo segredo. A decodificação é do texto
    // do servidor; o segredo é comparado sempre na caixa original.
    private bool CarregaSegredo(RetornoDoConector retorno, string? credencial)
    {
        var textos = Variantes(retorno.Texto).ToArray();
        if (credencial is { Length: > 0 })
        {
            var base64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(credencial)).TrimEnd('=');
            var formas = new[] { credencial, base64, base64.Replace('+', '-').Replace('/', '_') };
            if (textos.Any(t => formas.Concat(formas.Select(SemSeparadores)).Any(f => f.Length > 0 && t.Contains(f, StringComparison.Ordinal))))
                return true;
        }
        var host = lerAmbienteDoHost();
        return textos.Any(t => PoliticaDeAmbienteDosAgentes.CarregaSegredoReservado(t, host));
    }

    private const int DecodificacoesMaximas = 4;

    // Cada camada parte de todas as formas da camada anterior e gera, para cada uma, a forma com o "+" literal e a forma
    // com o "+" de formulário (espaço), decodificando as duas. Assim, formulário e escape percentual combinados em qualquer
    // ordem (espaço que vira "+" e depois "%2B", por exemplo) são desfeitos, sem perder o "+" literal do segredo. As formas
    // repetidas são descartadas; no pior caso são 2^(camadas+1) por texto inicial.
    internal static IEnumerable<string> Variantes(string texto)
    {
        var vistas = new HashSet<string>(StringComparer.Ordinal);
        var camada = new List<string>();
        foreach (var inicial in new[] { texto, SemSeparadores(texto.Replace(ConteudoNaoTextual, "", StringComparison.Ordinal)) })
            if (vistas.Add(inicial)) camada.Add(inicial);
        foreach (var forma in camada) yield return forma;
        for (var profundidade = 0; camada.Count > 0; profundidade++)
        {
            var proxima = new List<string>();
            foreach (var atual in camada)
            {
                var semSeparadores = SemSeparadores(atual);
                if (vistas.Add(semSeparadores)) yield return semSeparadores;
                var formulario = atual.Replace('+', ' ');
                if (vistas.Add(formulario)) yield return formulario;
                var formularioSemSeparadores = SemSeparadores(formulario);
                if (vistas.Add(formularioSemSeparadores)) yield return formularioSemSeparadores;
                if (profundidade == DecodificacoesMaximas) continue;
                foreach (var origem in new[] { atual, formulario })
                {
                    var decodificado = Uri.UnescapeDataString(origem);
                    if (vistas.Add(decodificado))
                    {
                        yield return decodificado;
                        proxima.Add(decodificado);
                    }
                }
            }
            camada = proxima;
        }
    }

    internal static string SemSeparadores(string texto)
    {
        var limpo = new StringBuilder(texto.Length);
        foreach (var c in texto)
            if (!char.IsWhiteSpace(c) && !char.IsControl(c) && char.GetUnicodeCategory(c) != System.Globalization.UnicodeCategory.Format)
                limpo.Append(c);
        return limpo.ToString();
    }

    // Só o texto dos itens de conteúdo; outro tipo (imagem, recurso) vira um marcador, sem os bytes. isError do servidor
    // vira Erro, com o texto dele (dado não confiável, como o resto).
    private static RetornoDoConector Retorno(JsonElement resultado)
    {
        if (resultado.ValueKind != JsonValueKind.Object || !resultado.TryGetProperty("content", out var conteudo) ||
            conteudo.ValueKind != JsonValueKind.Array)
            throw Protocolo();
        var texto = new StringBuilder();
        var itens = 0;
        foreach (var item in conteudo.EnumerateArray())
        {
            if (itens++ > 0) texto.Append('\n');
            if (item.ValueKind == JsonValueKind.Object && item.TryGetProperty("type", out var tipo) &&
                tipo.ValueKind == JsonValueKind.String && tipo.GetString() == "text" &&
                item.TryGetProperty("text", out var valor) && valor.ValueKind == JsonValueKind.String)
                texto.Append(valor.GetString());
            else texto.Append(ConteudoNaoTextual);
        }
        var erro = resultado.TryGetProperty("isError", out var marcado) && marcado.ValueKind == JsonValueKind.True;
        return new RetornoDoConector(texto.ToString(), erro);
    }

    private static async Task IniciarAsync(Canal canal, CancellationToken cancellationToken)
    {
        var inicializacao = await canal.PedirAsync(1, "initialize", new JsonObject
        {
            ["protocolVersion"] = VersaoDoProtocolo,
            ["capabilities"] = new JsonObject(),
            ["clientInfo"] = new JsonObject { ["name"] = "dante", ["version"] = "1" }
        }, cancellationToken);
        if (inicializacao.ValueKind != JsonValueKind.Object ||
            !inicializacao.TryGetProperty("protocolVersion", out var versao) || versao.ValueKind != JsonValueKind.String ||
            !VersaoValida().IsMatch(versao.GetString()!))
            throw Protocolo();
        canal.VersaoNegociada = versao.GetString();
        await canal.NotificarAsync("notifications/initialized", cancellationToken);
    }

    private static async Task<IReadOnlyList<FerramentaOferecida>> PaginasAsync(Canal canal, CancellationToken cancellationToken)
    {
        var ferramentas = new List<FerramentaOferecida>();
        string? cursor = null;
        for (var pagina = 0; ; pagina++)
        {
            if (pagina == MaximoDePaginas)
                throw new FalhaNoConectorException($"O conector anunciou mais de {MaximoDePaginas} páginas de ferramentas.");
            var parametros = new JsonObject();
            if (cursor is not null) parametros["cursor"] = cursor;
            var lista = await canal.PedirAsync(2 + pagina, "tools/list", parametros, cancellationToken);
            if (lista.ValueKind != JsonValueKind.Object || !lista.TryGetProperty("tools", out var tools) ||
                tools.ValueKind != JsonValueKind.Array)
                throw Protocolo();
            foreach (var ferramenta in tools.EnumerateArray())
            {
                if (ferramenta.ValueKind != JsonValueKind.Object ||
                    !ferramenta.TryGetProperty("name", out var nome) || nome.ValueKind != JsonValueKind.String ||
                    !ferramenta.TryGetProperty("inputSchema", out var schema))
                    throw new FalhaNoConectorException("O conector anunciou uma ferramenta fora do formato do MCP.");
                try { ferramentas.Add(new FerramentaOferecida(nome.GetString()!, SchemaCanonico.Hash(schema))); }
                catch (Exception falha) when (falha is FormatException or ArgumentException)
                {
                    throw new FalhaNoConectorException("O conector anunciou uma ferramenta fora do formato do MCP.");
                }
            }
            cursor = lista.TryGetProperty("nextCursor", out var proximo) && proximo.ValueKind == JsonValueKind.String
                ? proximo.GetString() : null;
            if (string.IsNullOrEmpty(cursor)) return ferramentas;
        }
    }

    private static FalhaNoConectorException Protocolo() =>
        new("O conector respondeu fora do protocolo MCP.");

    [GeneratedRegex("^[0-9]{4}-[0-9]{2}-[0-9]{2}$", RegexOptions.CultureInvariant)]
    private static partial Regex VersaoValida();

    // Resultado (result) do pedido com este id. Erro JSON-RPC recusa sem repetir o texto do servidor.
    private static JsonElement Resultado(JsonElement mensagem, string metodo)
    {
        if (mensagem.TryGetProperty("error", out _)) throw new FalhaNoConectorException($"O conector recusou {metodo}.");
        return mensagem.TryGetProperty("result", out var resultado) ? resultado.Clone() : throw Protocolo();
    }

    private static bool RespostaDe(JsonElement mensagem, int id) =>
        mensagem.ValueKind == JsonValueKind.Object && !mensagem.TryGetProperty("method", out _) &&
        mensagem.TryGetProperty("id", out var valor) && valor.ValueKind == JsonValueKind.Number &&
        valor.TryGetInt32(out var numero) && numero == id;

    private static JsonDocument Analisar(string texto)
    {
        // Propriedade repetida em qualquer objeto recusa a mensagem inteira: com dois "name" ou dois "inputSchema", o
        // TryGetProperty escolheria um deles e a ferramenta conferida não seria necessariamente a que o servidor executa.
        try { return JsonDocument.Parse(texto, new JsonDocumentOptions { MaxDepth = 64, AllowDuplicateProperties = false }); }
        catch (JsonException) { throw Protocolo(); }
    }

    private static string Pedido(int id, string metodo, JsonObject parametros) =>
        new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["method"] = metodo, ["params"] = parametros }.ToJsonString();

    private static string Notificacao(string metodo) =>
        new JsonObject { ["jsonrpc"] = "2.0", ["method"] = metodo }.ToJsonString();

    private abstract class Canal
    {
        internal string? VersaoNegociada { get; set; }
        // Só para conferir o eco no retorno; nunca é escrita em mensagem nem em log.
        internal string? Credencial { get; init; }

        internal abstract Task<JsonElement> PedirAsync(int id, string metodo, JsonObject parametros, CancellationToken cancellationToken);

        internal abstract Task NotificarAsync(string metodo, CancellationToken cancellationToken);
    }

    // Uma mensagem JSON por linha. Notificações e pedidos do servidor são ignorados; só a resposta ao id conta.
    private sealed class CanalStdio(StreamWriter entrada, LinhasLimitadas saida) : Canal
    {
        internal override async Task<JsonElement> PedirAsync(int id, string metodo, JsonObject parametros,
            CancellationToken cancellationToken)
        {
            await EscreverAsync(Pedido(id, metodo, parametros), cancellationToken);
            while (await saida.ProximaAsync(cancellationToken) is { } linha)
            {
                if (string.IsNullOrWhiteSpace(linha)) continue;
                using var documento = Analisar(linha);
                if (RespostaDe(documento.RootElement, id)) return Resultado(documento.RootElement, metodo);
            }
            throw new FalhaNoConectorException("O conector encerrou a conversa antes de responder.");
        }

        internal override Task NotificarAsync(string metodo, CancellationToken cancellationToken) =>
            EscreverAsync(Notificacao(metodo), cancellationToken);

        private async Task EscreverAsync(string mensagem, CancellationToken cancellationToken)
        {
            await entrada.WriteAsync((mensagem + "\n").AsMemory(), cancellationToken);
            await entrada.FlushAsync(cancellationToken);
        }
    }

    // Streamable HTTP: cada mensagem é um POST; a resposta é JSON ou um fluxo SSE do qual só a resposta ao id conta.
    private sealed class CanalHttp(HttpClient http, Uri url, string? credencial, OrcamentoDeBytes orcamento) : Canal
    {
        private string? sessao;

        internal override async Task<JsonElement> PedirAsync(int id, string metodo, JsonObject parametros,
            CancellationToken cancellationToken)
        {
            using var resposta = await EnviarAsync(Pedido(id, metodo, parametros), cancellationToken);
            if (id == 1 && resposta.Headers.TryGetValues("Mcp-Session-Id", out var valores) &&
                valores.SingleOrDefault() is { Length: > 0 and <= 256 } valor && valor.All(c => c is > ' ' and <= '~'))
                sessao = valor;
            var tipo = resposta.Content.Headers.ContentType?.MediaType;
            await using var corpo = await resposta.Content.ReadAsStreamAsync(cancellationToken);
            var linhas = new LinhasLimitadas(new StreamReader(corpo, Encoding.UTF8), orcamento);
            if (string.Equals(tipo, "application/json", StringComparison.OrdinalIgnoreCase))
            {
                var texto = new StringBuilder();
                while (await linhas.ProximaAsync(cancellationToken) is { } linha) texto.Append(linha).Append('\n');
                using var documento = Analisar(texto.ToString());
                return RespostaDe(documento.RootElement, id) ? Resultado(documento.RootElement, metodo) : throw Protocolo();
            }
            if (!string.Equals(tipo, "text/event-stream", StringComparison.OrdinalIgnoreCase)) throw Protocolo();
            var dados = new StringBuilder();
            while (await linhas.ProximaAsync(cancellationToken) is { } linha)
            {
                if (linha.StartsWith("data:", StringComparison.Ordinal))
                {
                    dados.Append(linha.AsSpan(linha.Length > 5 && linha[5] == ' ' ? 6 : 5)).Append('\n');
                    continue;
                }
                if (linha.Length > 0 || dados.Length == 0) continue;
                using var documento = Analisar(dados.ToString());
                dados.Clear();
                if (RespostaDe(documento.RootElement, id)) return Resultado(documento.RootElement, metodo);
            }
            throw new FalhaNoConectorException("O conector encerrou a conversa antes de responder.");
        }

        internal override async Task NotificarAsync(string metodo, CancellationToken cancellationToken)
        {
            using var resposta = await EnviarAsync(Notificacao(metodo), cancellationToken);
        }

        private async Task<HttpResponseMessage> EnviarAsync(string mensagem, CancellationToken cancellationToken)
        {
            using var pedido = new HttpRequestMessage(HttpMethod.Post, url)
            {
                Content = new StringContent(mensagem, new UTF8Encoding(false), "application/json")
            };
            pedido.Headers.Accept.ParseAdd("application/json");
            pedido.Headers.Accept.ParseAdd("text/event-stream");
            if (credencial is not null) pedido.Headers.Authorization = new AuthenticationHeaderValue("Bearer", credencial);
            if (sessao is not null) pedido.Headers.TryAddWithoutValidation("Mcp-Session-Id", sessao);
            if (VersaoNegociada is not null) pedido.Headers.TryAddWithoutValidation("MCP-Protocol-Version", VersaoNegociada);
            HttpResponseMessage resposta;
            try { resposta = await http.SendAsync(pedido, HttpCompletionOption.ResponseHeadersRead, cancellationToken); }
            catch (HttpRequestException) { throw new FalhaNoConectorException("Falha de rede ao contatar o conector."); }
            if (resposta.IsSuccessStatusCode) return resposta;
            var codigo = (int)resposta.StatusCode;
            resposta.Dispose();
            throw new FalhaNoConectorException($"O conector respondeu HTTP {codigo}.");
        }
    }
}
