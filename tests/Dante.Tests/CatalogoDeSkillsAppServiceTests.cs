using System.Diagnostics;
using System.Reflection;
using Dante.Application;
using Dante.Application.Catalogo;
using Dante.Application.Comum;
using Dante.Domain.Catalogo;
using Dante.Domain.Execucoes;
using Dante.Infrastructure;
using Dante.Infrastructure.Catalogo;
using Dante.Worker;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Dante.Tests;

// #408 (AD-115): importação de pastas SKILL.md reais pelo leitor da Infrastructure, sobre portas em memória. Link,
// caminho para fora, arquivo grande, script, binário e credencial recusam a pasta; reimportar não cria versão; só a
// versão ativada, com o hash concedido, chega à sessão; a entrega não muda permissões.
public sealed class CatalogoDeSkillsAppServiceTests : IDisposable
{
    private static readonly DateTimeOffset Agora = new(2027, 1, 10, 12, 0, 0, TimeSpan.Zero);
    private readonly DirectoryInfo temporario = Directory.CreateTempSubdirectory("dante-skills-");

    public void Dispose() => temporario.Delete(recursive: true);

    [Fact]
    public async Task ImportarAtivarEEntregarSoAVersaoAtivadaComOHashConcedido()
    {
        var (catalogo, entrega, memoria) = Criar();
        var pasta = Pasta("qualificar", ("SKILL.md", SkillsDominioTests.SkillMd), ("roteiros/perguntas.md", "- Qual o tamanho da equipe?"));
        var v1 = await catalogo.ImportarAsync(pasta, 41);
        Assert.Equal(("qualificar-contato", 1, true, EstadoDaSkill.Inativa), (v1.Skill.Nome, v1.NumeroDaVersao, v1.VersaoCriada, v1.Skill.Estado));
        Assert.Equal(["roteiros/perguntas.md"], v1.Skill.VersaoAtual!.Arquivos);
        var concessao = new ConcessaoDeSkill("qualificar-contato", v1.HashDoConteudo);

        // Não ativada: não chega à sessão nem é lida.
        Assert.Empty(await entrega.ListarParaSessaoAsync([concessao]));
        Assert.Equal("", await entrega.ListaCurtaAsync([concessao]));
        await Assert.ThrowsAsync<InvalidOperationException>(() => entrega.LerAsync([concessao], "qualificar-contato"));

        await Assert.ThrowsAsync<InvalidOperationException>(() => catalogo.AtivarAsync("qualificar-contato", 1, new string('a', 64), 42));
        await catalogo.AtivarAsync("qualificar-contato", 1, v1.HashDoConteudo[..12], 42);
        var sessao = Assert.Single(await entrega.ListarParaSessaoAsync([concessao]));
        Assert.Equal(("qualificar-contato", "Qualifica um contato novo antes da proposta.", v1.HashDoConteudo),
            (sessao.Nome, sessao.Descricao, sessao.Hash));
        Assert.Contains("- qualificar-contato: Qualifica um contato novo antes da proposta.", await entrega.ListaCurtaAsync([concessao]));
        // O conteúdo é lido sob demanda.
        Assert.StartsWith("# Qualificar contato", await entrega.LerAsync([concessao], "qualificar-contato"));
        Assert.Equal("- Qual o tamanho da equipe?", await entrega.LerAsync([concessao], "qualificar-contato", "roteiros/perguntas.md"));
        await Assert.ThrowsAsync<ArgumentException>(() => entrega.LerAsync([concessao], "qualificar-contato", "../segredo.md"));

        // Hash diferente do concedido não chega, nem com prefixo.
        var outroHash = new ConcessaoDeSkill("qualificar-contato", new string('b', 64));
        Assert.Empty(await entrega.ListarParaSessaoAsync([outroHash]));
        await Assert.ThrowsAsync<InvalidOperationException>(() => entrega.LerAsync([outroHash], "qualificar-contato"));
        // Não concedida não é lida.
        await Assert.ThrowsAsync<InvalidOperationException>(() => entrega.LerAsync([], "qualificar-contato"));

        // Conteúdo novo cria a v2, que não vale até ser ativada: a concessão da v1 continua valendo, a da v2 não.
        File.WriteAllText(Path.Combine(pasta, "roteiros", "perguntas.md"), "- Qual o orçamento?");
        var v2 = await catalogo.ImportarAsync(pasta, 43);
        Assert.Equal((2, true, (int?)1), (v2.NumeroDaVersao, v2.VersaoCriada, v2.Skill.NumeroDaVersaoAtiva));
        var concessaoV2 = new ConcessaoDeSkill("qualificar-contato", v2.HashDoConteudo);
        Assert.Empty(await entrega.ListarParaSessaoAsync([concessaoV2]));
        Assert.Single(await entrega.ListarParaSessaoAsync([concessao, concessaoV2]));
        await catalogo.AtivarAsync("qualificar-contato", 2, v2.HashDoConteudo, 44);
        Assert.Equal(v2.HashDoConteudo, Assert.Single(await entrega.ListarParaSessaoAsync([concessao, concessaoV2])).Hash);
        Assert.Empty(await entrega.ListarParaSessaoAsync([concessao]));

        // Desativar impede sessões novas e leituras; reativar exige o hash de novo.
        await catalogo.DesativarAsync("qualificar-contato");
        Assert.Empty(await entrega.ListarParaSessaoAsync([concessaoV2]));
        await Assert.ThrowsAsync<InvalidOperationException>(() => entrega.LerAsync([concessaoV2], "qualificar-contato"));
        await Assert.ThrowsAnyAsync<InvalidOperationException>(() => catalogo.DesativarAsync("qualificar-contato"));
        await catalogo.AtivarAsync("qualificar-contato", 2, v2.HashDoConteudo, 45);
        Assert.Single(await entrega.ListarParaSessaoAsync([concessaoV2]));

        var detalhe = (await catalogo.ObterAsync("qualificar-contato"))!;
        Assert.Equal([2, 1], detalhe.Versoes.Select(versao => versao.Numero));
        Assert.Equal([45L, 44L, 42L], detalhe.Ativacoes.Select(decisao => decisao.IdDoAutor));
        Assert.All(detalhe.Versoes, versao => Assert.True(versao.Integra));
        Assert.Single(await catalogo.ListarAsync());
        Assert.Equal(6, memoria.Salvamentos);
    }

