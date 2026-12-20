using System.Text;
using System.Text.Json;
using Dante.Application.SegurancaDoBrain;
using Dante.Domain.Execucoes;

namespace Dante.Tests;

// #459 (AD-145). Todas as credenciais são sintéticas.
public sealed class InspecaoDeCredenciaisTests
{
    // O mesmo conteúdo pelos três caminhos das ações novas: mensagem, argumento de conector sob chave neutra e célula de planilha.
    private static IEnumerable<(string Caminho, SinalDeCredencial? Sinal)> Caminhos(string texto)
    {
        yield return ("mensagem", InspecaoDeCredenciais.EmTexto(texto));
        yield return ("argumento", InspecaoDeCredenciais.EmJson(JsonSerializer.Serialize(new { dados = new { nota = texto } })));
        yield return ("célula", InspecaoDeCredenciais.EmJson(JsonSerializer.Serialize(new[] { new[] { "ana", texto } })));
        // Serializado dentro de um texto, com os escapes do JSON.
        yield return ("JSON em texto", InspecaoDeCredenciais.EmTexto(JsonSerializer.Serialize(new { nota = texto })));
    }

    private static void Recusado(string texto) =>
        Assert.All(Caminhos(texto), c => Assert.True(c.Sinal is not null, $"passou em {c.Caminho}: {texto}"));

    // Célula e JSON em texto têm regra mais dura, conferida à parte.
    private static void Aceito(string texto) =>
        Assert.All(Caminhos(texto).Take(2), c => Assert.True(c.Sinal is null, $"recusado em {c.Caminho} ({c.Sinal}): {texto}"));

    // Os achados das seis revisões da E10 (#407), na ordem.
    [Theory]
    [InlineData("Authorization: Bearer opaco")]
    [InlineData("senha=abc")]
    [InlineData("senha:  abc")]
    [InlineData("Authorization: Basic\tYW5hOmFiYw==")]
    [InlineData("senha=false-abc")]
    [InlineData("use Bearer abc1234 na chamada")]
    [InlineData("Server=db;Uid=ana;Pwd=abc;")]
    [InlineData("Server=db;Uid=ana;Pwd=false;")]
    [InlineData("Server=db;Uid=ana;Pwd=null;")]
    [InlineData("Server=db;Pwd=,abc;")]
    [InlineData("Server=db;Pwd=]abc;")]
    [InlineData("Server=db;Pwd=}abc;")]
    public void AchadosDasRevisoesDaE10SaoRecusadosEmTodosOsCaminhos(string texto) => Recusado(texto);

    // A garantia que faltava: com nome e atribuição, nada no valor muda a decisão.
    [Fact]
    public void NenhumValorEscapaPeloInicioPeloTamanhoNemPeloLiteral()
    {
        string[] nomes = ["senha", "Senha do banco", "DB_PASSWORD", "dbPassword", "Pwd", "token", "client_secret", "x-api-key", "chave de API"];
        string[] atribuicoes = [":", "=", ": ", " = ", "：", " => ", ":\n", "\t"];
        var valores = Enumerable.Range(33, 94).Select(c => (char)c).SelectMany(c => new[] { $"{c}", $"{c}abc", $"{c}{c}{c}" })
            .Concat(["false", "true", "null", "none", "0", "false;", "null,", "\u00A0abc", "ção", "密码", "secret://host/", "secret://host/A-b",
                "secret://outro/NOME", "xsecret://host/NOME"]).ToArray();
        foreach (var nome in nomes)
            foreach (var atribuicao in atribuicoes)
                foreach (var valor in valores)
                    Assert.True(InspecaoDeCredenciais.EmTexto(nome + atribuicao + valor) is not null, $"passou: {nome}{atribuicao}{valor}");
        foreach (var valor in valores) Assert.True(InspecaoDeCredenciais.EmTexto("use Bearer " + valor) is not null, $"passou: Bearer {valor}");
    }

    [Fact]
    public void OQueAProtecaoAtualRecusaTambemEhRecusado()
    {
        string[] pecas =
        [
            "password", "senha", "token", "api_key", "api-key", "apikey", "secret", "Resenha", "x", "ana", "db", " ", "\n", "\t", "\"", "'", ":", "=",
            ";", ",", ".", "?", "{", "}", "abcd", "false", "://", "@", "/", "secret://host/NOME", "ghp_" + new string('a', 20), "sk-" + new string('b', 20),
            "-----BEGIN PRIVATE KEY-----", "eyJh.eyJi.c", "postgres://ana:abc@db", "--", "-", "_", "%3D", "\u200B", "SENHA", "ToKeN"
        ];
        var sorteio = new Random(459);
        var recusados = 0;
        for (var i = 0; i < 60_000; i++)
        {
            var texto = string.Concat(Enumerable.Range(0, sorteio.Next(1, 9)).Select(_ => pecas[sorteio.Next(pecas.Length)]));
            if (!ProtecaoDeSegredos.ContemSegredo(texto)) continue;
            recusados++;
            Assert.True(InspecaoDeCredenciais.EmTexto(texto) is not null, "passou: " + JsonSerializer.Serialize(texto));
        }
        Assert.True(recusados > 5_000, $"só {recusados} textos exercitaram a comparação");
    }

