using System.Text.Json;
using Dante.Application.Execucoes;
using Dante.Domain.Execucoes;
using Dante.Infrastructure.Data.Orquestracao;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using static Dante.Tests.FilaDuravelPostgreSqlTests;

namespace Dante.Tests;

// #407 (AD-113): mensagem, conector e planilha existem como contrato, com o conteúdo inspecionado pela AD-145, e ninguém as executa ainda.
// Todas as credenciais são sintéticas.
public sealed class AcoesDaPlataformaTests
{
    private const string Canal = "telegram";
    private const long Dono = AprovacaoDeAcaoDominioTests.Dono;
    // Valor sintético que nunca pode aparecer no motivo da recusa.
    private const string Valor = "v4l0r-sint3tico";

    private static Dictionary<string, string> Mensagem() => new()
    {
        ["canal"] = "whatsapp", ["chave_de_idempotencia"] = "pedido-7-lembrete", ["conteudo"] = "Olá, Ana!\nSeu pedido 7 saiu para entrega.",
        ["destinatario"] = "+55 11 90000-0000", ["modelo"] = "aviso_de_entrega", ["modelo_hash"] = new('a', 64)
    };

    private static Dictionary<string, string> Conector() => new()
    {
        ["argumentos"] = "{\"assunto\":\"Reunião\",\"participantes\":[\"ana@example.com\"]}", ["catalogo_hash"] = new('b', 64),
        ["conector"] = "agenda", ["ferramenta"] = "criar_evento"
    };

    private static Dictionary<string, string> Planilha() => new()
    {
        ["alias"] = "vendas", ["intervalo"] = "Resumo!A1:B2", ["valores"] = "[[\"mês\",\"total\"],[\"dezembro\",1200.5]]",
        ["valores_anteriores_hash"] = new('c', 64)
    };

    private static PayloadDaAcao Montar(DefinicaoDeAcao acao, Dictionary<string, string> parametros, Guid? raiz = null, string? alvo = null) =>
        PayloadDaAcao.Montar(acao, raiz ?? Guid.NewGuid(), null, alvo, [], SolicitanteDaAcao.Dono(Canal, Dono), JsonSerializer.Serialize(parametros));

    private static IEnumerable<(DefinicaoDeAcao Acao, Func<Dictionary<string, string>> Validos)> Contratos() =>
        [(CatalogoDeAcoes.EnviarMensagem, Mensagem), (CatalogoDeAcoes.ExecutarConector, Conector), (CatalogoDeAcoes.EscreverPlanilha, Planilha)];

    [Fact]
    public void AsTresSaoProtegidasSemRepositorioSemConsumidorENaoSaoAutorizaveisPorRepositorio()
    {
        Assert.Equal(Contratos().Select(c => c.Acao), CatalogoDeAcoes.DaPlataforma);
        Assert.Equal(["conector.executar", "mensagem.enviar", "planilha.escrever"], CatalogoDeAcoes.DaPlataforma.Select(a => a.Nome).Order());
        foreach (var acao in CatalogoDeAcoes.DaPlataforma)
        {
            Assert.Same(acao, CatalogoDeAcoes.Obter(acao.Nome));
            Assert.Equal((ClasseDeRisco.EfeitoExterno, PoliticaDeAprovacao.Sempre, false), (acao.Risco, acao.Politica, acao.ExigeRepositorio));
            Assert.Contains(acao, CatalogoDeAcoes.Protegidas);
            // A escrita em planilha ganhou consumidor com a #430 (AD-130); as outras duas continuam só com contrato.
            Assert.Equal(!ReferenceEquals(acao, CatalogoDeAcoes.EscreverPlanilha), CatalogoDeAcoes.SemConsumidor.Contains(acao));
            Assert.DoesNotContain(acao, CatalogoDeAcoes.DoProvedorDeCodigo);
            Assert.DoesNotContain(acao.Nome, AutorizacaoPrevia.AcoesAutorizaveis);
            var quando = new DateTimeOffset(2026, 12, 19, 12, 0, 0, TimeSpan.Zero);
            Assert.Throws<ArgumentException>(() => new AutorizacaoPrevia("@app", Canal, Dono, new string('b', 64),
                [new GrupoAutorizado("eng", new string('c', 64))], [acao.Nome], [7], 1, 1, quando, quando.AddDays(1)));
        }
    }

