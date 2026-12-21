using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Dante.Application.Agentes;
using Dante.Application.Supervisao;
using Dante.Domain.Agentes;
using Dante.Worker.Brain;
using Dante.Worker.Coordenacao;
using Dante.Worker.Planilhas;
using Dante.Worker.Telegram;
using Microsoft.Extensions.DependencyInjection;

namespace Dante.Tests;

// #412 (AD-116): a versão do agente concede skills, conectores e escopo de memória. Formato 3 do JSON canônico só quando
// alguma concessão existe; versões dos formatos 1 e 2 mantêm o hash byte a byte.
public sealed class ConcessoesDoAgenteTests
{
    private static readonly DateTimeOffset Agora = new(2026, 12, 20, 12, 0, 0, TimeSpan.Zero);
    private const string HashA = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    private const string HashB = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";

    // Valores calculados com o código anterior à #412 (commit 833ac76): se um deles mudar, versões gravadas deixam de
    // conferir. Nunca atualize estes valores; um formato novo ganha número novo.
    public static TheoryData<int, string, int> VersoesAntigas => new()
    {
        { 0, "9bf917997bc8d81ac0a42eafe425889231b6a8ef083e09a9503aec8883ae1bbe", 1 },
        { 1, "f3d2cca742db96e515881e31da37cf2dc3ddd3bea3f819942017a4a149da2156", 1 },
        { 2, "7104a0f6ff8dcdbef9697258f6a8e0ef077aeb8f3fefe959cce1e4be89c7759d", 2 },
        { 3, "9f7d9f16c962d9ff5022fff81cd59925ce3527f05ea47f623e3b19227ff6f20a", 2 }
    };

    private static ConfiguracaoDoAgente Antiga(int indice) => indice switch
    {
        0 => new(AgentKind.Codex, AgentPermissionProfile.Plan, AgentPermissionProfile.Manual, true, "fake-mini", "low",
            "linha 1\nlinha 2", [CapacidadeDoAgente.Revisar, CapacidadeDoAgente.Pesquisar],
            [FerramentaDoDante.Brain, FerramentaDoDante.Planilhas], ["@a", "@b"], new LimitesDoAgente(2, 1000)),
        1 => new(AgentKind.Claude, AgentPermissionProfile.Plan, AgentPermissionProfile.Plan, false),
        2 => new(AgentKind.Claude, AgentPermissionProfile.Plan, AgentPermissionProfile.Plan, false,
            ferramentas: [FerramentaDoDante.Coordenacao], podeConsultar: ["revisor", "pesquisador"],
            limitesDeDelegacao: new LimitesDeDelegacao(1, 2, 10, 30, 1)),
        _ => new(AgentKind.Codex, AgentPermissionProfile.Plan, AgentPermissionProfile.Plan, false,
            ferramentas: [FerramentaDoDante.Coordenacao], podeConsultar: ["revisor"])
    };

    [Theory]
    [MemberData(nameof(VersoesAntigas))]
    public void HashDasVersoesDosFormatos1E2NaoMuda(int indice, string hash, int formato)
    {
        var configuracao = Antiga(indice);
        Assert.Equal(hash, configuracao.Hash());
        Assert.Equal(formato, configuracao.Formato);
        Assert.False(configuracao.DefineConcessoes);
        Assert.DoesNotContain("skills", configuracao.JsonCanonico());
        Assert.DoesNotContain("memoria", configuracao.JsonCanonico());
        // Gravada e relida, continua íntegra.
        var versao = new Agente("antigo", null, null, 1, Agora).NovaVersao(configuracao, 1, Agora);
        Assert.Equal(hash, versao.HashDaConfiguracao);
        Assert.True(versao.Integra);
    }

