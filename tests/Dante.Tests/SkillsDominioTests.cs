using Dante.Domain.Catalogo;
using Dante.Domain.Execucoes;

namespace Dante.Tests;

// #408 (AD-115): conteúdo de skill só com instruções, versões imutáveis com hash e ativação humana pelo hash.
public sealed class SkillsDominioTests
{
    private static readonly DateTimeOffset Agora = new(2027, 1, 10, 12, 0, 0, TimeSpan.Zero);

    internal const string SkillMd = """
        ---
        name: qualificar-contato
        description: "Qualifica um contato novo antes da proposta."
        ---

        # Qualificar contato

        1. Confirme a empresa e o cargo.
        2. Use o roteiro em roteiros/perguntas.md.
        """;

    internal static ConteudoDaSkill Conteudo(string instrucoes = "Confirme a empresa e o cargo.",
        params ArquivoDeApoioDaSkill[] arquivos) =>
        new("qualificar-contato", "Qualifica um contato novo.", instrucoes, arquivos);

    [Fact]
    public void SkillMdViraConteudoComHashEstavelEntreQuebrasDeLinha()
    {
        var arquivo = new ArquivoDeApoioDaSkill("roteiros/perguntas.md", "- Qual o tamanho da equipe?\n");
        var unix = FormatoSkillMd.Ler(SkillMd, [arquivo]);
        Assert.Equal(("qualificar-contato", "Qualifica um contato novo antes da proposta."), (unix.Nome, unix.Descricao));
        Assert.StartsWith("# Qualificar contato", unix.Instrucoes);
        var windows = FormatoSkillMd.Ler("\uFEFF" + SkillMd.Replace("\n", "\r\n"),
            [arquivo with { Conteudo = arquivo.Conteudo.Replace("\n", "\r\n") }]);
        Assert.Equal(unix.Hash(), windows.Hash());
        Assert.Matches("^[0-9a-f]{64}$", unix.Hash());
        // A ordem dos arquivos não muda o hash; o conteúdo sim.
        var outro = new ArquivoDeApoioDaSkill("a.txt", "x");
        Assert.Equal(Conteudo("i", arquivo, outro).Hash(), Conteudo("i", outro, arquivo).Hash());
        Assert.NotEqual(Conteudo("i", arquivo).Hash(), Conteudo("i ", arquivo with { Conteudo = "y" }).Hash());
        var relido = ConteudoDaSkill.Ler(unix.JsonCanonico());
        Assert.Equal((unix.Hash(), unix.JsonCanonico()), (relido.Hash(), relido.JsonCanonico()));
    }

    // A skill não muda permissões: o cabeçalho só aceita name e description, e o conteúdo não tem outro campo.
    [Theory]
    [InlineData("allowed-tools: Bash")]
    [InlineData("permissions: write")]
    [InlineData("model: opus")]
    [InlineData("hooks: x")]
    [InlineData("disable-model-invocation: true")]
    [InlineData("license: MIT")]
    public void CabecalhoComOutraChaveERecusado(string linha)
    {
        var erro = Assert.Throws<ArgumentException>(() =>
            FormatoSkillMd.Ler(SkillMd.Replace("---\n\n", linha + "\n---\n\n"), []));
        Assert.Contains("só aceita name e description", erro.Message);
        Assert.Equal(["Arquivos", "Descricao", "Instrucoes", "Nome"],
            typeof(ConteudoDaSkill).GetProperties(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance).Select(propriedade => propriedade.Name).Order(StringComparer.Ordinal));
    }

    [Theory]
    [InlineData("sem cabeçalho")]
    [InlineData("---\nname: so-nome\n---\ncorpo")]
    [InlineData("---\nname: x\ndescription: d\n---\ncorpo")]
    [InlineData("---\nname: Maiusculo\ndescription: d\n---\ncorpo")]
    [InlineData("---\nname: nome-ok\ndescription: >\n  dobrado\n---\ncorpo")]
    [InlineData("---\nname: nome-ok\ndescription: d\ncorpo sem fechamento")]
    [InlineData("---\nname: nome-ok\ndescription: d\n---\n   ")]
    [InlineData("---\nname: nome-ok\nname: outro\ndescription: d\n---\ncorpo")]
    public void SkillMdMalFormadoERecusado(string texto) =>
        Assert.Throws<ArgumentException>(() => FormatoSkillMd.Ler(texto, []));