    [Fact]
    public void PayloadExigeExatamenteOsParametrosNaFormaESemAlvo()
    {
        foreach (var (acao, validos) in Contratos())
        {
            Assert.Equal(acao.Parametros.Select(p => p.Nome), validos().Keys.Order(StringComparer.Ordinal));
            var raiz = Guid.NewGuid();
            var hash = Montar(acao, validos(), raiz).Hash;
            Assert.Equal(hash, Montar(acao, validos(), raiz).Hash);
            Assert.ThrowsAny<ArgumentException>(() => Montar(acao, validos(), alvo: "@dante"));
            Assert.ThrowsAny<ArgumentException>(() => Montar(acao, new(validos()) { ["extra"] = "x" }));
            foreach (var parametro in acao.Parametros)
            {
                var falta = validos();
                falta.Remove(parametro.Nome);
                Assert.ThrowsAny<ArgumentException>(() => Montar(acao, falta));
                // Texto onde o tipo pede outra coisa, e valor que não é texto JSON.
                var naoTexto = JsonSerializer.Serialize(validos().ToDictionary(p => p.Key, p => p.Key == parametro.Nome ? (object)7 : p.Value));
                Assert.ThrowsAny<ArgumentException>(() => PayloadDaAcao.Montar(acao, raiz, null, null, [], SolicitanteDaAcao.Dono(Canal, Dono), naoTexto));
                Assert.ThrowsAny<ArgumentException>(() => Montar(acao, new(validos()) { [parametro.Nome] = new string('x', parametro.Maximo + 1) }));
                Assert.ThrowsAny<ArgumentException>(() => Montar(acao, new(validos()) { [parametro.Nome] = "" }));
                var foraDoTipo = parametro.Tipo switch
                {
                    TipoDeParametroDaAcao.HashSha256 => new string('A', 64),
                    TipoDeParametroDaAcao.Json => "{\"a\":",
                    TipoDeParametroDaAcao.Texto => "linha\nquebrada",
                    _ => "\u0001"
                };
                Assert.ThrowsAny<ArgumentException>(() => Montar(acao, new(validos()) { [parametro.Nome] = foraDoTipo }));
            }
        }
    }

    [Theory]
    [InlineData("{\"b\":1,\"a\":[true,null,\"x\"]}", "{\"a\":[true,null,\"x\"],\"b\":1}")]
    [InlineData(" { \"a\" : { \"d\" : 2 , \"c\" : 1.50 } } ", "{\"a\":{\"c\":1.50,\"d\":2}}")]
    [InlineData("[[\"mês\",\"total\"]]", "[[\"mês\",\"total\"]]")]
    [InlineData("\"só texto\"", "\"só texto\"")]
    public void JsonEhGravadoNaFormaCanonica(string bruto, string canonico)
    {
        var raiz = Guid.NewGuid();
        var payload = Montar(CatalogoDeAcoes.ExecutarConector, new(Conector()) { ["argumentos"] = bruto }, raiz);
        Assert.Equal(canonico, PayloadDaAcao.Parametro(payload.Conteudo, "argumentos"));
        Assert.Equal(payload.Hash, Montar(CatalogoDeAcoes.ExecutarConector, new(Conector()) { ["argumentos"] = canonico }, raiz).Hash);
    }