    [Fact]
    public void Formato3SoQuandoAVersaoDefineConcessaoComJsonCanonicoFixo()
    {
        var a = ComConcessoes(
            skills: [new SkillConcedida("roteiro", HashB), new SkillConcedida("copy-social", HashA)],
            conectores: [new ConectorConcedido("crm", ["listar_contatos", "criar_nota"])],
            memoria: EscopoDeMemoria.Leitura);
        var b = ComConcessoes(
            skills: [new SkillConcedida("copy-social", HashA), new SkillConcedida("roteiro", HashB)],
            conectores: [new ConectorConcedido("crm", ["criar_nota", "listar_contatos"])],
            memoria: EscopoDeMemoria.Leitura);
        Assert.Equal(3, a.Formato);
        Assert.Equal(a.JsonCanonico(), b.JsonCanonico());
        Assert.Equal(a.Hash(), b.Hash());
        Assert.Equal(
            "{\"capacidades\":[\"Produzir\"],\"conectores\":[{\"ferramentas\":[\"criar_nota\",\"listar_contatos\"],\"nome\":\"crm\"}]," +
            "\"driver\":\"Claude\",\"esforco\":null,\"ferramentas\":[\"Brain\"],\"formato\":\"3\",\"instrucoes\":\"Marketing.\"," +
            "\"limites\":{\"execucoesSimultaneas\":null,\"minutosPorEtapa\":null,\"tokensPorExecucao\":null,\"turnosPorEtapa\":null}," +
            "\"memoria\":\"Leitura\",\"modelo\":null,\"perfilMaximo\":\"Plan\",\"perfilPadrao\":\"Plan\",\"podeEscrever\":false," +
            "\"repositorios\":[],\"skills\":[{\"hash\":\"" + HashA + "\",\"nome\":\"copy-social\"},{\"hash\":\"" + HashB +
            "\",\"nome\":\"roteiro\"}]}", a.JsonCanonico());
        // Cada concessão, sozinha, já leva ao formato 3, e muda o hash.
        var semConcessao = ComConcessoes();
        Assert.Equal(1, semConcessao.Formato);
        foreach (var uma in new[]
                 {
                     ComConcessoes(skills: [new SkillConcedida("roteiro", HashB)]),
                     ComConcessoes(conectores: [new ConectorConcedido("crm", ["criar_nota"])]),
                     ComConcessoes(memoria: EscopoDeMemoria.LeituraECaptura)
                 })
        {
            Assert.Equal(3, uma.Formato);
            Assert.NotEqual(semConcessao.Hash(), uma.Hash());
        }
        Assert.NotEqual(ComConcessoes(skills: [new SkillConcedida("roteiro", HashA)]).Hash(),
            ComConcessoes(skills: [new SkillConcedida("roteiro", HashB)]).Hash());
        Assert.NotEqual(ComConcessoes(memoria: EscopoDeMemoria.Leitura).Hash(),
            ComConcessoes(memoria: EscopoDeMemoria.LeituraECaptura).Hash());
        // Delegação e concessões juntas: formato 3, com as duas no JSON.
        var ambas = new ConfiguracaoDoAgente(AgentKind.Claude, AgentPermissionProfile.Plan, AgentPermissionProfile.Plan, false,
            ferramentas: [FerramentaDoDante.Coordenacao], podeConsultar: ["revisor"],
            skills: [new SkillConcedida("roteiro", HashB)]);
        Assert.Equal(3, ambas.Formato);
        Assert.Contains("\"delegacao\":", ambas.JsonCanonico());
        Assert.Contains("\"skills\":", ambas.JsonCanonico());
    }

    public static TheoryData<string> Recusadas => new()
    {
        "skill-repetida", "skill-repetida-com-outro-hash", "skill-nula", "skill-sem-nome", "skill-nome-maiusculo",
        "skill-nome-com-espaco", "skill-nome-com-quebra", "skill-hash-com-quebra", "conector-ferramenta-com-quebra",
        "skill-nome-longo", "skill-sem-hash", "skill-hash-curto", "skill-hash-maiusculo",
        "conector-repetido", "conector-nulo", "conector-sem-nome", "conector-sem-ferramentas", "conector-ferramentas-nulas",
        "conector-ferramenta-repetida", "conector-ferramenta-vazia", "conector-ferramenta-malformada", "conector-reservado",
        "conector-nome-malformado", "memoria-sem-brain", "memoria-invalida", "skills-demais", "conectores-demais",
        "ferramentas-demais"
    };