    [Theory]
    [InlineData("senha%3Dabc")]
    [InlineData("senha%253Dabc")]
    [InlineData("<b>Senha</b>: abc")]
    [InlineData("senha&#58; abc")]
    [InlineData("s\u200Benha: abc")]
    [InlineData("ＳＥＮＨＡ＝abc")]
    [InlineData("mysql --password abc")]
    [InlineData("| usuário | senha |\n| ana | abc |")]
    [InlineData("<password>abc</password>")]
    [InlineData("redis://:abc@host")]
    [InlineData("{\"\\u0073enha\":\"abc\"}")]
    [InlineData("token=secret://host/NOME;Pwd=abc")]
    [InlineData("token=secret://host/NOME abc")]
    [InlineData("token=secret://host/NOME\nabc")]
    [InlineData("token=secret://host/NOME)abc")]
    [InlineData("token=secret://host/NOME\u200Babc")]
    [InlineData("senha=\uE000abc")]
    public void OutrasFormasDeEscreverAAtribuicaoSaoRecusadas(string texto) => Recusado(texto);

    [Theory]
    [InlineData("Olá, Ana! A proposta segue em anexo: 3 páginas, R$ 1.200,00.")]
    [InlineData("Esqueceu sua senha? Responda a esta mensagem: ajudamos você.")]
    [InlineData("Vamos trocar a senha amanhã.\nHorário: 10:30")]
    [InlineData("Chave PIX: ana@example.com")]
    [InlineData("O plano Basic mensal custa menos: veja a tabela.")]
    [InlineData("O portador (bearer) assina.")]
    [InlineData("senha: ")]
    [InlineData("senha=\"\"")]
    [InlineData("token=secret://host/API_TOKEN")]
    [InlineData("Server=db;Uid=ana;Pwd=secret://host/BANCO;Timeout=5")]
    [InlineData("https://example.com/pagina?origem=email")]
    [InlineData("max_tokens: 4096")]
    [InlineData("Commit 4bd50f5d1a2b3c4d5e6f708192a3b4c5d6e7f809: pronto.")]
    public void ConteudoComumVazioOuPorReferenciaPassa(string texto) => Aceito(texto);

    [Theory]
    [InlineData("{\"senha\":null}")]
    [InlineData("{\"senha\":false,\"token\":true}")]
    [InlineData("{\"senha\":\"\",\"token\":\"  \"}")]
    [InlineData("{\"senha\":\"secret://host/BANCO\"}")]
    [InlineData("{\"max_tokens\":100,\"assunto\":\"Redefinir senha\",\"corpo\":\"Olá\"}")]
    [InlineData("{\"nome\":\"Ana\",\"valor\":10}")]
    [InlineData("[[\"nome\",\"total\"],[\"ana\",12.5],[null,true]]")]
    public void JsonSemCredencialPassaComNulosEBooleanosReais(string json) => Assert.Null(InspecaoDeCredenciais.EmJson(json));

    [Theory]
    [InlineData("{\"senha\":\"false\"}", SinalDeCredencial.ValorAtribuido)]
    [InlineData("{\"senha\":\" a\"}", SinalDeCredencial.ValorAtribuido)]
    [InlineData("{\"senha\":0}", SinalDeCredencial.ValorAtribuido)]
    [InlineData("{\"senha\":\"secret://host/BANCO abc\"}", SinalDeCredencial.ValorAtribuido)]
    [InlineData("{\"credenciais\":{\"usuario\":\"ana\"}}", SinalDeCredencial.ValorAtribuido)]
    [InlineData("{\"a\":[{\"pwd\":[[\"x\"]]}]}", SinalDeCredencial.ValorAtribuido)]
    [InlineData("{\"senha=abc\":1}", SinalDeCredencial.ValorAtribuido)]
    [InlineData("{\"headers\":[{\"name\":\"Authorization\",\"value\":\"abc\"}]}", SinalDeCredencial.CampoDeclarado)]
    [InlineData("[[\"usuário\",\"senha\"],[\"ana\",\"abc\"]]", SinalDeCredencial.CampoDeclarado)]
    [InlineData("[[\"Senha do banco\",\"abc\"]]", SinalDeCredencial.CampoDeclarado)]
    [InlineData("{\"nota\":\"\\ud800\"}", SinalDeCredencial.Ilegivel)]
    [InlineData("{\"nota\":", SinalDeCredencial.Ilegivel)]
    public void JsonComCredencialERecusadoComOMotivo(string json, SinalDeCredencial sinal) =>
        Assert.Equal(sinal, InspecaoDeCredenciais.EmJson(json));