    [Theory]
    [InlineData("../fora.md")]
    [InlineData("a/../../fora.md")]
    [InlineData("/etc/passwd.txt")]
    [InlineData("pasta\\arquivo.md")]
    [InlineData(".oculto.md")]
    [InlineData("a/./b.md")]
    [InlineData("a//b.md")]
    [InlineData("C:/x.md")]
    [InlineData("script.sh")]
    [InlineData("script.py")]
    [InlineData("imagem.png")]
    [InlineData("programa.exe")]
    [InlineData("sem-extensao")]
    [InlineData("README.MD")]
    [InlineData("skill.md")]
    [InlineData("a/b/c/d/e.md")]
    public void CaminhoForaDaPastaScriptOuBinarioERecusado(string caminho)
    {
        Assert.Throws<ArgumentException>(() => ConteudoDaSkill.ValidarNomeDeArquivo(caminho));
        Assert.Throws<ArgumentException>(() => Conteudo("i", new ArquivoDeApoioDaSkill(caminho, "texto")));
    }

    [Fact]
    public void TamanhoQuantidadeEControleSaoLimitados()
    {
        var grande = new string('a', ConteudoDaSkill.MaximoDeBytesPorArquivo + 1);
        Assert.Throws<ArgumentException>(() => Conteudo(grande));
        Assert.Throws<ArgumentException>(() => Conteudo("i", new ArquivoDeApoioDaSkill("g.md", grande)));
        // Acentos contam em bytes: 32 Ki "ç" são 64 KiB e passam; um a mais não.
        Conteudo("i", new ArquivoDeApoioDaSkill("ok.md", new string('ç', 32 * 1024 - 1)));
        Assert.Throws<ArgumentException>(() => Conteudo("i", new ArquivoDeApoioDaSkill("g.md", new string('ç', 32 * 1024 + 1))));
        var quase = new string('a', ConteudoDaSkill.MaximoDeBytesPorArquivo - 10);
        Assert.Throws<ArgumentException>(() => Conteudo("i",
            Enumerable.Range(0, 5).Select(indice => new ArquivoDeApoioDaSkill($"p{indice}.md", quase)).ToArray()));
        Assert.Throws<ArgumentException>(() => Conteudo("i",
            Enumerable.Range(0, ConteudoDaSkill.MaximoDeArquivos + 1).Select(indice => new ArquivoDeApoioDaSkill($"p{indice}.md", "x"))
                .ToArray()));
        Assert.Throws<ArgumentException>(() => Conteudo("com \0 nulo"));
        Assert.Throws<ArgumentException>(() => Conteudo("i", new ArquivoDeApoioDaSkill("e.md", "escape \u001b[31m")));
        Assert.Throws<ArgumentException>(() => Conteudo("i", new ArquivoDeApoioDaSkill("a.md", "x"), new ArquivoDeApoioDaSkill("A.md", "y")));
        Assert.Throws<ArgumentException>(() => new ConteudoDaSkill("nome-ok", "duas\nlinhas", "i", []));
        Assert.Throws<ArgumentException>(() => new ConteudoDaSkill("nome-ok", new string('d', 1025), "i", []));
    }

    // Credencial em qualquer texto da skill é recusada pela InspecaoDeCredenciais (AD-145), a mesma regra das ações.
    [Theory]
    [InlineData("token: abcdef123456")]
    [InlineData("Senha do CRM: x")]
    [InlineData("Use ghp_abcdefghijklmnopqrstuvwxyz0123 no acesso")]
    [InlineData("-----BEGIN OPENSSH PRIVATE KEY-----")]
    [InlineData("Authorization: Bearer abc")]
    [InlineData("baixe de https://usuario:senha123@exemplo.com/arquivo")]
    public void CredencialEmQualquerTextoERecusada(string texto)
    {
        Assert.NotNull(InspecaoDeCredenciais.EmTexto(texto));
        Assert.Contains("credencial", Assert.Throws<ArgumentException>(() => Conteudo(texto)).Message);
        Assert.Throws<ArgumentException>(() => Conteudo("i", new ArquivoDeApoioDaSkill("apoio.md", "linha\n" + texto)));
        Assert.Throws<ArgumentException>(() => new ConteudoDaSkill("nome-ok", texto, "i", []));
        // Referência a segredo não é credencial.
        Conteudo("Use secret://host/CRM_TOKEN");
    }