    [Fact]
    public async Task ReimportarOMesmoConteudoNaoCriaVersao()
    {
        var (catalogo, _, memoria) = Criar();
        var pasta = Pasta("repetida", ("SKILL.md", SkillsDominioTests.SkillMd), ("apoio.txt", "linha"));
        var primeira = await catalogo.ImportarAsync(pasta, 1);
        var salvamentos = memoria.Salvamentos;
        var segunda = await catalogo.ImportarAsync(pasta, 2);
        Assert.Equal((1, false, primeira.HashDoConteudo), (segunda.NumeroDaVersao, segunda.VersaoCriada, segunda.HashDoConteudo));
        // O mesmo conteúdo com quebras de linha do Windows, em outra pasta, também não.
        var windows = Pasta("windows", ("SKILL.md", SkillsDominioTests.SkillMd.Replace("\n", "\r\n")), ("apoio.txt", "linha"));
        Assert.False((await catalogo.ImportarAsync(windows, 3)).VersaoCriada);
        Assert.Single(memoria.Versoes);
        Assert.Equal(salvamentos, memoria.Salvamentos);

        // Voltar ao conteúdo de uma versão antiga devolve aquela versão.
        File.WriteAllText(Path.Combine(pasta, "apoio.txt"), "outra linha");
        Assert.Equal(2, (await catalogo.ImportarAsync(pasta, 4)).NumeroDaVersao);
        File.WriteAllText(Path.Combine(pasta, "apoio.txt"), "linha");
        var deVolta = await catalogo.ImportarAsync(pasta, 5);
        Assert.Equal((1, false), (deVolta.NumeroDaVersao, deVolta.VersaoCriada));
        Assert.Equal(2, memoria.Versoes.Count);
    }

    [Fact]
    public async Task LinkParaArquivoOuPastaForaDoDiretorioERecusado()
    {
        var fora = Path.Combine(temporario.FullName, "fora");
        Directory.CreateDirectory(fora);
        File.WriteAllText(Path.Combine(fora, "segredo.md"), "conteúdo de fora");

        var comArquivo = Pasta("link-arquivo", ("SKILL.md", SkillsDominioTests.SkillMd));
        File.CreateSymbolicLink(Path.Combine(comArquivo, "apoio.md"), Path.Combine(fora, "segredo.md"));
        var comPasta = Pasta("link-pasta", ("SKILL.md", SkillsDominioTests.SkillMd));
        Directory.CreateSymbolicLink(Path.Combine(comPasta, "docs"), fora);
        // Link para dentro da própria pasta também é recusado: links nunca são seguidos.
        var interno = Pasta("link-interno", ("SKILL.md", SkillsDominioTests.SkillMd), ("a.md", "x"));
        File.CreateSymbolicLink(Path.Combine(interno, "b.md"), Path.Combine(interno, "a.md"));
        var raizLink = Path.Combine(temporario.FullName, "raiz-link");
        Directory.CreateSymbolicLink(raizLink, Pasta("real", ("SKILL.md", SkillsDominioTests.SkillMd)));
        var quebrado = Pasta("link-quebrado", ("SKILL.md", SkillsDominioTests.SkillMd));
        File.CreateSymbolicLink(Path.Combine(quebrado, "x.md"), Path.Combine(fora, "nao-existe.md"));

        foreach (var pasta in new[] { comArquivo, comPasta, interno, raizLink, quebrado })
            Assert.Contains("link", (await RecusaAsync(pasta)).Message);
        await RecusaAsync("relativo/pasta");
        await RecusaAsync(Path.Combine(temporario.FullName, "nao-existe"));
        await RecusaAsync(Pasta("sem-skill-md", ("README.md", "x")));
    }