    [Theory]
    [MemberData(nameof(Recusadas))]
    public void ConcessaoRepetidaVaziaOuMalformadaEhRecusada(string caso)
    {
        Assert.ThrowsAny<ArgumentException>(() => caso switch
        {
            "skill-repetida" => ComConcessoes(skills: [new("roteiro", HashA), new("roteiro", HashA)]),
            "skill-repetida-com-outro-hash" => ComConcessoes(skills: [new("roteiro", HashA), new("roteiro", HashB)]),
            "skill-nula" => ComConcessoes(skills: [null!]),
            "skill-sem-nome" => ComConcessoes(skills: [new("", HashA)]),
            "skill-nome-maiusculo" => ComConcessoes(skills: [new("Roteiro", HashA)]),
            "skill-nome-com-espaco" => ComConcessoes(skills: [new("roteiro ", HashA)]),
            "skill-nome-com-quebra" => ComConcessoes(skills: [new("roteiro\n", HashA)]),
            "skill-hash-com-quebra" => ComConcessoes(skills: [new("roteiro", HashA + "\n")]),
            "conector-ferramenta-com-quebra" => ComConcessoes(conectores: [new("crm", ["criar_nota\n"])]),
            "skill-nome-longo" => ComConcessoes(skills: [new("a" + new string('b', 64), HashA)]),
            "skill-sem-hash" => ComConcessoes(skills: [new("roteiro", null!)]),
            "skill-hash-curto" => ComConcessoes(skills: [new("roteiro", "abc")]),
            "skill-hash-maiusculo" => ComConcessoes(skills: [new("roteiro", HashA.ToUpperInvariant())]),
            "conector-repetido" => ComConcessoes(conectores: [new("crm", ["a"]), new("crm", ["b"])]),
            "conector-nulo" => ComConcessoes(conectores: [null!]),
            "conector-sem-nome" => ComConcessoes(conectores: [new("", ["a"])]),
            "conector-sem-ferramentas" => ComConcessoes(conectores: [new("crm", [])]),
            "conector-ferramentas-nulas" => ComConcessoes(conectores: [new("crm", null!)]),
            "conector-ferramenta-repetida" => ComConcessoes(conectores: [new("crm", ["a", "a"])]),
            "conector-ferramenta-vazia" => ComConcessoes(conectores: [new("crm", [""])]),
            "conector-ferramenta-malformada" => ComConcessoes(conectores: [new("crm", ["Listar Contatos"])]),
            "conector-reservado" => ComConcessoes(conectores: [new("dante-brain", ["a"])]),
            "conector-nome-malformado" => ComConcessoes(conectores: [new("@crm", ["a"])]),
            "memoria-sem-brain" => ComConcessoes(memoria: EscopoDeMemoria.Leitura, ferramentas: []),
            "memoria-invalida" => ComConcessoes(memoria: (EscopoDeMemoria)7),
            "skills-demais" => ComConcessoes(skills: Enumerable.Range(0, ConfiguracaoDoAgente.MaximoDeSkills + 1)
                .Select(i => new SkillConcedida($"s{i}", HashA)).ToArray()),
            "conectores-demais" => ComConcessoes(conectores: Enumerable.Range(0, ConfiguracaoDoAgente.MaximoDeConectores + 1)
                .Select(i => new ConectorConcedido($"c{i}", ["a"])).ToArray()),
            _ => ComConcessoes(conectores: [new("crm", Enumerable.Range(0,
                ConfiguracaoDoAgente.MaximoDeFerramentasPorConector + 1).Select(i => $"f{i}").ToArray())])
        });
    }

    [Fact]
    public void SemBrainMemoriaEhSempreNenhuma()
    {
        Assert.Contains("brain", Assert.ThrowsAny<ArgumentException>(() =>
            ComConcessoes(memoria: EscopoDeMemoria.LeituraECaptura, ferramentas: [FerramentaDoDante.Planilhas])).Message);
        var semBrain = ComConcessoes(ferramentas: [FerramentaDoDante.Planilhas]);
        Assert.Equal(EscopoDeMemoria.Nenhuma, semBrain.Memoria);
        // Ter a concessão brain não concede memória sozinho.
        Assert.Equal(EscopoDeMemoria.Nenhuma, ComConcessoes().Memoria);
    }