    // A chave recebida que o catálogo não declara também é conteúdo de quem pede: em nenhuma das ações novas ela vai no motivo, nem sozinha,
    // nem repetida, nem com credencial. O nome declarado que falta ou se repete continua no motivo, porque é do catálogo.
    [Fact]
    public void ChaveDesconhecidaNuncaVaiNoMotivo()
    {
        string[] chaves = [Valor, "senha=" + Valor, "Authorization: Bearer " + Valor, "extra"];
        foreach (var (acao, validos) in Contratos())
        {
            foreach (var chave in chaves)
            {
                var falha = Assert.ThrowsAny<ArgumentException>(() => Montar(acao, new(validos()) { [chave] = "x" }));
                Assert.Contains("não permitido", falha.Message);
                Assert.DoesNotContain(chave, falha.Message);
                Assert.DoesNotContain(Valor, falha.Message);
                var json = JsonSerializer.Serialize(validos());
                var repetida = $"{{\"{chave}\":\"x\",\"{chave}\":\"y\",{json[1..]}";
                falha = Assert.ThrowsAny<ArgumentException>(() =>
                    PayloadDaAcao.Montar(acao, Guid.NewGuid(), null, null, [], SolicitanteDaAcao.Dono(Canal, Dono), repetida));
                Assert.DoesNotContain(chave, falha.Message);
                Assert.DoesNotContain(Valor, falha.Message);
            }
            var declarado = acao.Parametros[0].Nome;
            var dobrado = JsonSerializer.Serialize(validos())[..^1] + $",\"{declarado}\":\"x\"}}";
            Assert.Contains($"repetido {declarado}", Assert.ThrowsAny<ArgumentException>(() =>
                PayloadDaAcao.Montar(acao, Guid.NewGuid(), null, null, [], SolicitanteDaAcao.Dono(Canal, Dono), dobrado)).Message);
        }
    }

    // A normalização vale para o texto decodificado, nunca para o JSON cru: um escape que decodifica em forma decomposta é gravado
    // composto, e montar de novo a partir do que foi gravado dá o mesmo texto e o mesmo hash. Vale para chave e valor, em objeto e lista.
    [Theory]
    [InlineData("{\"x\":\"e\\u0301\"}", "{\"x\":\"é\"}")]
    [InlineData("{\"e\\u0301\":1}", "{\"é\":1}")]
    [InlineData("[\"cafe\\u0301\",[\"A\\u030a\"]]", "[\"café\",[\"Å\"]]")]
    [InlineData("{\"x\":\"a\\r\\nb\\rc\"}", "{\"x\":\"a\\nb\\nc\"}")]
    [InlineData("{\"x\":\" a \"}", "{\"x\":\" a \"}")]
    [InlineData("{\"z\":1,\"\\u00e9\":2,\"e\\u0301b\":3}", "{\"z\":1,\"é\":2,\"éb\":3}")]
    public void JsonCanonicoEhPontoFixoAoMontarDeNovo(string bruto, string canonico)
    {
        foreach (var (acao, validos, nome) in new[]
                 {
                     (CatalogoDeAcoes.ExecutarConector, (Func<Dictionary<string, string>>)Conector, "argumentos"),
                     (CatalogoDeAcoes.EscreverPlanilha, Planilha, "valores")
                 })
        {
            var raiz = Guid.NewGuid();
            var primeiro = Montar(acao, new(validos()) { [nome] = bruto }, raiz);
            var gravado = PayloadDaAcao.Parametro(primeiro.Conteudo, nome)!;
            Assert.Equal(canonico, gravado);
            var segundo = Montar(acao, new(validos()) { [nome] = gravado }, raiz);
            Assert.Equal(primeiro.Conteudo, segundo.Conteudo);
            Assert.Equal(primeiro.Hash, segundo.Hash);
            Assert.Equal(gravado, PayloadDaAcao.Parametro(segundo.Conteudo, nome));
        }
    }

    // Chaves diferentes no JSON cru que ficam iguais depois de decodificadas e normalizadas são repetidas já na primeira montagem.
    [Theory]
    [InlineData("{\"é\":1,\"e\\u0301\":2}")]
    [InlineData("{\"\\u00e9\":1,\"e\\u0301\":2}")]
    [InlineData("{\"a\":{\"é\":1,\"e\u0301\":2}}")]
    [InlineData("[{\"x\\r\\ny\":1,\"x\\ny\":2}]")]
    public void ChavesQueSoColidemDepoisDeNormalizadasSaoRecusadas(string bruto)
    {
        Assert.ThrowsAny<ArgumentException>(() => Montar(CatalogoDeAcoes.ExecutarConector, new(Conector()) { ["argumentos"] = bruto }));
        Assert.ThrowsAny<ArgumentException>(() => Montar(CatalogoDeAcoes.EscreverPlanilha, new(Planilha()) { ["valores"] = bruto }));
    }

