using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Dante.Domain.Execucoes;

namespace Dante.Domain.Comunicacao;

// Tipo de um campo variável do modelo (#429, AD-127). O valor nunca é texto livre: cada tipo tem a sua forma.
public enum TipoDeCampoDoModelo
{
    // Uma linha, sem link nem domínio, até o tamanho declarado.
    Texto = 0,
    // Número inteiro, com sinal opcional.
    Inteiro = 1,
    // Exatamente um dos links declarados no modelo.
    Link = 2
}

public sealed record CampoDoModeloDeMensagem(string Nome, TipoDeCampoDoModelo Tipo, int TamanhoMaximo);

// Conteúdo de uma versão de modelo de mensagem (#429, AD-127): o texto, com marcadores {{campo}}, os campos tipados e os links
// declarados. Forma canônica em JSON (chaves em ordem ordinal, texto em NFC, \n, sem pontas) e hash dela.
//
// O hash da versão sem campos é o da AD-112 (SHA-256 do próprio texto): o conteúdo enviado é o texto exato, e uma autorização
// prévia que traz esse hash cobre o pedido. Com campos, é o SHA-256 da forma canônica com prefixo próprio: cada preenchimento é outro
// texto, nenhum texto tem esse hash, e o pedido pede aprovação individual (a autorização por projeto só cobre texto exato).
//
// Preencher recusa campo ausente, a mais, com quebra de linha ou caractere de controle, fora do tipo ou acima do tamanho; link
// que não é um dos declarados, em qualquer parte do texto final; e texto final acima do limite do catálogo.
public sealed class DefinicaoDoModeloDeMensagem
{
    public const int MaximoDeCampos = 20;
    public const int MaximoDeLinks = 10;
    public const int TamanhoMaximoDoCampo = 500;
    public const int TamanhoMaximoDoLink = 500;