    [Fact]
    public void ProduzirEAtenderSaoCapacidadesSemEscrita()
    {
        var configuracao = new ConfiguracaoDoAgente(AgentKind.Claude, AgentPermissionProfile.Plan, AgentPermissionProfile.Plan,
            false, capacidades: [CapacidadeDoAgente.Atender, CapacidadeDoAgente.Produzir, CapacidadeDoAgente.Revisar]);
        Assert.Equal([CapacidadeDoAgente.Revisar, CapacidadeDoAgente.Produzir, CapacidadeDoAgente.Atender],
            configuracao.Capacidades);
        Assert.Equal(1, configuracao.Formato);
        // Valores novos no fim do enum: a ordem canônica das capacidades antigas não muda.
        Assert.Equal([0, 1, 2, 3, 4, 5], Enum.GetValues<CapacidadeDoAgente>().Select(valor => (int)valor));
        // Os embutidos não ganham as capacidades novas: o hash das sessões deles não muda.
        var embutido = AgentesEmbutidos.Materializar(AgentKind.Claude, null, AgentPermissionProfile.Auto);
        Assert.DoesNotContain(CapacidadeDoAgente.Produzir, embutido.Capacidades);
        Assert.DoesNotContain(CapacidadeDoAgente.Atender, embutido.Capacidades);
        Assert.False(embutido.DefineConcessoes);
    }

    [Fact]
    public void VersaoGuardaAsConcessoesNormalizadasEImutaveis()
    {
        var configuracao = ComConcessoes(skills: [new SkillConcedida("roteiro", HashB)],
            conectores: [new ConectorConcedido("crm", ["listar_contatos", "criar_nota"])], memoria: EscopoDeMemoria.Leitura);
        var versao = new Agente("vendas", null, null, 1, Agora).NovaVersao(configuracao, 1, Agora);
        Assert.True(versao.Integra);
        Assert.Equal(configuracao.Hash(), versao.Configuracao.Hash());
        Assert.Equal(EscopoDeMemoria.Leitura, versao.Memoria);
        Assert.Equal(["criar_nota", "listar_contatos"], Assert.Single(versao.Conectores).Ferramentas);
        Assert.Equal(new SkillConcedida("roteiro", HashB), Assert.Single(versao.Skills));
        Assert.IsNotType<SkillConcedida[]>(versao.Skills);
        Assert.IsNotType<ConectorConcedido[]>(versao.Conectores);
        Assert.IsNotType<string[]>(versao.Conectores[0].Ferramentas);
        // A lista informada pelo chamador não alcança a versão congelada.
        var ferramentas = new[] { "criar_nota" };
        var outra = ComConcessoes(conectores: [new ConectorConcedido("crm", ferramentas)]);
        ferramentas[0] = "apagar_tudo";
        Assert.Equal(["criar_nota"], outra.Conectores[0].Ferramentas);
    }