    // O nome e os caminhos também são gravados e entregues: passam pela mesma InspecaoDeCredenciais, na criação e na
    // releitura, e a recusa não repete o valor.
    [Theory]
    [InlineData("sk-abcdefghijklmnopqrst")]
    [InlineData("glpat-abcdefghijklmnopqrst")]
    public void CredencialNoNomeOuNoCaminhoERecusadaSemEcoar(string valor)
    {
        Assert.NotNull(InspecaoDeCredenciais.EmTexto(valor));
        Assert.False(Skill.NomeValido(valor));
        foreach (var erro in new[]
                 {
                     Assert.Throws<ArgumentException>(() => new Skill(valor, 1, Agora)),
                     Assert.Throws<ArgumentException>(() => new ConteudoDaSkill(valor, "d", "i", [])),
                     Assert.Throws<ArgumentException>(() => FormatoSkillMd.Ler(SkillMd.Replace("qualificar-contato", valor), [])),
                     Assert.Throws<ArgumentException>(() => Conteudo("i", new ArquivoDeApoioDaSkill(valor + ".md", "x"))),
                     Assert.Throws<ArgumentException>(() => Conteudo("i", new ArquivoDeApoioDaSkill(valor + "/a.md", "x"))),
                     Assert.Throws<ArgumentException>(() => ConteudoDaSkill.ValidarNomeDeArquivo(valor + ".txt"))
                 })
        {
            Assert.Contains("credencial", erro.Message);
            Assert.DoesNotContain(valor, erro.Message);
        }
        Assert.Throws<ArgumentException>(() => new ConcessaoDeSkill(valor, new string('a', 64)));

        // Releitura de um JSON gravado por fora com o nome ou o caminho: recusada.
        var json = Conteudo("i", new ArquivoDeApoioDaSkill("apoio.md", "x")).JsonCanonico();
        Assert.Throws<ArgumentException>(() => ConteudoDaSkill.Ler(json.Replace("qualificar-contato", valor)));
        Assert.Throws<ArgumentException>(() => ConteudoDaSkill.Ler(json.Replace("apoio.md", valor + ".md")));
        // Nome comum segue valendo.
        Assert.True(Skill.NomeValido("token-de-acesso-explicado"));
    }

    [Fact]
    public void JsonDeApoioEPercorridoDecodificado()
    {
        Assert.Throws<ArgumentException>(() => Conteudo("i", new ArquivoDeApoioDaSkill("campos.json", """{"api_key":"\u0061bc"}""")));
        Assert.Throws<ArgumentException>(() => Conteudo("i", new ArquivoDeApoioDaSkill("quebrado.json", "{\"a\": ")));
        Conteudo("i", new ArquivoDeApoioDaSkill("campos.json", """{"campos": ["nome", "empresa"]}"""));
    }

    [Fact]
    public void AtivacaoExigeHashEDesativarTiraDasSessoes()
    {
        var skill = new Skill("qualificar-contato", 1, Agora);
        var v1 = skill.NovaVersao(Conteudo(), 1, Agora);
        Assert.Equal((EstadoDaSkill.Inativa, false), (skill.Estado, skill.Disponivel));
        Assert.Throws<InvalidOperationException>(() => skill.Ativar(v1, new string('0', 64), 2, Agora));
        Assert.Throws<InvalidOperationException>(() => skill.Ativar(v1, v1.HashDoConteudo[..11], 2, Agora));
        var decisao = skill.Ativar(v1, v1.HashDoConteudo[..12].ToUpperInvariant(), 2, Agora);
        Assert.Equal((v1.Id, 1, v1.HashDoConteudo, 2L), (decisao.IdVersaoDaSkill, decisao.NumeroDaVersao, decisao.HashAprovado, decisao.IdDoAutor));
        Assert.True(skill.Disponivel);
        Assert.Throws<InvalidOperationException>(() => skill.Ativar(v1, v1.HashDoConteudo, 2, Agora));

        var v2 = skill.NovaVersao(Conteudo("Outra instrução."), 1, Agora);
        Assert.Equal((2, (int?)1), (skill.NumeroDaVersaoAtual, skill.NumeroDaVersaoAtiva));

        skill.Desativar(Agora);
        Assert.Equal((EstadoDaSkill.Desativada, false, (int?)1), (skill.Estado, skill.Disponivel, skill.NumeroDaVersaoAtiva));
        Assert.Throws<TransicaoInvalidaException>(() => skill.Desativar(Agora));
        // Reativar é outra decisão humana pelo hash, inclusive da mesma versão.
        skill.Ativar(v1, v1.HashDoConteudo, 3, Agora);
        Assert.True(skill.Disponivel);
        skill.Ativar(v2, v2.HashDoConteudo, 3, Agora);
        Assert.Equal((int?)2, skill.NumeroDaVersaoAtiva);

        var outra = new Skill("outra-skill", 1, Agora);
        Assert.Throws<InvalidOperationException>(() => outra.Ativar(v1, v1.HashDoConteudo, 1, Agora));
        Assert.Throws<InvalidOperationException>(() => outra.NovaVersao(Conteudo(), 1, Agora));
    }