    private static readonly Regex FormatoDoNomeDoCampo = new("^[a-z][a-z0-9_]{0,31}$", RegexOptions.CultureInvariant);
    private static readonly Regex Marcador = new(@"\{\{([a-z][a-z0-9_]{0,31})\}\}", RegexOptions.CultureInvariant);
    private static readonly Regex InteiroValido = new("^-?[0-9]{1,18}$", RegexOptions.CultureInvariant);
    // Caractere de rótulo de domínio: letras de qualquer escrita com as suas marcas combinantes (a vogal ा de भारत é Mc, não letra),
    // números, hífen, sublinhado, os juntores ZWNJ/ZWJ que a IDNA aceita e as metades de pares substitutos (letras fora do plano básico,
    // como 𝐜𝐨𝐦, que a IDNA mapeia para com). Na dúvida, o caractere é do rótulo: recusar a mais é o lado seguro.
    private const string CaractereDoNomeDeDominio = @"\p{L}\p{M}\p{N}\p{Pc}\-\u200C\u200D\uD800-\uDFFF";
    // Domínio: rótulos desses caracteres separados por ponto (também os pontos que a IDNA aceita: 。．｡), terminando num rótulo de
    // letras e marcas (ou xn--). Vale para golpe.com, gólpe.com, ｇｏｌｐｅ．ｃｏｍ, exemplo.भारत e golpe.𝐜𝐨𝐦. Para domínio solto, o
    // texto é conferido também na forma NFKC, que é a do mapeamento IDNA (golpe․com com o ponto de U+2024 vira golpe.com).
    private const string Dominio =
        @"(?<![" + CaractereDoNomeDeDominio + @"])[" + CaractereDoNomeDeDominio + @"]+(?:[.\u3002\uFF0E\uFF61][" + CaractereDoNomeDeDominio + @"]+)*" +
        @"[.\u3002\uFF0E\uFF61](?:[\p{L}\p{M}\u200C\u200D\uD800-\uDFFF]{2,}|xn--[a-z0-9\-]+)(?![" + CaractereDoNomeDeDominio + @"])";
    // Início de link com esquema (http://, mailto:, tel:…), www. ou domínio com extensão de destino (caminho, \\, porta, consulta ou
    // fragmento: loja.com/x, loja.com:8080, loja.com?x, loja.com#x, também depois do ponto da raiz DNS: loja.com./x): tudo isso precisa
    // estar declarado. A extensão do link vai até o
    // próximo espaço, com qualquer delimitador no meio (apóstrofo, aspas, colchetes, <>): só o espaço encerra. Domínio seguido só de
    // pontuação fixa do modelo (Visite loja.com: ou loja.com?) é domínio solto, não link (LinksDoTexto).
    private static readonly Regex LinkNoTexto = new(
        @"(?:\b[a-z][a-z0-9+.\-]*://\S+)|(?:\b(?:mailto|tel|sms|whatsapp|data|javascript):\S+)|(?:\bwww\.\S+)|(?:(?<dominio>" +
        Dominio + @")[.\u3002\uFF0E\uFF61]?[/\\:?#]\S*)|(?:(?<dominio>" + EnderecoIpv4 + @")[.\u3002\uFF0E\uFF61]?[/\\:?#]\S*)",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);
    // Esquema de URI sem autoridade // (sip:, mailto:, tel:, urn:, qualquer outro): letra seguida de letras, números, + . - e de dois
    // pontos colados a mais texto. Num trecho que um valor toca, isso é link e é recusado, conste ou não de uma lista de esquemas.
    private static readonly Regex EsquemaNoTexto = new(@"(?<![a-z0-9+.\-])[a-z][a-z0-9+.\-]*:(?=\S)",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);
    // Referência de rede sem esquema (//loja.com/x, \\loja.com, /\loja.com): duas barras, em qualquer combinação de / e \, coladas
    // a mais texto. Resolvida sobre o esquema da página (https://), aponta para o host que vier depois, qualquer que seja a grafia dele
    // (loja%2Ecom, IPv4 em decimal, rótulo que nenhuma expressão de domínio reconhece): por isso é recusada pelas barras, não pelo host.
    private static readonly Regex RedeSemEsquemaNoTexto = new(@"[/\\][/\\](?=\S)", RegexOptions.CultureInvariant);
    // Endereço IP literal (192.0.2.1, [2001:db8::1]): destino de rede sem nome de domínio. O IPv4 solto no texto fixo é como o domínio
    // solto; com extensão de destino (192.0.2.1/x, 192.0.2.1:8080) é link. O IPv6 entre colchetes só existe como destino: é sempre link.
    private const string EnderecoIpv4 = @"(?<![\p{N}.])\p{N}{1,3}(?:[.\u3002\uFF0E\uFF61]\p{N}{1,3}){3}(?![\p{N}])";
    private const string EnderecoIpv6 = @"\[[0-9a-f:.]*:[0-9a-f:.]*\]";
    private static readonly Regex EnderecoIpNoTexto = new(EnderecoIpv4 + "|" + EnderecoIpv6,
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);
    private static readonly Regex EnderecoIpv6NoTexto = new(EnderecoIpv6, RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);
    // Marca que ocupa o lugar de um link declarado na conferência de destinos: não é espaço, então um esquema colado a ele (sip:https://…)
    // continua sendo esquema seguido de texto, e não é caractere de domínio nem de link.
    private const char LugarDeLinkDeclarado = '\uFFFC';
    // Domínio solto (exemplo.com): num campo de texto nunca passa; na mensagem preenchida, só os que o próprio texto do modelo já tem.
    private static readonly Regex DominioNoTexto = new(Dominio, RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);
    private static readonly Regex LinkDeclaravel = new(@"^https://[^\s<>""']+$", RegexOptions.CultureInvariant);

    private DefinicaoDoModeloDeMensagem(string texto, IReadOnlyList<CampoDoModeloDeMensagem> campos, IReadOnlyList<string> links)
    {
        Texto = texto;
        Campos = campos;
        Links = links;
    }

    public string Texto { get; }
    public IReadOnlyList<CampoDoModeloDeMensagem> Campos { get; }
    public IReadOnlyList<string> Links { get; }
    public bool TextoFixo => Campos.Count == 0;

    public static int TamanhoMaximoDoConteudo => ParametroDoConteudo().Maximo;