    [Fact]
    public void CadastroEmJsonLeAsConcessoesDeFormaEstrita()
    {
        var json = """
            {"handle":"vendas","configuracao":{"driver":"Claude","capacidades":["Atender","Produzir"],"ferramentas":["Brain"],
             "instrucoes":"Prospecção.","skills":[{"nome":"roteiro","hash":"HASH"}],
             "conectores":[{"nome":"crm","ferramentas":["listar_contatos"]}],"memoria":"LeituraECaptura"}}
            """.Replace("HASH", HashB);
        var novo = CadastroEmJson.Agente(Encoding.UTF8.GetBytes(json), 7);
        Assert.Equal(new SkillConcedida("roteiro", HashB), Assert.Single(novo.Configuracao.Skills));
        Assert.Equal(("crm", "listar_contatos"),
            (novo.Configuracao.Conectores[0].Nome, Assert.Single(novo.Configuracao.Conectores[0].Ferramentas)));
        Assert.Equal(EscopoDeMemoria.LeituraECaptura, novo.Configuracao.Memoria);
        Assert.Equal([CapacidadeDoAgente.Atender, CapacidadeDoAgente.Produzir], novo.Configuracao.Capacidades);
        // Elemento nulo passa pela leitura (sem regra de domínio aqui) e é recusado pela configuração.
        var comNulo = CadastroEmJson.Agente("""{"handle":"x1","configuracao":{"driver":"Codex","skills":[null]}}"""u8, 7);
        Assert.ThrowsAny<ArgumentException>(() => new ConfiguracaoDoAgente(AgentKind.Codex, AgentPermissionProfile.Plan,
            AgentPermissionProfile.Plan, false, skills: comNulo.Configuracao.Skills));
        // Sem as chaves: nenhuma concessão.
        var simples = CadastroEmJson.Agente("""{"handle":"x1","configuracao":{"driver":"Codex"}}"""u8, 7);
        Assert.Equal((0, 0, EscopoDeMemoria.Nenhuma),
            (simples.Configuracao.Skills.Count, simples.Configuracao.Conectores.Count, simples.Configuracao.Memoria));
        foreach (var recusado in new[]
                 {
                     """{"handle":"x1","configuracao":{"driver":"Codex","memoria":1}}""",
                     """{"handle":"x1","configuracao":{"driver":"Codex","memoria":"Total"}}""",
                     """{"handle":"x1","configuracao":{"driver":"Codex","skills":null}}""",
                     """{"handle":"x1","configuracao":{"driver":"Codex","skills":[{"nome":"a","hash":"b","token":"c"}]}}""",
                     """{"handle":"x1","configuracao":{"driver":"Codex","conectores":[{"nome":"crm","ferramentas":null}]}}""",
                     """{"handle":"x1","configuracao":{"driver":"Codex","conectores":[{"nome":"crm","url":"http://x"}]}}"""
                 })
            Assert.True(Record.Exception(() => CadastroEmJson.Agente(Encoding.UTF8.GetBytes(recusado), 7)) is not null, recusado);
        Assert.ThrowsAny<JsonException>(() => CadastroEmJson.Agente(
            """{"handle":"x1","configuracao":{"driver":"Codex","memoria":1}}"""u8, 7));
    }

    [Fact]
    public async Task CadastroGravaExibeEHerdaAsConcessoes()
    {
        var memoria = new CadastroDeAgentesEmMemoria();
        await using var provider = memoria.Provider();
        var cadastro = provider.GetRequiredService<ICadastroDeAgentesAppService>();
        var criado = await cadastro.CriarAsync(new NovoAgenteDto("vendas", new ConfiguracaoDoAgenteDto
        {
            Driver = AgentKind.Claude, Instrucoes = "Prospecção.", Capacidades = [CapacidadeDoAgente.Atender],
            Ferramentas = [FerramentaDoDante.Brain], Skills = [new SkillConcedida("roteiro", HashB)],
            Conectores = [new ConectorConcedido("crm", ["listar_contatos", "criar_nota"])],
            Memoria = EscopoDeMemoria.Leitura
        }, 7));
        var v1 = criado.VersaoAtual!;
        Assert.Equal(3, v1.Configuracao.Formato);
        var detalhe = TelegramAgentes.Detalhe((await cadastro.ObterAsync("vendas"))!);
        Assert.Contains("Skills: roteiro (0123456789ab)", detalhe);
        Assert.Contains("Conectores: crm (criar_nota, listar_contatos)", detalhe);
        Assert.Contains("Memória: leitura", detalhe);
        Assert.Contains("Capacidades: atender", detalhe);

        // Editar outra coisa herda as concessões sem mudá-las.
        var v2 = (await cadastro.EditarAsync("vendas", new AlteracaoDoAgenteDto { Instrucoes = "Prospecção B2B." }, 7))
            .VersaoAtual!;
        Assert.Equal(v1.Configuracao.Skills, v2.Configuracao.Skills);
        Assert.Equal(v1.Configuracao.Conectores[0].Ferramentas, v2.Configuracao.Conectores[0].Ferramentas);
        Assert.Equal(EscopoDeMemoria.Leitura, v2.Configuracao.Memoria);
        // Retirar a concessão brain retira a memória.
        var v3 = (await cadastro.EditarAsync("vendas", new AlteracaoDoAgenteDto { Ferramentas = [] }, 7)).VersaoAtual!;
        Assert.Equal(EscopoDeMemoria.Nenhuma, v3.Configuracao.Memoria);
        Assert.Single(v3.Configuracao.Skills);
        Assert.All(memoria.Versoes, versao => Assert.True(versao.Integra));

        // Concessão inválida chega ao cadastro como recusa, sem gravar nada.
        var antes = memoria.Versoes.Count;
        await Assert.ThrowsAsync<ArgumentException>(() => cadastro.CriarAsync(new NovoAgenteDto("outro",
            new ConfiguracaoDoAgenteDto { Driver = AgentKind.Codex, Memoria = EscopoDeMemoria.Leitura }, 7)));
        await Assert.ThrowsAsync<ArgumentException>(() => cadastro.CriarAsync(new NovoAgenteDto("outro",
            new ConfiguracaoDoAgenteDto
            {
                Driver = AgentKind.Codex,
                Skills = [new SkillConcedida("roteiro", HashA), new SkillConcedida("roteiro", HashB)]
            }, 7)));
        Assert.Equal(antes, memoria.Versoes.Count);
    }