    [Theory]
    [InlineData("{\"a\":1,\"a\":2}")]
    [InlineData("{\"a\":1}{\"b\":2}")]
    [InlineData("{\"a\":\"\\ud800\"}")]
    [InlineData("nada")]
    public void JsonInvalidoOuAmbiguoERecusado(string bruto)
    {
        Assert.ThrowsAny<ArgumentException>(() => Montar(CatalogoDeAcoes.ExecutarConector, new(Conector()) { ["argumentos"] = bruto }));
        Assert.ThrowsAny<ArgumentException>(() => Montar(CatalogoDeAcoes.EscreverPlanilha, new(Planilha()) { ["valores"] = bruto }));
    }

    [Fact]
    public void JsonAlemDaProfundidadeQueAInspecaoLeERecusado()
    {
        string Aninhado(int niveis) => new string('[', niveis) + new string(']', niveis);
        Montar(CatalogoDeAcoes.EscreverPlanilha, new(Planilha()) { ["valores"] = Aninhado(InspecaoDeCredenciais.ProfundidadeMaxima) });
        Assert.ThrowsAny<ArgumentException>(() =>
            Montar(CatalogoDeAcoes.EscreverPlanilha, new(Planilha()) { ["valores"] = Aninhado(InspecaoDeCredenciais.ProfundidadeMaxima + 1) }));
    }

    // A mesma credencial em frase, em campo, em célula e em objeto nome/valor.
    private static IEnumerable<string> FormasDaCredencial() =>
    [
        $"Senha do banco: {Valor}",
        JsonSerializer.Serialize(new { senha = Valor }),
        JsonSerializer.Serialize(new[] { new[] { "senha", Valor } }),
        JsonSerializer.Serialize(new { nome = "Authorization", valor = Valor })
    ];

    // Como cada forma entra num parâmetro: texto como veio; JSON como valor dentro de um objeto (a frase) ou como o próprio JSON.
    private static IEnumerable<string> NoParametro(ParametroDaAcao parametro, string forma) => parametro.Tipo == TipoDeParametroDaAcao.Json
        ? forma.StartsWith('{') || forma.StartsWith('[')
            ? [forma, JsonSerializer.Serialize(new { dados = JsonDocument.Parse(forma).RootElement })]
            : [JsonSerializer.Serialize(new { nota = forma }), JsonSerializer.Serialize(forma)]
        : [forma];

    [Fact]
    public void CredencialEmQualquerParametroLivreRecusaOPedidoSemLevarOConteudoNoMotivo()
    {
        var conferidos = 0;
        foreach (var (acao, validos) in Contratos())
            foreach (var parametro in acao.Parametros.Where(p => p.Tipo is TipoDeParametroDaAcao.Texto or TipoDeParametroDaAcao.TextoLongo
                         or TipoDeParametroDaAcao.Json))
                foreach (var forma in FormasDaCredencial())
                    foreach (var valor in NoParametro(parametro, forma))
                    {
                        var falha = Assert.ThrowsAny<ArgumentException>(() => Montar(acao, new(validos()) { [parametro.Nome] = valor }));
                        Assert.DoesNotContain(Valor, falha.Message);
                        Assert.Contains(parametro.Nome, falha.Message);
                        Assert.Contains("credencial", falha.Message);
                        conferidos++;
                    }
        // Mensagem: 5 textos; conector: 2 textos e 1 JSON; planilha: 2 textos e 1 JSON.
        Assert.Equal((5 + 2 + 2) * 4 + 2 * 8, conferidos);
    }