    // O que não dá para ler até o fim não sai.
    [Fact]
    public void AninhamentoEDecodificacaoSemFimSaoRecusados()
    {
        Assert.Equal(SinalDeCredencial.Ilegivel, InspecaoDeCredenciais.EmJson(new string('[', 40) + new string(']', 40)));
        Assert.Equal(SinalDeCredencial.Ilegivel, InspecaoDeCredenciais.EmTexto(new string('[', 200) + new string(']', 200)));
        Assert.Equal(SinalDeCredencial.Ilegivel, InspecaoDeCredenciais.EmTexto("a%2525252525b"));
        Assert.Equal(SinalDeCredencial.Ilegivel, InspecaoDeCredenciais.EmTexto("a\ud800b"));
        var texto = new StringBuilder("senha abc");
        for (var i = 0; i < 3; i++) texto = new StringBuilder(JsonSerializer.Serialize(new { nota = texto.ToString() }));
        Assert.Null(InspecaoDeCredenciais.EmTexto(texto.ToString()));
    }

    // Todos os nomes da lista, lidos da própria lista: um nome novo entra no teste sem editá-lo.
    private static IEnumerable<string> NomesDaLista()
    {
        var tipo = typeof(InspecaoDeCredenciais).Assembly.GetType("Dante.Domain.Execucoes.NomesDeCredencial", throwOnError: true)!;
        object Campo(string nome) => tipo.GetField(nome, System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!
            .GetValue(null)!;
        var palavras = (IEnumerable<string>)Campo("Palavras");
        var finais = ((string[])Campo("Finais")).Select(f => "db" + f);
        var pares = (string[])Campo("Pares");
        var depoisDeChave = ((IEnumerable<string>)Campo("DepoisDeChave")).Select(p => "chave de " + p);
        var nomes = palavras.Concat(finais).Concat(pares).Concat(depoisDeChave).ToArray();
        Assert.True(nomes.Length > 50);
        return nomes;
    }

    // #407: "--" no meio da frase recomeçava a leitura dos nomes, e a atribuição depois da opção passava. O nome já reconhecido vale até o
    // fim da frase; a opção só acrescenta o espaço como atribuição.
    [Fact]
    public void OpcaoDeLinhaDeComandoNaoApagaONomeJaLidoNaFrase()
    {
        string[] opcoes = ["--force", "--verbose", "--db-host", "--x", "--password", "--token", "--api-key"];
        // Cada operador da AD-145 (:, =, >, |, tabulação e as formas de compatibilidade) colado na opção, e também com espaço antes e depois.
        string[] atribuicoes = [":", "=", ">", "|", "\t", "：", "＝", "＞", "｜", "=>", "|>", ":=", ":\n",
            ": ", "= ", "> ", "| ", " :", " =", " >", " |", " = ", " => ", " > ", " | ", " "];
        foreach (var nome in NomesDaLista())
            foreach (var opcao in opcoes)
                foreach (var atribuicao in atribuicoes)
                    foreach (var texto in new[] { $"{nome} {opcao}{atribuicao}abc", $"{nome} do banco {opcao} {opcao}{atribuicao}abc" })
                        Assert.True(InspecaoDeCredenciais.EmTexto(texto) is not null, "passou: " + JsonSerializer.Serialize(texto));
        // A opção que é nome de credencial continua valendo sozinha, e o fim da frase continua encerrando o nome.
        Assert.NotNull(InspecaoDeCredenciais.EmTexto("mysql --password abc"));
        Assert.Null(InspecaoDeCredenciais.EmTexto("Troque a senha. Rode --force: sim"));
        Assert.Null(InspecaoDeCredenciais.EmTexto("Use --force: sim"));
    }

    // O limite declarado na AD-145: credencial em frase corrida, sem atribuição, não é reconhecida. Mudar isto é mudar a decisão.
    [Theory]
    [InlineData("a senha é abc")]
    [InlineData("entre com abc na senha")]
    public void FraseCorridaSemAtribuicaoFicaForaDoContrato(string texto) => Assert.Null(InspecaoDeCredenciais.EmTexto(texto));
}