    // Propriedade repetida, em qualquer nível do JSON, é recusada antes de materializar: o último valor não vence.
    public static TheoryData<string> ComPropriedadeRepetida => new()
    {
        """{"handle":"x1","configuracao":{"driver":"Claude","ferramentas":["Brain"],"memoria":"Nenhuma","memoria":"LeituraECaptura"}}""",
        """{"handle":"x1","configuracao":{"driver":"Claude","ferramentas":[],"ferramentas":["Brain"]}}""",
        """{"handle":"x1","configuracao":{"driver":"Codex","skills":[],"skills":[{"nome":"roteiro","hash":"HASH"}]}}""",
        """{"handle":"x1","configuracao":{"driver":"Codex","skills":[{"nome":"roteiro","nome":"outra","hash":"HASH"}]}}""",
        """{"handle":"x1","configuracao":{"driver":"Codex","conectores":[{"nome":"crm","ferramentas":["ler"],"ferramentas":["apagar"]}]}}""",
        """{"handle":"x1","configuracao":{"driver":"Codex","limites":{"tokensPorExecucao":1,"tokensPorExecucao":2}}}""",
        """{"handle":"x1","configuracao":{"driver":"Codex","driver":"Claude"}}""",
        """{"handle":"x1","handle":"x2","configuracao":{"driver":"Codex"}}""",
        """{"handle":"x1","configuracao":{"driver":"Codex"},"configuracao":{"driver":"Claude"}}"""
    };

    [Theory]
    [MemberData(nameof(ComPropriedadeRepetida))]
    public void CadastroEmJsonRecusaPropriedadeRepetida(string json)
    {
        var bytes = Encoding.UTF8.GetBytes(json.Replace("HASH", HashB));
        // A recusa vem da repetição, não de outra regra da forma.
        Assert.Contains("Duplicate property", Assert.ThrowsAny<JsonException>(() => CadastroEmJson.Agente(bytes, 7)).Message);
    }

    [Fact]
    public void CadastroEmJsonRecusaPropriedadeRepetidaNoGrupo() =>
        Assert.ThrowsAny<JsonException>(() => CadastroEmJson.Grupo("""{"nome":"g","nome":"h","configuracao":{}}"""u8, 7));

    // Enum aceita exatamente um nome declarado. Nomes combinados por vírgula (que o conversor padrão soma mesmo sem
    // [Flags], muitas vezes caindo num valor definido), outra caixa, espaços e números em texto são recusados.
    public static TheoryData<string> EnumForaDoNomeUnico => new()
    {
        """{"handle":"x1","configuracao":{"driver":"Claude","ferramentas":["Brain"],"memoria":"Nenhuma, LeituraECaptura"}}""",
        """{"handle":"x1","configuracao":{"driver":"Claude","ferramentas":["Brain"],"memoria":"Leitura,Leitura"}}""",
        """{"handle":"x1","configuracao":{"driver":"Claude","ferramentas":["Brain"],"memoria":"Nenhuma,Leitura"}}""",
        """{"handle":"x1","configuracao":{"driver":"Claude","ferramentas":["Brain"],"memoria":"leitura"}}""",
        """{"handle":"x1","configuracao":{"driver":"Claude","ferramentas":["Brain"],"memoria":" Leitura"}}""",
        """{"handle":"x1","configuracao":{"driver":"Claude","ferramentas":["Brain"],"memoria":"1"}}""",
        """{"handle":"x1","configuracao":{"driver":"Codex, Claude"}}""",
        """{"handle":"x1","configuracao":{"driver":"claude"}}""",
        """{"handle":"x1","configuracao":{"driver":"Codex","perfilMaximo":"Manual, Auto"}}""",
        """{"handle":"x1","configuracao":{"driver":"Codex","ferramentas":["Brain, Planilhas"]}}""",
        """{"handle":"x1","configuracao":{"driver":"Codex","capacidades":["Revisar, Pesquisar"]}}""",
        """{"handle":"x1","configuracao":{"driver":"Codex","capacidades":["Implementar, Atender"]}}"""
    };