    // ArgumentException com o motivo, sem repetir o conteúdo.
    public static DefinicaoDoModeloDeMensagem Criar(string texto, IEnumerable<CampoDoModeloDeMensagem>? campos,
        IEnumerable<string>? links)
    {
        var normalizado = Normalizar(texto ?? throw new ArgumentNullException(nameof(texto)));
        if (normalizado.Length == 0 || normalizado.Length > TamanhoMaximoDoConteudo)
            throw new ArgumentException($"O texto do modelo precisa ter de 1 a {TamanhoMaximoDoConteudo} caracteres.", nameof(texto));
        if (ContemControle(normalizado, permiteQuebra: true))
            throw new ArgumentException("O texto do modelo tem caractere de controle.", nameof(texto));
        if (InspecaoDeCredenciais.EmTexto(normalizado) is { } sinal)
            throw new ArgumentException($"O texto do modelo parece conter uma credencial ({sinal}).", nameof(texto));

        var listaDeCampos = (campos ?? []).ToList();
        if (listaDeCampos.Count > MaximoDeCampos)
            throw new ArgumentException($"No máximo {MaximoDeCampos} campos.", nameof(campos));
        var nomes = new HashSet<string>(StringComparer.Ordinal);
        foreach (var campo in listaDeCampos)
        {
            if (campo is null || campo.Nome is null || !FormatoDoNomeDoCampo.IsMatch(campo.Nome))
                throw new ArgumentException("Nome de campo inválido: até 32 caracteres minúsculos, números e _, começando por letra.",
                    nameof(campos));
            if (!nomes.Add(campo.Nome)) throw new ArgumentException($"Campo repetido: {campo.Nome}.", nameof(campos));
            if (!Enum.IsDefined(campo.Tipo)) throw new ArgumentException($"Tipo inválido no campo {campo.Nome}.", nameof(campos));
            if (campo.TamanhoMaximo < 1 || campo.TamanhoMaximo > TamanhoMaximoDoCampo)
                throw new ArgumentException($"O campo {campo.Nome} precisa de tamanho máximo de 1 a {TamanhoMaximoDoCampo}.", nameof(campos));
        }

        var listaDeLinks = new List<string>();
        foreach (var link in links ?? [])
        {
            var limpo = Normalizar(link ?? "");
            if (limpo.Length == 0 || limpo.Length > TamanhoMaximoDoLink || !LinkDeclaravel.IsMatch(limpo))
                throw new ArgumentException($"Link declarado inválido: use https://, até {TamanhoMaximoDoLink} caracteres.", nameof(links));
            if (InspecaoDeCredenciais.EmTexto(limpo) is not null)
                throw new ArgumentException("Um link declarado parece conter uma credencial.", nameof(links));
            if (listaDeLinks.Contains(limpo, StringComparer.Ordinal)) throw new ArgumentException("Link declarado repetido.", nameof(links));
            listaDeLinks.Add(limpo);
        }
        if (listaDeLinks.Count > MaximoDeLinks) throw new ArgumentException($"No máximo {MaximoDeLinks} links declarados.", nameof(links));

        // Os marcadores são exatamente os campos, e nada além deles usa chaves duplas.
        var usados = new HashSet<string>(StringComparer.Ordinal);
        foreach (Match marcador in Marcador.Matches(normalizado)) usados.Add(marcador.Groups[1].Value);
        var semMarcadores = Marcador.Replace(normalizado, " ");
        if (semMarcadores.Contains("{{", StringComparison.Ordinal) || semMarcadores.Contains("}}", StringComparison.Ordinal))
            throw new ArgumentException("O texto tem chaves duplas que não são um marcador {{campo}}.", nameof(texto));
        if (!usados.SetEquals(nomes))
            throw new ArgumentException("Cada campo aparece no texto como {{campo}}, e só campos declarados aparecem.", nameof(campos));
        if (listaDeCampos.Any(EhLink) && listaDeLinks.Count == 0)
            throw new ArgumentException("Campo de link exige ao menos um link declarado.", nameof(links));

        // Link do próprio texto precisa estar declarado; sem campos, os declarados são exatamente os do texto, e o texto decide o hash.
        var doTexto = LinksDoTexto(semMarcadores);
        foreach (var link in doTexto)
            if (!listaDeLinks.Contains(link, StringComparer.Ordinal))
                throw new ArgumentException("O texto tem um link não declarado.", nameof(texto));
        if (listaDeCampos.Count == 0 && !new HashSet<string>(doTexto, StringComparer.Ordinal).SetEquals(listaDeLinks))
            throw new ArgumentException("Sem campos, os links declarados são exatamente os do texto.", nameof(links));
        // A mesma regra de destino da mensagem preenchida vale para o texto fixo: fora dos links declarados, nenhum esquema (sip:, urn:,
        // qualquer um), link com extensão nem IPv6 literal, também na forma IDNA.
        if (TemDestinoNaoDeclarado(semMarcadores, listaDeLinks))
            throw new ArgumentException("O texto tem um link não declarado.", nameof(texto));

        listaDeCampos.Sort(CompararCampos);
        listaDeLinks.Sort(string.CompareOrdinal);
        return new DefinicaoDoModeloDeMensagem(normalizado, listaDeCampos, listaDeLinks);
    }