    // BOM e espaço nas pontas, em qualquer ordem e em qualquer campo de texto: a normalização é ponto fixo, então a versão
    // aceita se relê com o mesmo JSON e o mesmo hash e pode ser ativada por ele.
    [Theory]
    [InlineData("\n\uFEFFFaça isso")]
    [InlineData(" \uFEFF Faça isso \uFEFF")]
    [InlineData("\uFEFF\r\n\uFEFF\t\uFEFFFaça isso\r")]
    [InlineData("\r\uFEFF\r\uFEFFFaça isso")]
    public void NormalizacaoEPontoFixoEAVersaoSeReleIgual(string texto)
    {
        var conteudo = new ConteudoDaSkill("qualificar-contato", texto, texto,
            [new ArquivoDeApoioDaSkill("apoio.md", texto), new ArquivoDeApoioDaSkill("b.md", "\uFEFF\uFEFF" + texto)]);
        var relido = ConteudoDaSkill.Ler(conteudo.JsonCanonico());
        Assert.Equal((conteudo.JsonCanonico(), conteudo.Hash()), (relido.JsonCanonico(), relido.Hash()));
        Assert.Equal(conteudo.Instrucoes, relido.Instrucoes);
        Assert.Equal(conteudo.Descricao, relido.Descricao);
        Assert.Equal(conteudo.Arquivos, relido.Arquivos);
        Assert.Equal(relido.Hash(), new ConteudoDaSkill(relido.Nome, relido.Descricao, relido.Instrucoes, relido.Arquivos).Hash());

        var skill = new Skill("qualificar-contato", 1, Agora);
        var versao = skill.NovaVersao(conteudo, 1, Agora);
        Assert.NotNull(versao.LerIntegro(skill.Nome));
        skill.Ativar(versao, versao.HashDoConteudo, 2, Agora);
        Assert.True(skill.Disponivel);
    }

    // Defesa geral: uma versão que não se relê idêntica nunca é criada, seja qual for a causa.
    [Fact]
    public void VersaoQueNaoSeReleIgualNaoECriada()
    {
        var skill = new Skill("qualificar-contato", 1, Agora);
        var conteudo = Conteudo();
        typeof(ConteudoDaSkill).GetField("<Instrucoes>k__BackingField",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.SetValue(conteudo, "\n\uFEFFFaça isso");
        var erro = Assert.Throws<ArgumentException>(() => skill.NovaVersao(conteudo, 1, Agora));
        Assert.Contains("relido", erro.Message);
        Assert.Equal(0, skill.NumeroDaVersaoAtual);
    }

    [Fact]
    public void VersaoAdulteradaNaoEIntegraNemAtivada()
    {
        var skill = new Skill("qualificar-contato", 1, Agora);
        var versao = skill.NovaVersao(Conteudo(), 1, Agora);
        Assert.True(versao.IntegraPara(skill.Nome));
        Assert.False(versao.IntegraPara("outra-skill"));

        // Conteúdo trocado com o hash antigo, e credencial gravada por fora com hash coerente: nenhum dos dois vale.
        var trocada = new ConteudoDaSkill("qualificar-contato", "Qualifica um contato novo.", "Instrucao trocada.", []).JsonCanonico();
        typeof(VersaoDaSkill).GetProperty(nameof(VersaoDaSkill.Conteudo))!.SetValue(versao, trocada);
        Assert.False(versao.IntegraPara(skill.Nome));
        Assert.Throws<InvalidOperationException>(() => skill.Ativar(versao, versao.HashDoConteudo, 1, Agora));

        var comSegredo = trocada.Replace("Instrucao trocada.", "token: abcdef123456", StringComparison.Ordinal);
        typeof(VersaoDaSkill).GetProperty(nameof(VersaoDaSkill.Conteudo))!.SetValue(versao, comSegredo);
        typeof(VersaoDaSkill).GetProperty(nameof(VersaoDaSkill.HashDoConteudo))!.SetValue(versao,
            Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(comSegredo))));
        Assert.Null(versao.Ler());
        Assert.Throws<InvalidOperationException>(() => skill.Ativar(versao, versao.HashDoConteudo, 1, Agora));
    }

    [Theory]
    [InlineData("qualificar-contato", "abc")]
    [InlineData("qualificar-contato", "ABCDEFABCDEFABCDEFABCDEFABCDEFABCDEFABCDEFABCDEFABCDEFABCDEFABCD")]
    [InlineData("Nome Ruim", "abcdefabcdefabcdefabcdefabcdefabcdefabcdefabcdefabcdefabcdefabcd")]
    public void ConcessaoExigeNomeValidoEHashInteiro(string nome, string hash) =>
        Assert.Throws<ArgumentException>(() => new ConcessaoDeSkill(nome, hash));
}