    [Theory]
    [MemberData(nameof(EnumForaDoNomeUnico))]
    public void CadastroEmJsonExigeUmUnicoNomeDeEnum(string json) =>
        Assert.ThrowsAny<JsonException>(() => CadastroEmJson.Agente(Encoding.UTF8.GetBytes(json), 7));

    [Fact]
    public void CadastroEmJsonAceitaCadaNomeDeEnumDeclarado()
    {
        foreach (var memoria in Enum.GetValues<EscopoDeMemoria>())
            Assert.Equal(memoria, CadastroEmJson.Agente(Encoding.UTF8.GetBytes(
                """{"handle":"x1","configuracao":{"driver":"Claude","ferramentas":["Brain"],"memoria":"NOME"}}"""
                    .Replace("NOME", memoria.ToString())), 7).Configuracao.Memoria);
        var todas = CadastroEmJson.Agente(Encoding.UTF8.GetBytes(
            """{"handle":"x1","configuracao":{"driver":"Codex","capacidades":[NOMES]}}""".Replace("NOMES",
                string.Join(",", Enum.GetNames<CapacidadeDoAgente>().Select(nome => $"\"{nome}\"")))), 7);
        Assert.Equal(Enum.GetValues<CapacidadeDoAgente>(), todas.Configuracao.Capacidades);
    }

    // A leitura do jsonb pelo EF devolve listas somente leitura em todos os níveis: um cast para IList não altera a versão
    // carregada. Conferido no conversor do modelo (sem banco) e no snapshot do comparador que o EF usa para detectar mudança.
    [Fact]
    public void ConcessoesLidasDoBancoSaoSomenteLeituraEmTodosOsNiveis()
    {
        using var contexto = new Dante.Infrastructure.Data.Orquestracao.OrquestracaoDbContext(
            Dante.Infrastructure.Data.Orquestracao.OrquestracaoDbContextFactory.Opcoes("Host=localhost;Database=nao_conectar"));
        var entidade = contexto.Model.FindEntityType(typeof(VersaoDoAgente))!;
        var conectores = entidade.FindProperty(nameof(VersaoDoAgente.Conectores))!;
        var skills = entidade.FindProperty(nameof(VersaoDoAgente.Skills))!;
        var lidos = (IReadOnlyList<ConectorConcedido>)conectores.GetValueConverter()!.ConvertFromProvider(
            """[{"nome":"crm","ferramentas":["criar_nota","listar_contatos"]}]""")!;
        var lidas = (IReadOnlyList<SkillConcedida>)skills.GetValueConverter()!.ConvertFromProvider(
            $$"""[{"nome":"roteiro","hash":"{{HashB}}"}]""")!;
        var copia = (IReadOnlyList<ConectorConcedido>)conectores.GetValueComparer().Snapshot(lidos)!;
        foreach (var lista in new[] { lidos, copia })
        {
            Assert.Equal(["criar_nota", "listar_contatos"], lista[0].Ferramentas);
            Assert.Throws<NotSupportedException>(() => ((IList<string>)lista[0].Ferramentas).Add("apagar_tudo"));
            Assert.Throws<NotSupportedException>(() => ((IList<string>)lista[0].Ferramentas)[0] = "apagar_tudo");
            Assert.Throws<NotSupportedException>(() => ((IList<ConectorConcedido>)lista).Add(new ConectorConcedido("erp", ["ler"])));
        }
        Assert.Throws<NotSupportedException>(() => ((IList<SkillConcedida>)lidas).Clear());
        Assert.Equal(new SkillConcedida("roteiro", HashB), Assert.Single(lidas));
        Assert.Empty((IReadOnlyList<ConectorConcedido>)conectores.GetValueConverter()!.ConvertFromProvider("[]")!);
    }