    [Fact]
    public void ReferenciaExataPassaEFicaComoVeioSemSerResolvida()
    {
        const string referencia = "secret://host/API_TOKEN";
        var mensagem = Montar(CatalogoDeAcoes.EnviarMensagem, new(Mensagem()) { ["conteudo"] = "token=" + referencia });
        Assert.Equal("token=" + referencia, PayloadDaAcao.Parametro(mensagem.Conteudo, "conteudo"));
        var conector = Montar(CatalogoDeAcoes.ExecutarConector,
            new(Conector()) { ["argumentos"] = JsonSerializer.Serialize(new { headers = new { authorization = referencia } }) });
        Assert.Contains(referencia, PayloadDaAcao.Parametro(conector.Conteudo, "argumentos"));
        var planilha = Montar(CatalogoDeAcoes.EscreverPlanilha,
            new(Planilha()) { ["valores"] = JsonSerializer.Serialize(new { senha = referencia }) });
        Assert.Contains(referencia, PayloadDaAcao.Parametro(planilha.Conteudo, "valores"));
        // Só a exata: qualquer coisa depois dela é conteúdo.
        Assert.ThrowsAny<ArgumentException>(() => Montar(CatalogoDeAcoes.EnviarMensagem,
            new(Mensagem()) { ["conteudo"] = $"token={referencia} {Valor}" }));
        Assert.ThrowsAny<ArgumentException>(() => Montar(CatalogoDeAcoes.EscreverPlanilha,
            new(Planilha()) { ["valores"] = JsonSerializer.Serialize(new { senha = "secret://outro/API_TOKEN" }) }));
    }