    // Um hard link não é link simbólico, mas pode ser de um arquivo de fora da pasta; um ancestral simbólico leva a raiz
    // para outro lugar. Os dois recusam a pasta.
    [Fact]
    public async Task HardLinkEPastaAtrasDeLinkSaoRecusados()
    {
        var fora = Path.Combine(temporario.FullName, "fora-hard");
        Directory.CreateDirectory(fora);
        File.WriteAllText(Path.Combine(fora, "segredo.md"), "conteúdo de fora");
        var comHardLink = Pasta("hard-link", ("SKILL.md", SkillsDominioTests.SkillMd));
        Assert.Equal(0, Executar("ln", Path.Combine(fora, "segredo.md"), Path.Combine(comHardLink, "apoio.md")));
        Assert.Contains("link físico", (await RecusaAsync(comHardLink)).Message);
        // Hard link do próprio SKILL.md, também.
        var instrucoes = Pasta("hard-link-skill", ("a.md", "x"));
        File.WriteAllText(Path.Combine(fora, "SKILL.md"), SkillsDominioTests.SkillMd);
        Assert.Equal(0, Executar("ln", Path.Combine(fora, "SKILL.md"), Path.Combine(instrucoes, "SKILL.md")));
        Assert.Contains("link físico", (await RecusaAsync(instrucoes)).Message);

        Pasta(Path.Combine("pai-real", "skill"), ("SKILL.md", SkillsDominioTests.SkillMd));
        var pai = Path.Combine(temporario.FullName, "pai-link");
        Directory.CreateSymbolicLink(pai, Path.Combine(temporario.FullName, "pai-real"));
        Assert.Contains("link", (await RecusaAsync(Path.Combine(pai, "skill"))).Message);
        // A pasta real, pelo caminho real, é aceita.
        var (catalogo, _, _) = Criar();
        Assert.True((await catalogo.ImportarAsync(Path.Combine(temporario.FullName, "pai-real", "skill"), 1)).VersaoCriada);
    }

    // A entrada trocada por um link (simbólico ou físico), ou uma pasta trocada por link, depois da inspeção e antes da
    // leitura: a leitura é confinada pelo kernel ao handle da raiz e nada de fora é lido.
    [Theory]
    [InlineData("simbolico", "apoio.md")]
    [InlineData("fisico", "apoio.md")]
    [InlineData("pasta", "docs/a.md")]
    [InlineData("fifo", "apoio.md")]
    public async Task EntradaTrocadaEntreInspecaoELeituraERecusada(string troca, string alvo)
    {
        var fora = Path.Combine(temporario.FullName, "fora-" + troca);
        Directory.CreateDirectory(fora);
        File.WriteAllText(Path.Combine(fora, "segredo.md"), "SEGREDO-DE-FORA");
        File.WriteAllText(Path.Combine(fora, "a.md"), "SEGREDO-DE-FORA");
        var pasta = Pasta("troca-" + troca, ("SKILL.md", SkillsDominioTests.SkillMd), ("apoio.md", "x"), ("docs/a.md", "y"));
        var trocou = false;
        var leitor = new LeitorDeDiretorioDeSkill
        {
            IntervencaoNaLeitura = (etapa, caminho) =>
            {
                if (trocou || etapa != "ler" || caminho != alvo) return;
                trocou = true;
                var completo = Path.Combine(pasta, alvo);
                switch (troca)
                {
                    case "simbolico":
                        File.Delete(completo);
                        File.CreateSymbolicLink(completo, Path.Combine(fora, "segredo.md"));
                        break;
                    case "fisico":
                        File.Delete(completo);
                        Assert.Equal(0, Executar("ln", Path.Combine(fora, "segredo.md"), completo));
                        break;
                    case "pasta":
                        Directory.Delete(Path.Combine(pasta, "docs"), recursive: true);
                        Directory.CreateSymbolicLink(Path.Combine(pasta, "docs"), fora);
                        break;
                    default:
                        File.Delete(completo);
                        Assert.Equal(0, Executar("mkfifo", completo));
                        break;
                }
            }
        };
        var (catalogo, _, memoria) = Criar(leitor);
        // Uma abertura que bloqueasse numa FIFO sem escritor travaria aqui; o limite transforma isso em falha.
        var erro = await Assert.ThrowsAsync<ArgumentException>(() =>
            Task.Run(() => catalogo.ImportarAsync(pasta, 1)).WaitAsync(TimeSpan.FromSeconds(20)));
        Assert.True(trocou);
        Assert.DoesNotContain("SEGREDO", erro.Message);
        Assert.Empty(memoria.Skills);
        Assert.Equal(0, memoria.Salvamentos);
    }

    // FIFO, que só abriria com um escritor do outro lado, é recusada pelo tipo, sem ser aberta para leitura.
    [Theory]
    [InlineData("apoio.txt")]
    [InlineData("SKILL.md")]
    [InlineData("docs/fila.md")]
    public async Task FifoERecusadaSemBloquear(string caminho)
    {
        var arquivos = new Dictionary<string, string> { ["SKILL.md"] = SkillsDominioTests.SkillMd, ["docs/a.md"] = "x" };
        arquivos.Remove(caminho);
        var pasta = Pasta("fifo-" + caminho.Replace('/', '-'), arquivos.Select(par => (par.Key, par.Value)).ToArray());
        Assert.Equal(0, Executar("mkfifo", "-m", "644", Path.Combine(pasta, caminho)));
        var (catalogo, _, memoria) = Criar();
        var erro = await Assert.ThrowsAsync<ArgumentException>(() =>
            Task.Run(() => catalogo.ImportarAsync(pasta, 1)).WaitAsync(TimeSpan.FromSeconds(20)));
        Assert.Contains("não é um arquivo comum", erro.Message);
        Assert.Empty(memoria.Skills);
        Assert.Equal(0, memoria.Salvamentos);
    }