    // Nenhuma ferramenta exposta a agentes cria agente, versão ou concessão: as concessões só mudam pelo cadastro da pessoa
    // (Telegram, supervisão local e CLI), que cria uma versão nova.
    [Fact]
    public void NenhumaFerramentaDeAgenteAlteraConcessoes()
    {
        var nomes = ServidorMcpDoBrain.Ferramentas.Select(ferramenta => ferramenta.Nome)
            .Concat(Enum.GetValues<PerfilDeCoordenacao>().SelectMany(ServidorMcpDeCoordenacao.Catalogo)
                .Select(ferramenta => ferramenta.Nome))
            .Concat(FerramentasDePlanilhas())
            .Distinct().ToArray();
        Assert.NotEmpty(nomes);
        var proibido = new System.Text.RegularExpressions.Regex(
            "agente|vers[aã]o|concess|skill|conector|memoria|permiss|perfil|capacidade");
        Assert.All(nomes.Where(nome => nome != ServidorMcpDeCoordenacao.ConsultarAgente),
            nome => Assert.DoesNotMatch(proibido, nome));

        // E o código por trás dessas ferramentas não alcança o cadastro de agentes.
        var raiz = Raiz();
        var pastas = new[]
        {
            Path.Combine(raiz, "src", "Dante.Worker", "Brain"), Path.Combine(raiz, "src", "Dante.Worker", "Planilhas"),
            Path.Combine(raiz, "src", "Dante.Worker", "Coordenacao"), Path.Combine(raiz, "src", "Dante.Application", "Execucoes"),
            Path.Combine(raiz, "src", "Dante.Application", "Planilhas"),
            Path.Combine(raiz, "src", "Dante.Application", "CapturaDeConhecimento")
        };
        var cadastro = new System.Text.RegularExpressions.Regex(
            @"\bICadastroDeAgentesAppService\b|\bCadastroDeAgentesAppService\b|\bNovaVersao\s*\(|\bCadastroEmJson\b|\bAlteracaoDoAgenteDto\b|\bNovoAgenteDto\b");
        foreach (var arquivo in pastas.SelectMany(pasta => Directory.EnumerateFiles(pasta, "*.cs", SearchOption.AllDirectories)))
            Assert.False(cadastro.IsMatch(File.ReadAllText(arquivo)), arquivo);
    }

    private static IEnumerable<string> FerramentasDePlanilhas()
    {
        var metodo = typeof(ServidorMcpDePlanilhas).GetMethod("Ferramentas",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!;
        return ((JsonArray)metodo.Invoke(null, null)!).Select(item => item!["name"]!.GetValue<string>());
    }

    private static ConfiguracaoDoAgente ComConcessoes(IEnumerable<SkillConcedida>? skills = null,
        IEnumerable<ConectorConcedido>? conectores = null, EscopoDeMemoria memoria = EscopoDeMemoria.Nenhuma,
        IEnumerable<FerramentaDoDante>? ferramentas = null) =>
        new(AgentKind.Claude, AgentPermissionProfile.Plan, AgentPermissionProfile.Plan, false, instrucoes: "Marketing.",
            capacidades: [CapacidadeDoAgente.Produzir], ferramentas: ferramentas ?? [FerramentaDoDante.Brain],
            skills: skills, conectores: conectores, memoria: memoria);

    private static string Raiz()
    {
        for (var diretorio = new DirectoryInfo(AppContext.BaseDirectory); diretorio is not null; diretorio = diretorio.Parent)
            if (File.Exists(Path.Combine(diretorio.FullName, "Dante.sln"))) return diretorio.FullName;
        throw new DirectoryNotFoundException("Solution não encontrada.");
    }
}