    // As ações que já existem não passam a usar a inspeção: o conteúdo, e com ele o hash, é o de antes.
    [Fact]
    public void AcoesExistentesNaoMudamDePayloadNemDeHash()
    {
        var payload = PayloadDaAcao.Montar(CatalogoDeAcoes.ComentarRevisao, Guid.Parse("11111111-1111-1111-1111-111111111111"), null, "@dante",
            ["github:pr"], SolicitanteDaAcao.Dono(Canal, Dono), JsonSerializer.Serialize(new Dictionary<string, string>
            {
                ["corpo"] = "senha=abc", ["head"] = new('a', 40), ["pull_request"] = "7", ["pull_request_id"] = "70", ["repositorio_id"] = "42"
            }));
        Assert.Equal("{\"acao\":\"github.comentar_revisao\",\"alvo\":\"@dante\",\"capacidades\":[\"github:pr\"],\"escopo\":\"UmaVez\"," +
            "\"etapa\":null,\"execucao\":\"11111111-1111-1111-1111-111111111111\",\"formato\":1,\"parametros\":{\"corpo\":\"senha=abc\"," +
            $"\"head\":\"{new string('a', 40)}\",\"pull_request\":\"7\",\"pull_request_id\":\"70\",\"repositorio_id\":\"42\"}}," +
            "\"solicitante\":{\"canal\":\"telegram\",\"tipo\":\"dono\",\"usuario\":1001}}", payload.Conteudo);
        Assert.Equal(Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(payload.Conteudo))),
            payload.Hash);
    }

    [PostgreSqlFact]
    public async Task BancoAceitaAsTresNinguemAsExecutaEAMigrationEhReversivel()
    {
        await using var banco = await FilaAsync();
        await using var provider = Provider(banco.ConnectionString);
        foreach (var (acao, validos) in Contratos())
        {
            var raiz = (await CriarAsync(provider, "raiz:" + Guid.NewGuid())).Execucao;
            var pedido = AprovacaoDeAcao.Solicitar(Montar(acao, validos(), raiz.Id), raiz, raiz, null, DateTimeOffset.UtcNow, null);
            await using var escopo = provider.CreateAsyncScope();
            var s = escopo.ServiceProvider;
            await s.GetRequiredService<IAprovacaoDeAcaoRepository>().AdicionarAsync(pedido);
            await s.GetRequiredService<IUnitOfWorkDaOrquestracao>().SalvarAlteracoesAsync();
            pedido.Aprovar(Canal, Dono, pedido.Hash, DateTimeOffset.UtcNow);
            await s.GetRequiredService<IUnitOfWorkDaOrquestracao>().SalvarAlteracoesAsync();
            var resultado = await s.GetRequiredService<IConsumidorDeAcoesAprovadas>().ExecutarAsync(new(Canal, Dono), pedido.Id);
            if (ReferenceEquals(acao, CatalogoDeAcoes.EscreverPlanilha))
            {
                // Com consumidor desde a #430 (AD-130), composto pelo host: numa execução que não é de demanda de um projeto, o pedido é
                // cancelado com o aviso ao dono, e nada começa.
                Assert.NotNull(s.GetService<Dante.Application.Planilhas.IPlanilhasDaExecucaoAppService>());
                Assert.NotNull(resultado);
                Assert.Equal(ResultadoDaExecucaoDeAcao.Revogada, resultado.Resultado);
                Assert.Equal(Dante.Application.Planilhas.PlanilhasDaExecucaoAppService.AvisoForaDoProjeto, resultado.Aprovacao!.Motivo);
                Assert.Equal(1L, await Escalar(banco, "SELECT count(*) FROM orquestracao.aprovacoes_de_acao WHERE " +
                    $"id = '{pedido.Id}' AND estado = {(int)EstadoDaAprovacaoDeAcao.Cancelada} AND iniciada_em IS NULL"));
                continue;
            }
            Assert.Equal(ResultadoDaExecucaoDeAcao.SemExecutor, resultado!.Resultado);
            Assert.Contains("não tem executor", Dante.Worker.Telegram.TelegramAprovacoesDeAcao.Execucao(resultado));
            Assert.Equal(1L, await Escalar(banco, "SELECT count(*) FROM orquestracao.aprovacoes_de_acao WHERE " +
                $"id = '{pedido.Id}' AND estado = {(int)EstadoDaAprovacaoDeAcao.Aprovada} AND iniciada_em IS NULL"));
        }
        // O banco aceita só o catálogo, e com o risco do catálogo.
        var risco = await Assert.ThrowsAsync<PostgresException>(() => Executar(banco, "ALTER TABLE orquestracao.aprovacoes_de_acao DISABLE TRIGGER USER; " +
            "UPDATE orquestracao.aprovacoes_de_acao SET risco = 1 WHERE acao = 'mensagem.enviar'"));
        Assert.Equal("ck_aprovacoes_de_acao_acao", risco.ConstraintName);
        var fora = await Assert.ThrowsAsync<PostgresException>(() => Executar(banco, "ALTER TABLE orquestracao.aprovacoes_de_acao DISABLE TRIGGER USER; " +
            "ALTER TABLE orquestracao.aprovacoes_de_acao DROP CONSTRAINT ck_aprovacoes_de_acao_payload; " +
            "UPDATE orquestracao.aprovacoes_de_acao SET acao = 'mensagem.enviar_em_massa' WHERE acao = 'mensagem.enviar'"));
        Assert.Equal("ck_aprovacoes_de_acao_acao", fora.ConstraintName);

        await using var limpo = await FilaAsync();
        await using var contexto = new OrquestracaoDbContext(OrquestracaoDbContextFactory.Opcoes(limpo.ConnectionString));
        // A autorização por projeto (AD-112) também cita a ação no seu CHECK; aqui só importa o da aprovação.
        const string novas = "SELECT count(*) FROM pg_constraint WHERE pg_get_constraintdef(oid) LIKE '%planilha.escrever%' " +
            "AND conname = 'ck_aprovacoes_de_acao_acao'";
        Assert.Equal(1L, await Escalar(limpo, novas));
        await contexto.GetService<IMigrator>().MigrateAsync("20261219174616_OperacaoPermanente");
        Assert.Equal(0L, await Escalar(limpo, novas));
        Assert.Equal(1L, await Escalar(limpo, "SELECT count(*) FROM pg_constraint WHERE pg_get_constraintdef(oid) LIKE '%github.disparar_ci%' " +
            "AND conname = 'ck_aprovacoes_de_acao_acao'"));
        await contexto.Database.MigrateAsync();
        Assert.Equal(1L, await Escalar(limpo, novas));
        Assert.False(contexto.Database.HasPendingModelChanges());
    }
}