    // O nome da skill e os caminhos são gravados e entregues: credencial neles é recusada pela InspecaoDeCredenciais, sem
    // repetir o valor na mensagem.
    [Theory]
    [InlineData("nome", "sk-abcdefghijklmnopqrst")]
    [InlineData("arquivo", "sk-abcdefghijklmnopqrst.md")]
    [InlineData("pasta", "sk-abcdefghijklmnopqrst/a.md")]
    [InlineData("arquivo", "ghp_abcdefghijklmnopqrstuvwxyz.txt")]
    public async Task CredencialNoNomeOuNoCaminhoERecusadaSemEcoar(string onde, string valor)
    {
        var (catalogo, _, memoria) = Criar();
        var pasta = onde == "nome"
            ? Pasta("credencial-nome", ("SKILL.md", SkillsDominioTests.SkillMd.Replace("qualificar-contato", valor)))
            : Pasta("credencial-" + onde + valor.Length, ("SKILL.md", SkillsDominioTests.SkillMd), (valor, "texto"));
        var erro = await Assert.ThrowsAsync<ArgumentException>(() => catalogo.ImportarAsync(pasta, 1));
        Assert.Contains("credencial", erro.Message);
        Assert.DoesNotContain(valor.Split('/', '.')[0], erro.Message);
        Assert.DoesNotContain("Parameter", erro.Message);
        Assert.Empty(memoria.Skills);
        Assert.Equal(0, memoria.Salvamentos);
    }