    // O texto final, com cada valor conferido. ArgumentException com o campo e o motivo, nunca com o valor.
    public string Preencher(IReadOnlyDictionary<string, string>? valores)
    {
        var recebidos = valores ?? new Dictionary<string, string>();
        foreach (var nome in recebidos.Keys)
            if (!Declarado(nome)) throw new ArgumentException("Campo não declarado no modelo (o nome recebido não é repetido aqui).");
        var conferidos = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var campo in Campos)
        {
            if (!recebidos.TryGetValue(campo.Nome, out var bruto) || bruto is null)
                throw new ArgumentException($"Campo {campo.Nome} ausente.");
            conferidos[campo.Nome] = Conferir(campo, bruto);
        }
        // Cada caractere do texto final sabe de onde veio (do modelo ou de um valor): a pontuação que encerra um link só é descartada
        // quando é do texto fixo do modelo.
        var montado = new StringBuilder(Texto.Length);
        var doValor = new List<bool>(Texto.Length);
        var posicao = 0;
        foreach (Match marcador in Marcador.Matches(Texto))
        {
            Acrescentar(montado, doValor, Texto.Substring(posicao, marcador.Index - posicao), deValor: false);
            Acrescentar(montado, doValor, conferidos[marcador.Groups[1].Value], deValor: true);
            posicao = marcador.Index + marcador.Length;
        }
        Acrescentar(montado, doValor, Texto[posicao..], deValor: false);
        var conteudo = Normalizar(montado.ToString());
        // Texto e valores já estão na forma final; se a junção mudar a composição, a origem de cada caractere se perde: recusado.
        if (!string.Equals(conteudo, montado.ToString(), StringComparison.Ordinal))
            throw new ArgumentException("A junção de um valor com o texto do modelo muda a composição dos caracteres.");
        if (conteudo.Length == 0 || conteudo.Length > TamanhoMaximoDoConteudo)
            throw new ArgumentException($"A mensagem preenchida precisa ter de 1 a {TamanhoMaximoDoConteudo} caracteres.");
        if (LinksDoTexto(conteudo, doValor).Any(NaoDeclarado))
            throw new ArgumentException("A mensagem preenchida tem um link não declarado.");
        if (TrechoTocadoPorValorInseguro(conteudo, doValor) || TemDestinoNaoDeclarado(conteudo, Links))
            throw new ArgumentException("A mensagem preenchida tem um link não declarado.");
        // Cada valor é conferido sozinho, mas a substituição junta valor e texto (Veja {{nome}}.com) ou dois valores ({{a}}.{{b}}):
        // fora dos links declarados, a mensagem preenchida só tem os domínios que o texto do modelo já tinha, nem um a mais.
        // Na forma IDNA (sem os invisíveis que ela ignora, em NFKC), nem domínio nem link a mais: golpe.c{{x}}om com o hífen invisível
        // U+00AD é golpe.com, e loja.com{{x}} com U+00AD:8080/pague é loja.com:8080/pague.
        var mensagem = SemLinksDeclarados(conteudo);
        var modelo = SemLinksDeclarados(Marcador.Replace(Texto, " "));
        if (!DominiosContidos(mensagem, modelo) || !DominiosContidos(FormaIdna(mensagem), FormaIdna(modelo)))
            throw new ArgumentException("A mensagem preenchida forma um domínio que o modelo não tem.");
        if (!LinksContidos(FormaIdna(mensagem), FormaIdna(modelo)))
            throw new ArgumentException("A mensagem preenchida tem um link não declarado.");
        return conteudo;
    }

    // O conteúdo é um preenchimento deste modelo: o texto exato, sem campos; com campos, algum conjunto de valores que passa por
    // Preencher e produz, byte a byte, este conteúdo. Procura toda divisão possível do conteúdo entre o texto fixo e os campos; acima
    // do orçamento de tentativas, não reconhece (recusar é o lado seguro).
    public bool ReconhecePreenchimento(string? conteudo)
    {
        if (conteudo is null) return false;
        if (TextoFixo) return string.Equals(Texto, conteudo, StringComparison.Ordinal);
        var fixos = new List<string>();
        var nomes = new List<string>();
        var posicao = 0;
        foreach (Match marcador in Marcador.Matches(Texto))
        {
            fixos.Add(Texto.Substring(posicao, marcador.Index - posicao));
            nomes.Add(marcador.Groups[1].Value);
            posicao = marcador.Index + marcador.Length;
        }
        fixos.Add(Texto[posicao..]);
        if (!conteudo.StartsWith(fixos[0], StringComparison.Ordinal) || !conteudo.EndsWith(fixos[^1], StringComparison.Ordinal))
            return false;
        var orcamento = new int[] { 20_000 };
        return Dividir(conteudo, fixos, nomes, 0, fixos[0].Length, new Dictionary<string, string>(StringComparer.Ordinal), orcamento);
    }

    private bool Dividir(string conteudo, List<string> fixos, List<string> nomes, int indice, int posicao,
        Dictionary<string, string> valores, int[] orcamento)
    {
        if (--orcamento[0] < 0) return false;
        if (indice == nomes.Count)
        {
            if (posicao != conteudo.Length) return false;
            try
            {
                return string.Equals(Preencher(valores), conteudo, StringComparison.Ordinal);
            }
            catch (ArgumentException)
            {
                return false;
            }
        }
        var nome = nomes[indice];
        var seguinte = fixos[indice + 1];
        var ultimo = indice + 1 == nomes.Count;
        if (valores.TryGetValue(nome, out var repetido))
        {
            var fim = posicao + repetido.Length;
            return fim <= conteudo.Length && string.CompareOrdinal(conteudo, posicao, repetido, 0, repetido.Length) == 0 &&
                SegueFixo(conteudo, fim, seguinte, ultimo) &&
                Dividir(conteudo, fixos, nomes, indice + 1, fim + seguinte.Length, valores, orcamento);
        }
        var maximo = 0;
        foreach (var campo in Campos)
            if (campo.Nome == nome) maximo = campo.TamanhoMaximo;
        for (var tamanho = 1; tamanho <= maximo && posicao + tamanho <= conteudo.Length; tamanho++)
        {
            var fim = posicao + tamanho;
            if (!SegueFixo(conteudo, fim, seguinte, ultimo)) continue;
            valores[nome] = conteudo[posicao..fim];
            if (Dividir(conteudo, fixos, nomes, indice + 1, fim + seguinte.Length, valores, orcamento)) return true;
            valores.Remove(nome);
            if (orcamento[0] < 0) return false;
        }
        return false;
    }

    private static bool SegueFixo(string conteudo, int fim, string fixo, bool ultimo) =>
        ultimo
            ? fim + fixo.Length == conteudo.Length && string.CompareOrdinal(conteudo, fim, fixo, 0, fixo.Length) == 0
            : fim + fixo.Length <= conteudo.Length && string.CompareOrdinal(conteudo, fim, fixo, 0, fixo.Length) == 0;

    // Forma canônica: chaves em ordem ordinal, sem espaços; campos por nome e links em ordem ordinal.
    public string JsonCanonico()
    {
        using var buffer = new MemoryStream();
        using (var json = new Utf8JsonWriter(buffer))
        {
            json.WriteStartObject();
            json.WriteStartArray("campos");
            foreach (var campo in Campos)
            {
                json.WriteStartObject();
                json.WriteString("nome", campo.Nome);
                json.WriteNumber("tamanho", campo.TamanhoMaximo);
                json.WriteString("tipo", NomeDoTipo(campo.Tipo));
                json.WriteEndObject();
            }
            json.WriteEndArray();
            json.WriteStartArray("links");
            foreach (var link in Links) json.WriteStringValue(link);
            json.WriteEndArray();
            json.WriteString("texto", Texto);
            json.WriteEndObject();
        }
        return Encoding.UTF8.GetString(buffer.ToArray());
    }

    // Com campos, a forma canônica leva um prefixo próprio: o hash nunca é o SHA-256 de um texto qualquer (nem do próprio JSON), então
    // nenhum conteúdo enviado tem o hash de um modelo com campos, e a autorização por projeto que o lista não cobre pedido nenhum.
    public string Hash() => TextoFixo
        ? AutorizacaoPrevia.HashDoModelo(Texto)
        : Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(PrefixoDoHashComCampos + JsonCanonico())));

    private const string PrefixoDoHashComCampos = "dante:mensagem:modelo-com-campos\n";

    // Relê a forma canônica gravada pelas mesmas validações.
    public static DefinicaoDoModeloDeMensagem Ler(string json)
    {
        using var documento = JsonDocument.Parse(json);
        var raiz = documento.RootElement;
        var campos = new List<CampoDoModeloDeMensagem>();
        foreach (var campo in raiz.GetProperty("campos").EnumerateArray())
            campos.Add(new CampoDoModeloDeMensagem(campo.GetProperty("nome").GetString()!, TipoPeloNome(campo.GetProperty("tipo").GetString()),
                campo.GetProperty("tamanho").GetInt32()));
        var links = new List<string>();
        foreach (var link in raiz.GetProperty("links").EnumerateArray()) links.Add(link.GetString()!);
        return Criar(raiz.GetProperty("texto").GetString()!, campos, links);
    }

    // ---- apoio ----

    private string Conferir(CampoDoModeloDeMensagem campo, string bruto)
    {
        // Antes de aparar: uma quebra de linha na ponta também é recusada, não removida em silêncio.
        if (ContemControle(bruto, permiteQuebra: false))
            throw new ArgumentException($"Campo {campo.Nome}: quebra de linha ou caractere de controle não é permitido.");
        var valor = bruto.Normalize(NormalizationForm.FormC).Trim();
        if (ContemControle(valor, permiteQuebra: false))
            throw new ArgumentException($"Campo {campo.Nome}: quebra de linha ou caractere de controle não é permitido.");
        if (valor.Length == 0 || valor.Length > campo.TamanhoMaximo)
            throw new ArgumentException($"Campo {campo.Nome}: precisa ter de 1 a {campo.TamanhoMaximo} caracteres.");
        if (valor.Contains("{{", StringComparison.Ordinal) || valor.Contains("}}", StringComparison.Ordinal))
            throw new ArgumentException($"Campo {campo.Nome}: chaves duplas não são permitidas.");
        switch (campo.Tipo)
        {
            case TipoDeCampoDoModelo.Inteiro when !InteiroValido.IsMatch(valor):
                throw new ArgumentException($"Campo {campo.Nome}: precisa ser um número inteiro.");
            case TipoDeCampoDoModelo.Link when !Links.Contains(valor, StringComparer.Ordinal):
                throw new ArgumentException($"Campo {campo.Nome}: link não declarado no modelo.");
            case TipoDeCampoDoModelo.Texto when TemLinkOuDominio(valor):
                throw new ArgumentException($"Campo {campo.Nome}: link não declarado no modelo.");
        }
        if (InspecaoDeCredenciais.EmTexto(valor) is { } sinal)
            throw new ArgumentException($"Campo {campo.Nome}: parece conter uma credencial ({sinal}).");
        return valor;
    }

    private bool Declarado(string nome)
    {
        foreach (var campo in Campos)
            if (campo.Nome == nome) return true;
        return false;
    }

    // Link ou domínio no texto como está ou na forma NFKC (a do mapeamento IDNA).
    private static bool TemLinkOuDominio(string valor)
    {
        foreach (var forma in FormasDeDestino(valor))
            if (LinkNoTexto.IsMatch(forma) || DominioNoTexto.IsMatch(forma) || EsquemaNoTexto.IsMatch(forma) ||
                EnderecoIpNoTexto.IsMatch(forma) || RedeSemEsquemaNoTexto.IsMatch(forma))
                return true;
        return false;
    }

    // As grafias em que um destino é conferido: o texto como está, a forma IDNA e a forma IDNA depois de desfazer a codificação por
    // porcentagem (loja%2Ecom é loja.com para quem resolve o endereço; %2F%2F são barras). A decodificação se repete até estabilizar
    // (%252E vira %2E e depois .). Recusar o que só aparece decodificado é o lado seguro.
    private static IEnumerable<string> FormasDeDestino(string texto)
    {
        yield return texto;
        yield return FormaIdna(texto);
        var decodificado = texto;
        for (var anterior = ""; !string.Equals(anterior, decodificado, StringComparison.Ordinal);)
        {
            anterior = decodificado;
            decodificado = Uri.UnescapeDataString(decodificado);
        }
        if (!string.Equals(decodificado, texto, StringComparison.Ordinal))
        {
            yield return decodificado;
            yield return FormaIdna(decodificado);
        }
    }

    // Cada trecho sem espaço da mensagem preenchida que tem ao menos um caractere vindo de um valor é conferido como um valor sozinho:
    // sem a pontuação fixa das pontas, ou é exatamente um link declarado, ou não tem link, domínio, esquema nem endereço IP. Assim o que
    // um valor cola num domínio ou link do texto fixo (loja.com{{x}} com ./pague ou :8080, https://x/a{{x}} com 'b) nunca escapa por uma
    // forma que a expressão do link não previu: o trecho inteiro é que precisa ser inofensivo.
    private bool TrechoTocadoPorValorInseguro(string conteudo, IReadOnlyList<bool> doValor)
    {
        var inicio = 0;
        while (inicio < conteudo.Length)
        {
            if (char.IsWhiteSpace(conteudo[inicio])) { inicio++; continue; }
            var fim = inicio;
            var tocado = false;
            while (fim < conteudo.Length && !char.IsWhiteSpace(conteudo[fim])) tocado |= doValor[fim++];
            if (tocado)
            {
                var a = inicio;
                var b = fim;
                while (a < b && !doValor[a] && PontuacaoInicial(conteudo[a])) a++;
                while (b > a && !doValor[b - 1] && PontuacaoFinal(conteudo[b - 1])) b--;
                var trecho = conteudo[a..b];
                if (!Links.Contains(trecho, StringComparer.Ordinal) && TemLinkOuDominio(trecho)) return true;
                // O trecho intacto também: a pontuação fixa das pontas pode ser parte do destino ([{{x}}]/pague com um IPv6). Os links
                // declarados saem dele, para que ({{link}}) continue valendo.
                if (TemLinkOuDominio(SubstituirLinks(conteudo[inicio..fim], Links, ' '))) return true;
            }
            inicio = fim;
        }
        return false;
    }

    private static bool PontuacaoInicial(char c) =>
        c is '(' or '[' or '{' or '<' or '\'' or '"' or '\u2018' or '\u201C' or '\u00AB' or '¡' or '¿';

    // A forma do mapeamento IDNA: sem os ignoráveis (hífen invisível U+00AD, zero-width, juntores, seletores de variação, tags…), que
    // ela descarta, e em NFKC (golpe․com e ｇｏｌｐｅ．ｃｏｍ viram golpe.com). Remove antes e depois da compatibilidade, que pode
    // expor outro ignorável. Remover a mais só recusa a mais: é o lado seguro.
    private static string FormaIdna(string texto) =>
        SemIgnoraveis(SemIgnoraveis(texto).Normalize(NormalizationForm.FormKC)).Normalize(NormalizationForm.FormKC);

    private static string SemIgnoraveis(string texto)
    {
        var forma = new StringBuilder(texto.Length);
        foreach (var escalar in texto.EnumerateRunes())
            if (!DestinatarioDaMensagem.Invisivel(escalar)) forma.Append(escalar.ToString());
        return forma.ToString();
    }

    // Destino de rede fora dos links declarados, no texto como está, na forma IDNA e decodificado: link reconhecido (esquema com //,
    // www., domínio ou IPv4 com extensão), esquema sem // seguido de texto, referência de rede sem esquema (//host) ou IPv6 literal. Domínio e IPv4 soltos não são destino aqui (são contados e
    // conferidos à parte). Vale igual para o texto fixo do modelo e para a mensagem preenchida inteira.
    private static bool TemDestinoNaoDeclarado(string texto, IReadOnlyList<string> links)
    {
        var resto = SubstituirLinks(texto, links, LugarDeLinkDeclarado);
        foreach (var forma in FormasDeDestino(resto))
            if (LinksDoTexto(forma).Count > 0 || EsquemaNoTexto.IsMatch(forma) || EnderecoIpv6NoTexto.IsMatch(forma) ||
                RedeSemEsquemaNoTexto.IsMatch(forma))
                return true;
        return false;
    }

    private static string SubstituirLinks(string texto, IReadOnlyList<string> links, char marca)
    {
        var ordenados = new List<string>(links);
        ordenados.Sort(MaisLongoPrimeiro);
        foreach (var link in ordenados) texto = texto.Replace(link, marca.ToString(), StringComparison.Ordinal);
        return texto;
    }

    private bool NaoDeclarado(string link) => !Links.Contains(link, StringComparer.Ordinal);

    // O texto com cada ocorrência dos links declarados trocada por um espaço (o domínio de dentro de um link declarado é dele).
    private string SemLinksDeclarados(string texto)
    {
        // O mais longo primeiro: um link declarado que é prefixo de outro não deixa sobra do maior.
        return SubstituirLinks(texto, Links, ' ');
    }

    private static int MaisLongoPrimeiro(string a, string b) => b.Length != a.Length ? b.Length - a.Length : string.CompareOrdinal(a, b);

    // Cada domínio da mensagem, contado com repetição, aparece no modelo ao menos as mesmas vezes (sem diferenciar caixa).
    private static bool DominiosContidos(string mensagem, string modelo)
    {
        var doModelo = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (Match dominio in DominioNoTexto.Matches(modelo))
            doModelo[dominio.Value] = doModelo.GetValueOrDefault(dominio.Value) + 1;
        foreach (Match dominio in DominioNoTexto.Matches(mensagem))
        {
            if (doModelo.GetValueOrDefault(dominio.Value) == 0) return false;
            doModelo[dominio.Value]--;
        }
        return true;
    }

    // Cada link da mensagem, contado com repetição, aparece no modelo ao menos as mesmas vezes (byte a byte: o caminho distingue caixa).
    private static bool LinksContidos(string mensagem, string modelo)
    {
        var doModelo = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var link in LinksDoTexto(modelo)) doModelo[link] = doModelo.GetValueOrDefault(link) + 1;
        foreach (var link in LinksDoTexto(mensagem))
        {
            if (doModelo.GetValueOrDefault(link) == 0) return false;
            doModelo[link]--;
        }
        return true;
    }

    private static bool EhLink(CampoDoModeloDeMensagem campo) => campo.Tipo == TipoDeCampoDoModelo.Link;

    // O link vai do início reconhecido até o próximo espaço. Só a pontuação e o fechamento finais do texto fixo saem do destino
    // (Veja https://x/a! ou "https://x/a"); um caractere vindo de um valor, qualquer que seja, fica no destino e encerra o descarte
    // (Veja https://x/a{{nome}} com "!" ou "'b" é o destino /a! ou /a'b, não /a). Sem origem, todo o texto é do modelo.
    private static List<string> LinksDoTexto(string texto, IReadOnlyList<bool>? doValor = null)
    {
        var links = new List<string>();
        foreach (Match link in LinkNoTexto.Matches(texto))
        {
            var fim = link.Index + link.Length;
            while (fim > link.Index && PontuacaoFinal(texto[fim - 1]) && (doValor is null || !doValor[fim - 1])) fim--;
            // Domínio do texto seguido só de pontuação fixa: domínio solto (contado em DominiosContidos), não link.
            var dominio = link.Groups["dominio"];
            if (dominio.Success && fim <= dominio.Index + dominio.Length) continue;
            links.Add(texto[link.Index..fim]);
        }
        return links;
    }

    private static bool PontuacaoFinal(char c) =>
        c is '.' or ',' or ';' or ':' or '!' or '?' or ')' or ']' or '}' or '>' or '\'' or '"' or '\u2019' or '\u201D' or '\u00BB';

    private static void Acrescentar(StringBuilder texto, List<bool> origem, string parte, bool deValor)
    {
        texto.Append(parte);
        for (var i = 0; i < parte.Length; i++) origem.Add(deValor);
    }

    private static int CompararCampos(CampoDoModeloDeMensagem a, CampoDoModeloDeMensagem b) => string.CompareOrdinal(a.Nome, b.Nome);

    private static bool ContemControle(string texto, bool permiteQuebra)
    {
        foreach (var c in texto)
            if ((char.IsControl(c) && !(permiteQuebra && c == '\n')) || c is '\u2028' or '\u2029' or '\u0085')
                return true;
        return false;
    }

    // A mesma forma do payload (PayloadDaAcao): NFC, \n e sem pontas.
    public static string Normalizar(string texto) =>
        texto.Normalize(NormalizationForm.FormC).Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n').Trim();

    private static ParametroDaAcao ParametroDoConteudo()
    {
        foreach (var parametro in CatalogoDeAcoes.EnviarMensagem.Parametros)
            if (parametro.Nome == "conteudo") return parametro;
        throw new InvalidOperationException("mensagem.enviar sem conteudo no catálogo.");
    }

    private static string NomeDoTipo(TipoDeCampoDoModelo tipo) => tipo switch
    {
        TipoDeCampoDoModelo.Texto => "texto",
        TipoDeCampoDoModelo.Inteiro => "inteiro",
        TipoDeCampoDoModelo.Link => "link",
        _ => throw new ArgumentOutOfRangeException(nameof(tipo))
    };

    private static TipoDeCampoDoModelo TipoPeloNome(string? nome) => nome switch
    {
        "texto" => TipoDeCampoDoModelo.Texto,
        "inteiro" => TipoDeCampoDoModelo.Inteiro,
        "link" => TipoDeCampoDoModelo.Link,
        _ => throw new FormatException("Tipo de campo desconhecido.")
    };
}