    // Um nome ou caminho com credencial gravado por fora (antes da regra, ou direto no banco) não volta: a releitura pelas
    // validações atuais tira a skill da lista do catálogo e da sessão, e a leitura não repete o que foi pedido.
    [Fact]
    public async Task CredencialGravadaNoNomeNaoEExibidaNemEntregue()
    {
        var (catalogo, entrega, memoria) = Criar();
        var pasta = Pasta("regravada", ("SKILL.md", SkillsDominioTests.SkillMd), ("apoio.md", "linha"));
        var v1 = await catalogo.ImportarAsync(pasta, 1);
        await catalogo.AtivarAsync("qualificar-contato", 1, v1.HashDoConteudo, 2);
        var concessao = new ConcessaoDeSkill("qualificar-contato", v1.HashDoConteudo);
        Assert.Single(await entrega.ListarParaSessaoAsync([concessao]));

        const string segredo = "sk-abcdefghijklmnopqrst";
        var skill = Assert.Single(memoria.Skills);
        var versao = Assert.Single(memoria.Versoes);
        typeof(Skill).GetProperty(nameof(Skill.Nome))!.SetValue(skill, segredo);
        var json = versao.Conteudo.Replace("\"qualificar-contato\"", $"\"{segredo}\"", StringComparison.Ordinal);
        typeof(VersaoDaSkill).GetProperty(nameof(VersaoDaSkill.Conteudo))!.SetValue(versao, json);
        typeof(VersaoDaSkill).GetProperty(nameof(VersaoDaSkill.HashDoConteudo))!.SetValue(versao,
            Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(json))));
        Assert.Throws<ArgumentException>(() => ConteudoDaSkill.Ler(json));
        Assert.Null(versao.LerIntegro(segredo));

        Assert.Empty(await catalogo.ListarAsync());
        Assert.Throws<ArgumentException>(() => new ConcessaoDeSkill(segredo, versao.HashDoConteudo));
        var erro = await Assert.ThrowsAsync<InvalidOperationException>(() => entrega.LerAsync([concessao], segredo));
        Assert.DoesNotContain(segredo, erro.Message);
        Assert.Equal("", await entrega.ListaCurtaAsync([concessao]));

        // Caminho pedido com credencial não é repetido na recusa.
        var (catalogo2, entrega2, _) = Criar();
        var v = await catalogo2.ImportarAsync(Pasta("caminho-pedido", ("SKILL.md", SkillsDominioTests.SkillMd)), 1);
        await catalogo2.AtivarAsync("qualificar-contato", 1, v.HashDoConteudo, 2);
        var pedido = await Assert.ThrowsAsync<ArgumentException>(() =>
            entrega2.LerAsync([new ConcessaoDeSkill("qualificar-contato", v.HashDoConteudo)], "qualificar-contato", segredo + ".md"));
        Assert.DoesNotContain(segredo, pedido.Message);
    }

    [Fact]
    public async Task ArquivoGrandeDemaisERecusadoAntesDeLer()
    {
        var grande = new string('a', ConteudoDaSkill.MaximoDeBytesPorArquivo + 1);
        Assert.Contains("KiB", (await RecusaAsync(Pasta("grande", ("SKILL.md", SkillsDominioTests.SkillMd), ("apoio.md", grande)))).Message);
        Assert.Contains("KiB", (await RecusaAsync(Pasta("instrucoes-grandes", ("SKILL.md", SkillsDominioTests.SkillMd + grande)))).Message);
        var quase = new string('a', ConteudoDaSkill.MaximoDeBytesPorArquivo - 1);
        var muitos = Enumerable.Range(0, 5).Select(indice => ($"p{indice}.md", quase)).Prepend(("SKILL.md", SkillsDominioTests.SkillMd));
        Assert.Contains("no total", (await RecusaAsync(Pasta("total", muitos.ToArray()))).Message);
        var demais = Enumerable.Range(0, ConteudoDaSkill.MaximoDeArquivos + 1).Select(indice => ($"p{indice}.md", "x"))
            .Prepend(("SKILL.md", SkillsDominioTests.SkillMd));
        await RecusaAsync(Pasta("muitos", demais.ToArray()));
        await RecusaAsync(Pasta("fundo", ("SKILL.md", SkillsDominioTests.SkillMd), ("a/b/c/d/e.md", "x")));
    }

    // Scripts e binários são recusados, não ignorados: a pasta inteira fica de fora.
    [Theory]
    [InlineData("instalar.sh", "echo oi")]
    [InlineData("scripts/rodar.py", "print(1)")]
    [InlineData("rodar.ps1", "Write-Host oi")]
    [InlineData("logo.png", "png")]
    [InlineData("roteiro.md", "#!/bin/sh\necho oi")]
    [InlineData(".env", "A=1")]
    [InlineData("sem-extensao", "texto")]
    public async Task ScriptOuBinarioRecusaAPasta(string caminho, string conteudo)
    {
        var (catalogo, _, memoria) = Criar();
        await Assert.ThrowsAsync<ArgumentException>(() =>
            catalogo.ImportarAsync(Pasta("script", ("SKILL.md", SkillsDominioTests.SkillMd), (caminho, conteudo)), 1));
        Assert.Empty(memoria.Skills);
    }

    [Fact]
    public async Task ConteudoBinarioOuExecutavelERecusado()
    {
        var nulo = Pasta("nulo", ("SKILL.md", SkillsDominioTests.SkillMd));
        File.WriteAllBytes(Path.Combine(nulo, "dados.txt"), [0x41, 0x00, 0x42]);
        Assert.Contains("binário", (await RecusaAsync(nulo)).Message);
        var latin1 = Pasta("latin1", ("SKILL.md", SkillsDominioTests.SkillMd));
        File.WriteAllBytes(Path.Combine(latin1, "dados.txt"), [0x63, 0xE7, 0x61]);
        Assert.Contains("UTF-8", (await RecusaAsync(latin1)).Message);
        if (!OperatingSystem.IsWindows())
        {
            var executavel = Pasta("executavel", ("SKILL.md", SkillsDominioTests.SkillMd), ("leia.md", "texto"));
            File.SetUnixFileMode(Path.Combine(executavel, "leia.md"),
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            Assert.Contains("execução", (await RecusaAsync(executavel)).Message);
        }
    }

    [Theory]
    [InlineData("SKILL.md")]
    [InlineData("apoio.md")]
    [InlineData("dados/campos.json")]
    public async Task CredencialEmArquivoDaSkillERecusada(string onde)
    {
        var (catalogo, _, memoria) = Criar();
        var arquivos = new Dictionary<string, string>
        {
            ["SKILL.md"] = SkillsDominioTests.SkillMd,
            ["apoio.md"] = "Pergunte o cargo.",
            ["dados/campos.json"] = """{"campos": ["nome"]}"""
        };
        arquivos[onde] = onde.EndsWith(".json") ? """{"token": "abc123"}""" : arquivos[onde] + "\nSenha do CRM: hunter2\n";
        var erro = await Assert.ThrowsAsync<ArgumentException>(() =>
            catalogo.ImportarAsync(Pasta("credencial", arquivos.Select(par => (par.Key, par.Value)).ToArray()), 1));
        Assert.Contains("credencial", erro.Message);
        Assert.DoesNotContain("hunter2", erro.Message);
        Assert.DoesNotContain("Parameter", erro.Message);
        Assert.Empty(memoria.Skills);
    }

    [Fact]
    public async Task CabecalhoQueMudaPermissoesERecusado()
    {
        var (catalogo, _, memoria) = Criar();
        var md = SkillsDominioTests.SkillMd.Replace("---\n\n", "allowed-tools: Bash(rm:*)\n---\n\n");
        var erro = await Assert.ThrowsAsync<ArgumentException>(() => catalogo.ImportarAsync(Pasta("ferramentas", ("SKILL.md", md)), 1));
        Assert.Contains("allowed-tools", erro.Message);
        Assert.Empty(memoria.Skills);
    }

    // Uma chave desconhecida do cabeçalho com cara de credencial (pela InspecaoDeCredenciais) é recusada sem ser
    // repetida: a mensagem aponta só a linha. Chave comum continua citada, como allowed-tools acima.
    [Theory]
    [InlineData("sk-abcdefghijklmnopqrst")]
    [InlineData("ghp_abcdefghijklmnopqrstuvwxyz0123456789")]
    public async Task ChaveDesconhecidaComCredencialERecusadaSemEcoar(string chave)
    {
        Assert.NotNull(InspecaoDeCredenciais.EmTexto(chave));
        var (catalogo, _, memoria) = Criar();
        var md = SkillsDominioTests.SkillMd.Replace("---\n\n", $"{chave}: x\n---\n\n");
        var erro = await Assert.ThrowsAsync<ArgumentException>(() =>
            catalogo.ImportarAsync(Pasta("chave-" + chave.Length, ("SKILL.md", md)), 1));
        Assert.Contains("linha", erro.Message);
        Assert.Contains("credencial", erro.Message);
        Assert.DoesNotContain(chave, erro.Message);
        Assert.DoesNotContain(chave[..10], erro.Message);
        Assert.Empty(memoria.Skills);
        Assert.Equal(0, memoria.Salvamentos);
    }

    // BOM depois de espaço ou quebra de linha, no corpo, na descrição e nos arquivos de apoio: a versão importada se relê
    // com o mesmo JSON e o mesmo hash, a reimportação não cria outra, a ativação pelo hash devolvido vale e a entrega lê.
    [Theory]
    [InlineData("\n\uFEFFFaça isso")]
    [InlineData(" \uFEFF\r\n\uFEFF Faça isso\r\n\uFEFF")]
    public async Task ImportacaoComBomAposEspacoSeReleIgualEPodeSerAtivada(string corpo)
    {
        var (catalogo, entrega, memoria) = Criar();
        var md = $"---\nname: qualificar-contato\ndescription: \uFEFF Qualifica.\n---\n{corpo}";
        var pasta = Pasta("bom-" + corpo.Length, ("SKILL.md", md), ("apoio.md", "\uFEFF" + corpo));
        var importada = await catalogo.ImportarAsync(pasta, 1);
        var versao = Assert.Single(memoria.Versoes);
        var relido = versao.LerIntegro("qualificar-contato");
        Assert.NotNull(relido);
        Assert.Equal((versao.Conteudo, importada.HashDoConteudo), (relido.JsonCanonico(), relido.Hash()));

        var reimportada = await catalogo.ImportarAsync(pasta, 1);
        Assert.Equal((false, importada.HashDoConteudo), (reimportada.VersaoCriada, reimportada.HashDoConteudo));
        Assert.Single(memoria.Versoes);

        await catalogo.AtivarAsync("qualificar-contato", 1, importada.HashDoConteudo, 2);
        var concessao = new ConcessaoDeSkill("qualificar-contato", importada.HashDoConteudo);
        Assert.Single(await entrega.ListarParaSessaoAsync([concessao]));
        Assert.Equal(relido.Instrucoes, await entrega.LerAsync([concessao], "qualificar-contato"));
        Assert.StartsWith("Faça isso", relido.Instrucoes);
    }

    // A descrição gravada (coluna e JSON) com credencial que entrou por fora não sai em ListarAsync nem em ObterAsync: só
    // conteúdo íntegro pelas validações atuais expõe descrição e arquivos.
    [Fact]
    public async Task DescricaoComCredencialGravadaNaoEExibidaNaListaNemNoDetalhe()
    {
        var (catalogo, _, memoria) = Criar();
        var importada = await catalogo.ImportarAsync(
            Pasta("descricao-regravada", ("SKILL.md", SkillsDominioTests.SkillMd), ("apoio.md", "linha")), 1);
        await catalogo.AtivarAsync("qualificar-contato", 1, importada.HashDoConteudo, 2);

        const string segredo = "sk-abcdefghijklmnopqrst";
        var versao = Assert.Single(memoria.Versoes);
        var descricao = $"Usa {segredo} para qualificar.";
        var json = versao.Conteudo.Replace($"\"{versao.Descricao}\"", $"\"{descricao}\"", StringComparison.Ordinal);
        Assert.NotEqual(versao.Conteudo, json);
        typeof(VersaoDaSkill).GetProperty(nameof(VersaoDaSkill.Descricao))!.SetValue(versao, descricao);
        typeof(VersaoDaSkill).GetProperty(nameof(VersaoDaSkill.Conteudo))!.SetValue(versao, json);
        typeof(VersaoDaSkill).GetProperty(nameof(VersaoDaSkill.HashDoConteudo))!.SetValue(versao,
            Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(json))));
        Assert.Null(versao.LerIntegro("qualificar-contato"));

        var item = Assert.Single(await catalogo.ListarAsync());
        var detalhe = await catalogo.ObterAsync("qualificar-contato");
        Assert.NotNull(detalhe);
        var versoes = new[] { item.VersaoAtual, item.VersaoAtiva, detalhe.VersaoAtual, detalhe.VersaoAtiva }
            .Concat(detalhe.Versoes).ToArray();
        Assert.All(versoes, dto =>
        {
            Assert.NotNull(dto);
            Assert.False(dto.Integra);
            Assert.Null(dto.Descricao);
            Assert.Empty(dto.Arquivos);
        });
        Assert.DoesNotContain(segredo, System.Text.Json.JsonSerializer.Serialize(item));
        Assert.DoesNotContain(segredo, System.Text.Json.JsonSerializer.Serialize(detalhe));
    }

    // A skill não muda permissões: a entrega só depende do catálogo, devolve só texto e não aceita nada além de nome e hash.
    [Fact]
    public void EntregaNaoTemComoMudarPermissoes()
    {
        var construtor = Assert.Single(typeof(EntregaDeSkillsAppService).GetConstructors());
        Assert.Equal([typeof(ISkillRepository), typeof(IVersaoDaSkillRepository)],
            construtor.GetParameters().Select(parametro => parametro.ParameterType));
        Assert.All(typeof(SkillDaSessaoDto).GetProperties(), propriedade =>
            Assert.Contains(propriedade.PropertyType, new[] { typeof(string), typeof(IReadOnlyList<string>) }));
        Assert.Equal(["Hash", "Nome"], typeof(ConcessaoDeSkill).GetProperties().Select(propriedade => propriedade.Name).Order());
        Assert.All(typeof(IEntregaDeSkillsAppService).GetMethods(), metodo => Assert.Contains(metodo.ReturnType,
            new[] { typeof(Task<IReadOnlyList<SkillDaSessaoDto>>), typeof(Task<string>) }));
        // Nada do catálogo referencia agentes, grupos, execuções ou perfis de permissão.
        var proibidos = new[] { "Dante.Domain.Agentes", "Dante.Domain.Grupos", "Dante.Application.Agentes", "Dante.Application.Execucoes" };
        var tipos = typeof(EntregaDeSkillsAppService).Assembly.GetTypes().Where(tipo => tipo.Namespace == "Dante.Application.Catalogo")
            .Concat(typeof(Skill).Assembly.GetTypes().Where(tipo => tipo.Namespace == "Dante.Domain.Catalogo"));
        foreach (var tipo in tipos)
        {
            var usados = tipo.GetMembers(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static |
                                         BindingFlags.DeclaredOnly)
                .SelectMany(Tipos).Where(usado => usado.Namespace is not null);
            Assert.DoesNotContain(usados, usado => proibidos.Contains(usado.Namespace));
        }

        static IEnumerable<Type> Tipos(MemberInfo membro) => membro switch
        {
            FieldInfo campo => [campo.FieldType],
            PropertyInfo propriedade => [propriedade.PropertyType],
            MethodBase metodo => metodo.GetParameters().Select(parametro => parametro.ParameterType)
                .Concat(metodo is MethodInfo info ? [info.ReturnType] : []),
            _ => []
        };
    }

    // O catálogo só é composto com banco e Orquestracao:Habilitada=true, junto com as portas do módulo; nada é hospedado.
    [Fact]
    public void CatalogoSoECompostoComOModuloLigado()
    {
        IConfiguration Configuracao(string? habilitada) => new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?>
            {
                ["ConnectionStrings:Dante"] = "Host=localhost;Database=nao_conectar",
                ["Orquestracao:Habilitada"] = habilitada
            }).Build();
        var ligada = Configuracao("true");
        using var provider = new ServiceCollection().AddLogging().AddApplication().AddInfrastructure(ligada)
            .BuildServiceProvider(validateScopes: true);
        using var escopo = provider.CreateScope();
        Assert.IsType<CatalogoDeSkillsAppService>(escopo.ServiceProvider.GetRequiredService<ICatalogoDeSkillsAppService>());
        Assert.IsType<EntregaDeSkillsAppService>(escopo.ServiceProvider.GetRequiredService<IEntregaDeSkillsAppService>());
        var desligada = Configuracao("false");
        var services = new ServiceCollection().AddLogging().AddApplication().AddInfrastructure(desligada).AddWorker(desligada);
        Assert.DoesNotContain(services, descritor => descritor.ServiceType == typeof(ICatalogoDeSkillsAppService) ||
                                                     descritor.ServiceType == typeof(IEntregaDeSkillsAppService) ||
                                                     descritor.ServiceType == typeof(ILeitorDeDiretorioDeSkill));
        var comWorker = new ServiceCollection().AddLogging().AddApplication().AddInfrastructure(ligada).AddWorker(ligada);
        Assert.DoesNotContain(comWorker, descritor => descritor.ImplementationType?.Namespace?.Contains("Catalogo") == true &&
            typeof(Microsoft.Extensions.Hosting.IHostedService).IsAssignableFrom(descritor.ImplementationType));
    }

    private async Task<ArgumentException> RecusaAsync(string pasta)
    {
        var (catalogo, _, memoria) = Criar();
        var erro = await Assert.ThrowsAsync<ArgumentException>(() => catalogo.ImportarAsync(pasta, 1));
        Assert.Empty(memoria.Skills);
        Assert.Equal(0, memoria.Salvamentos);
        return erro;
    }

    private string Pasta(string nome, params (string Caminho, string Conteudo)[] arquivos)
    {
        var raiz = Path.Combine(temporario.FullName, nome);
        Directory.CreateDirectory(raiz);
        foreach (var (caminho, conteudo) in arquivos)
        {
            var completo = Path.Combine(raiz, caminho);
            Directory.CreateDirectory(Path.GetDirectoryName(completo)!);
            File.WriteAllText(completo, conteudo);
        }
        return raiz;
    }

    private static (CatalogoDeSkillsAppService, EntregaDeSkillsAppService, SkillsEmMemoria) Criar(
        LeitorDeDiretorioDeSkill? leitor = null)
    {
        var memoria = new SkillsEmMemoria();
        return (new CatalogoDeSkillsAppService(leitor ?? new LeitorDeDiretorioDeSkill(), memoria, memoria, memoria, memoria, new RelogioFixo(Agora)),
            new EntregaDeSkillsAppService(memoria, memoria), memoria);
    }

    private static int Executar(string programa, params string[] argumentos)
    {
        var inicio = new ProcessStartInfo(programa)
        {
            UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true
        };
        foreach (var argumento in argumentos) inicio.ArgumentList.Add(argumento);
        using var processo = Process.Start(inicio)!;
        processo.StandardOutput.ReadToEnd();
        processo.StandardError.ReadToEnd();
        processo.WaitForExit();
        return processo.ExitCode;
    }

    // Avança um minuto a cada leitura: decisões ficam em ordem.
    private sealed class RelogioFixo(DateTimeOffset inicio) : TimeProvider
    {
        private int leituras;

        public override DateTimeOffset GetUtcNow() => inicio.AddMinutes(leituras++);
    }

    // Portas do módulo em memória: Atualizar de versão ou decisão é recusado como pelo trigger.
    private sealed class SkillsEmMemoria
        : ISkillRepository, IVersaoDaSkillRepository, IAtivacaoDeVersaoDaSkillRepository, IUnitOfWorkDaCatalogo
    {
        public List<Skill> Skills { get; } = [];
        public List<VersaoDaSkill> Versoes { get; } = [];
        public List<AtivacaoDeVersaoDaSkill> Ativacoes { get; } = [];
        public int Salvamentos { get; private set; }

        public Task<Skill?> ObterPorIdAsync(Guid id, CancellationToken cancellationToken = default) =>
            Task.FromResult(Skills.SingleOrDefault(skill => skill.Id == id));

        Task<VersaoDaSkill?> IRepository<VersaoDaSkill>.ObterPorIdAsync(Guid id, CancellationToken cancellationToken) =>
            Task.FromResult(Versoes.SingleOrDefault(versao => versao.Id == id));

        Task<AtivacaoDeVersaoDaSkill?> IRepository<AtivacaoDeVersaoDaSkill>.ObterPorIdAsync(Guid id,
            CancellationToken cancellationToken) =>
            Task.FromResult(Ativacoes.SingleOrDefault(ativacao => ativacao.Id == id));

        public Task AdicionarAsync(Skill entidade, CancellationToken cancellationToken = default)
        {
            Skills.Add(entidade);
            return Task.CompletedTask;
        }

        public Task AdicionarAsync(VersaoDaSkill entidade, CancellationToken cancellationToken = default)
        {
            Versoes.Add(entidade);
            return Task.CompletedTask;
        }

        public Task AdicionarAsync(AtivacaoDeVersaoDaSkill entidade, CancellationToken cancellationToken = default)
        {
            Ativacoes.Add(entidade);
            return Task.CompletedTask;
        }

        public void Atualizar(Skill entidade) { }
        public void Remover(Skill entidade) => throw new InvalidOperationException("Skills não são removidas.");
        public void Atualizar(VersaoDaSkill entidade) => throw new InvalidOperationException("Versões são imutáveis.");
        public void Remover(VersaoDaSkill entidade) => throw new InvalidOperationException("Versões são imutáveis.");
        public void Atualizar(AtivacaoDeVersaoDaSkill entidade) => throw new InvalidOperationException("Decisões são imutáveis.");
        public void Remover(AtivacaoDeVersaoDaSkill entidade) => throw new InvalidOperationException("Decisões são imutáveis.");

        public Task<Skill?> ObterPorNomeAsync(string nome, CancellationToken cancellationToken = default) =>
            Task.FromResult(Skills.SingleOrDefault(skill => skill.Nome == nome));

        public Task<Skill?> ObterEstadoGravadoPorNomeAsync(string nome, CancellationToken cancellationToken = default) =>
            ObterPorNomeAsync(nome, cancellationToken);

        public Task<IReadOnlyList<Skill>> ListarAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<Skill>>(Skills.ToArray());

        public Task<IReadOnlyList<VersaoDaSkill>> ListarDaSkillAsync(Guid idSkill, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<VersaoDaSkill>>(Versoes.Where(versao => versao.IdSkill == idSkill)
                .OrderBy(versao => versao.Numero).ToArray());

        Task<IReadOnlyList<AtivacaoDeVersaoDaSkill>> IAtivacaoDeVersaoDaSkillRepository.ListarDaSkillAsync(Guid idSkill,
            CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<AtivacaoDeVersaoDaSkill>>(Ativacoes.Where(decisao => decisao.IdSkill == idSkill)
                .OrderBy(decisao => decisao.Em).ToArray());

        public Task SalvarAlteracoesAsync(CancellationToken cancellationToken = default)
        {
            Salvamentos++;
            return Task.CompletedTask;
        }
    }
}
