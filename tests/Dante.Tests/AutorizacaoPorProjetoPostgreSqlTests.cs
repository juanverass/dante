using System.Text.Json;
using Dante.Application.Agentes;
using Dante.Application.Demandas;
using Dante.Application.Execucoes;
using Dante.Application.Grupos;
using Dante.Domain.Agentes;
using Dante.Domain.Demandas;
using Dante.Domain.Execucoes;
using Dante.Infrastructure.Data.Orquestracao;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Npgsql;
using static Dante.Tests.FilaDuravelPostgreSqlTests;

namespace Dante.Tests;

// #419 (AD-112): a autorização por projeto no gateway da AD-72, contra PostgreSQL real e descartável (DANTE_TEST_POSTGRES). Ela só
// responde "aprova este pedido?", dentro do que o dono confirmou; o banco confere de novo e conta os usos com a autorização travada.
public sealed class AutorizacaoPorProjetoPostgreSqlTests
{
    private static readonly ProprietarioDaExecucao Dono = DemandasEmMemoria.Dono;
    private static readonly DateTimeOffset Inicio = new(2026, 12, 21, 12, 0, 0, TimeSpan.Zero);

    [PostgreSqlFact]
    public async Task PedidosSimultaneosNuncaPassamDoLimiteDiarioNemDoTotal()
    {
        await using var banco = await FilaAsync();
        var relogio = new RelogioManual(Inicio);
        await using var provider = Criar(banco, relogio);
        var cenario = await PrepararAsync(provider);
        await AutorizarAsync(provider, usos: 3, porDia: 2);

        var primeiros = await AprovarJuntosAsync(provider, await PedidosAsync(provider, cenario, 6));
        Assert.Equal(2, primeiros.Count(d => d == DesfechoDaDecisaoDeAcao.Aprovada));
        Assert.Equal(4, primeiros.Count(d => d == DesfechoDaDecisaoDeAcao.ForaDaAutorizacao));
        Assert.Equal(4L, await Escalar(banco, "SELECT count(*) FROM orquestracao.aprovacoes_de_acao WHERE estado = 0"));

        // Um dia depois, a janela diária abre de novo, e o total (3) corta antes dela.
        relogio.Avancar(TimeSpan.FromHours(25));
        var depois = await AprovarJuntosAsync(provider, await PedidosAsync(provider, cenario, 4, inicio: 10));
        Assert.Equal(1, depois.Count(d => d == DesfechoDaDecisaoDeAcao.Aprovada));
        Assert.Equal(3L, await Escalar(banco, "SELECT count(*) FROM orquestracao.aprovacoes_de_acao WHERE id_autorizacao_previa IS NOT NULL"));

        // Nem por fora da Application: o banco recusa o quarto uso.
        Assert.Equal(PostgresErrorCodes.RestrictViolation, (await Assert.ThrowsAsync<PostgresException>(() => Executar(banco, """
            UPDATE orquestracao.aprovacoes_de_acao SET estado = 1, canal_do_decisor = canal_do_dono, id_do_decisor = id_do_dono,
                decidida_em = criada_em + interval '1 minute', id_autorizacao_previa = (SELECT id FROM orquestracao.autorizacoes_previas)
            WHERE id = (SELECT id FROM orquestracao.aprovacoes_de_acao WHERE estado = 0 ORDER BY criada_em DESC LIMIT 1)
            """))).SqlState);
    }

    [PostgreSqlFact]
    public async Task ForaDoConteudoConfirmadoOPedidoFicaPendenteEOBancoRecusa()
    {
        await using var banco = await FilaAsync();
        var relogio = new RelogioManual(Inicio);
        await using var provider = Criar(banco, relogio);
        var cenario = await PrepararAsync(provider);
        var autorizacao = await AutorizarAsync(provider, usos: 10, porDia: 10);
        Assert.Equal((null, null, (int?)null, cenario.IdProjeto), (autorizacao.Alias, autorizacao.HashDaPolitica, autorizacao.Paralelismo,
            autorizacao.IdProjeto));

        var planilha = await PedidoAsync(provider, cenario.Execucao, CatalogoDeAcoes.EscreverPlanilha, new()
        {
            ["alias"] = "vendas", ["intervalo"] = "A1:B2", ["valores"] = "[[1]]", ["valores_anteriores_hash"] = new('c', 64)
        }, cenario.Versao, cenario.Hash);
        var revisor = await PedidoAsync(provider, cenario.Execucao, CatalogoDeAcoes.ExecutarConector, Conector(1), cenario.VersaoDoRevisor,
            cenario.HashDoRevisor);
        var doDono = await PedidoAsync(provider, cenario.Execucao, CatalogoDeAcoes.ExecutarConector, Conector(2), null, null);
        foreach (var pedido in new[] { planilha, revisor, doDono })
        {
            var decisao = await AprovarAsync(provider, pedido);
            Assert.Equal((DesfechoDaDecisaoDeAcao.ForaDaAutorizacao, EstadoDaAprovacaoDeAcao.Pendente),
                (decisao.Desfecho, decisao.Aprovacao!.Estado));
            Assert.NotNull(decisao.Motivo);
        }
        // Execução sem demanda: nenhuma autorização a iniciou, como antes.
        var avulsa = new Execucao(99, TipoDeExecucao.Avulsa, Dono.Canal, Dono.IdDoUsuario, "{}", "sem demanda", Inicio);
        await GravarAsync(provider, (s, _) => s.GetRequiredService<IExecucaoRepository>().AdicionarAsync(avulsa));
        var semDemanda = await PedidoAsync(provider, avulsa, CatalogoDeAcoes.ExecutarConector, Conector(3), cenario.Versao, cenario.Hash);
        await Assert.ThrowsAsync<InvalidOperationException>(() => AprovarAsync(provider, semDemanda));
        Assert.Equal(DesfechoDaDecisaoDeAcao.Aprovada,
            (await AprovarAsync(provider, await PedidoAsync(provider, cenario.Execucao, CatalogoDeAcoes.ExecutarConector, Conector(4),
                cenario.Versao, cenario.Hash))).Desfecho);

        foreach (var sql in new[]
                 {
                     // Ação, agente e solicitante fora da cobertura, e execução sem demanda.
                     Aprovar(planilha, autorizacao.Id), Aprovar(revisor, autorizacao.Id), Aprovar(doDono, autorizacao.Id),
                     Aprovar(semDemanda, autorizacao.Id),
                     // O conteúdo é imutável e não conduz Issues da esteira.
                     "UPDATE orquestracao.autorizacoes_previas SET maximo_de_usos = 100",
                     "UPDATE orquestracao.autorizacoes_previas SET agentes = '{}'",
                     $"""
                     INSERT INTO orquestracao.issues_da_esteira (id, id_autorizacao, id_execucao, alias, issue, tentativa, estado, criada_em,
                         atualizada_em)
                     VALUES (gen_random_uuid(), '{autorizacao.Id}', '{cenario.Execucao.Id}', '@app', 7, 1, 0, now(), now())
                     """
                 })
            Assert.Equal(PostgresErrorCodes.RestrictViolation,
                (await Assert.ThrowsAsync<PostgresException>(() => Executar(banco, sql))).SqlState);
        Assert.Equal(3L, await Escalar(banco, "SELECT count(*) FROM orquestracao.aprovacoes_de_acao WHERE estado = 0 AND id_execucao = " +
            $"'{cenario.Execucao.Id}'"));
    }

    [PostgreSqlTheory]
    [InlineData("autorizacao")]
    [InlineData("projeto")]
    [InlineData("todas")]
    [InlineData("pausar")]
    public async Task PausarOuRevogarEntreAprovacaoEExecucaoImpedeOEfeito(string como)
    {
        await using var banco = await FilaAsync();
        await using var provider = Criar(banco, new RelogioManual(Inicio));
        var cenario = await PrepararAsync(provider);
        var autorizacao = await AutorizarAsync(provider, usos: 5, porDia: 5);
        var pedido = (await PedidosAsync(provider, cenario, 1)).Single();
        Assert.Equal(DesfechoDaDecisaoDeAcao.Aprovada, (await AprovarAsync(provider, pedido)).Desfecho);

        var encerradas = await Autorizacoes(provider, s => como switch
        {
            "autorizacao" => s.RevogarAsync(Dono, autorizacao.Id, "fim").ContinueWith(t => (IReadOnlyList<AutorizacaoPreviaDto>)new[] { t.Result! }),
            "projeto" => s.RevogarDoProjetoAsync(Dono, "site", "fim"),
            "todas" => s.RevogarTodasAsync(Dono, "fim"),
            _ => s.PausarTodasAsync(Dono, "pausa")
        });
        Assert.Equal([autorizacao.Id], encerradas.Select(a => a.Id));
        var executou = false;
        var resultado = await Gateway(provider, g => g.ExecutarAsync(pedido, new ExecucaoDaAcaoProtegida(CatalogoDeAcoes.ExecutarConector,
            (a, _) => throw new InvalidOperationException("não remonta"), (a, _) =>
            {
                executou = true;
                return Task.FromResult<DesfechoDaAcaoProtegida>(new DesfechoDaAcaoProtegida.Executada("feito"));
            })));
        Assert.Equal((ResultadoDaExecucaoDeAcao.NaoAutorizada, EstadoDaAprovacaoDeAcao.Cancelada), (resultado.Resultado, resultado.Aprovacao!.Estado));
        Assert.False(executou);
    }

    [PostgreSqlFact]
    public async Task RevogadaPorForaDaApplicationNaoComecaOQueAprovou()
    {
        await using var banco = await FilaAsync();
        await using var provider = Criar(banco, new RelogioManual(Inicio));
        var cenario = await PrepararAsync(provider);
        await AutorizarAsync(provider, usos: 5, porDia: 5);
        var pedidos = await PedidosAsync(provider, cenario, 2);
        foreach (var pedido in pedidos) await AprovarAsync(provider, pedido);
        await Executar(banco, "UPDATE orquestracao.autorizacoes_previas SET estado = 3, encerrada_em = now()");

        // O banco recusa começar, e o gateway cancela sem executar.
        Assert.Equal(PostgresErrorCodes.RestrictViolation, (await Assert.ThrowsAsync<PostgresException>(() => Executar(banco,
            $"UPDATE orquestracao.aprovacoes_de_acao SET estado = 5, iniciada_em = decidida_em WHERE id = '{pedidos[0]}'"))).SqlState);
        var executou = false;
        var resultado = await Gateway(provider, g => g.ExecutarAsync(pedidos[1], new ExecucaoDaAcaoProtegida(CatalogoDeAcoes.ExecutarConector,
            (a, _) => throw new InvalidOperationException("não remonta"), (a, _) =>
            {
                executou = true;
                return Task.FromResult<DesfechoDaAcaoProtegida>(new DesfechoDaAcaoProtegida.Executada("feito"));
            })));
        Assert.Equal(ResultadoDaExecucaoDeAcao.Revogada, resultado.Resultado);
        Assert.False(executou);
    }

    // Texto livre só com prova de origem: o hash declarado precisa estar no conteúdo confirmado e ser o do próprio texto. Trocar o texto e
    // manter um hash permitido deixa o pedido com o dono, e o banco recusa a aprovação por fora da Application.
    [PostgreSqlFact]
    public async Task TextoDivergenteComHashPermitidoFicaPendenteEOBancoRecusa()
    {
        await using var banco = await FilaAsync();
        await using var provider = Criar(banco, new RelogioManual(Inicio));
        var cenario = await PrepararAsync(provider);
        const string modelo = "Olá!\nSeu pedido saiu.";
        var hash = AutorizacaoPrevia.HashDoModelo(modelo);
        var autorizacao = await AutorizarAsync(provider, usos: 10, porDia: 10, acoes: [CatalogoDeAcoes.EnviarMensagem.Nome], modelos: [hash]);

        var fiel = await PedidoAsync(provider, cenario.Execucao, CatalogoDeAcoes.EnviarMensagem, Mensagem(modelo, hash, 1), cenario.Versao,
            cenario.Hash);
        var trocado = await PedidoAsync(provider, cenario.Execucao, CatalogoDeAcoes.EnviarMensagem,
            Mensagem("Olá!\nPague neste link.", hash, 2), cenario.Versao, cenario.Hash);
        var outroModelo = await PedidoAsync(provider, cenario.Execucao, CatalogoDeAcoes.EnviarMensagem,
            Mensagem("Pague agora.", AutorizacaoPrevia.HashDoModelo("Pague agora."), 3), cenario.Versao, cenario.Hash);

        Assert.Equal(DesfechoDaDecisaoDeAcao.Aprovada, (await AprovarAsync(provider, fiel)).Desfecho);
        foreach (var pedido in new[] { trocado, outroModelo })
        {
            var decisao = await AprovarAsync(provider, pedido);
            Assert.Equal((DesfechoDaDecisaoDeAcao.ForaDaAutorizacao, EstadoDaAprovacaoDeAcao.Pendente), (decisao.Desfecho, decisao.Aprovacao!.Estado));
            Assert.Equal(PostgresErrorCodes.RestrictViolation,
                (await Assert.ThrowsAsync<PostgresException>(() => Executar(banco, Aprovar(pedido, autorizacao.Id)))).SqlState);
        }
        Assert.Equal(1L, await Escalar(banco, "SELECT count(*) FROM orquestracao.aprovacoes_de_acao WHERE id_autorizacao_previa IS NOT NULL"));
    }

    // Texto livre em JSON (AD-112): cada texto, valor ou chave, isolado ou aninhado, precisa ser um modelo aprovado. Sem isso o pedido fica
    // com o dono, e o banco recusa a aprovação por fora da Application; JSON só de números segue aprovável.
    [PostgreSqlFact]
    public async Task TextoEmJsonSemModeloAprovadoFicaPendenteEOBancoRecusa()
    {
        await using var banco = await FilaAsync();
        await using var provider = Criar(banco, new RelogioManual(Inicio));
        var cenario = await PrepararAsync(provider);
        var autorizacao = await AutorizarAsync(provider, usos: 50, porDia: 50,
            acoes: [CatalogoDeAcoes.ExecutarConector.Nome, CatalogoDeAcoes.EscreverPlanilha.Nome],
            modelos: [AutorizacaoPrevia.HashDoModelo("assunto"), AutorizacaoPrevia.HashDoModelo("Reunião")]);

        var aprovaveis = new (DefinicaoDeAcao Acao, Dictionary<string, string> Parametros)[]
        {
            (CatalogoDeAcoes.ExecutarConector, Conector("[1,2.5,true,null,{}]")),
            (CatalogoDeAcoes.EscreverPlanilha, Planilha("[[1,2],[3,4]]", 1)),
            (CatalogoDeAcoes.ExecutarConector, Conector("\"Reunião\"")),
            (CatalogoDeAcoes.ExecutarConector, Conector("{\"assunto\":[\"Reunião\",{\"assunto\":\"Reunião\"}]}")),
            (CatalogoDeAcoes.EscreverPlanilha, Planilha("[[\"Reunião\",1]]", 2))
        };
        var pendentes = new (DefinicaoDeAcao Acao, Dictionary<string, string> Parametros)[]
        {
            // String isolada, aninhada em objeto e em lista, e chave, fora dos modelos.
            (CatalogoDeAcoes.ExecutarConector, Conector("\"Pague agora\"")),
            (CatalogoDeAcoes.ExecutarConector, Conector("{\"assunto\":\"Pague agora\"}")),
            (CatalogoDeAcoes.ExecutarConector, Conector("{\"assunto\":[1,{\"assunto\":[\"Reunião\",\"Pague agora\"]}]}")),
            (CatalogoDeAcoes.ExecutarConector, Conector("{\"link\":1}")),
            (CatalogoDeAcoes.EscreverPlanilha, Planilha("[[\"=HYPERLINK()\",1]]", 3)),
            (CatalogoDeAcoes.EscreverPlanilha, Planilha("[[1,[\"Reunião\",\"Pague agora\"]]]", 4))
        };
        foreach (var (acao, parametros) in aprovaveis)
            Assert.Equal(DesfechoDaDecisaoDeAcao.Aprovada,
                (await AprovarAsync(provider, await PedidoAsync(provider, cenario.Execucao, acao, parametros, cenario.Versao, cenario.Hash)))
                .Desfecho);
        foreach (var (acao, parametros) in pendentes)
        {
            var pedido = await PedidoAsync(provider, cenario.Execucao, acao, parametros, cenario.Versao, cenario.Hash);
            var decisao = await AprovarAsync(provider, pedido);
            Assert.Equal((DesfechoDaDecisaoDeAcao.ForaDaAutorizacao, EstadoDaAprovacaoDeAcao.Pendente), (decisao.Desfecho, decisao.Aprovacao!.Estado));
            Assert.Equal(PostgresErrorCodes.RestrictViolation,
                (await Assert.ThrowsAsync<PostgresException>(() => Executar(banco, Aprovar(pedido, autorizacao.Id)))).SqlState);
        }
        Assert.Equal((long)aprovaveis.Length,
            await Escalar(banco, "SELECT count(*) FROM orquestracao.aprovacoes_de_acao WHERE id_autorizacao_previa IS NOT NULL"));

        // Sem nenhum modelo, nenhum texto em JSON passa no banco, nem aninhado.
        var semModelos = await PedidoAsync(provider, cenario.Execucao, CatalogoDeAcoes.ExecutarConector, Conector("[[\"Reunião\"]]"),
            cenario.Versao, cenario.Hash);
        await Autorizacoes(provider, s => s.RevogarAsync(Dono, autorizacao.Id, "fim"));
        var outra = await AutorizarAsync(provider, usos: 5, porDia: 5, acoes: [CatalogoDeAcoes.ExecutarConector.Nome]);
        Assert.Empty(outra.Modelos);
        Assert.Equal(DesfechoDaDecisaoDeAcao.ForaDaAutorizacao, (await AprovarAsync(provider, semModelos)).Desfecho);
        Assert.Equal(PostgresErrorCodes.RestrictViolation,
            (await Assert.ThrowsAsync<PostgresException>(() => Executar(banco, Aprovar(semModelos, outra.Id)))).SqlState);
    }

    // Autorização malformada gravada por fora da Application (AD-112): NULL ou valor que não é SHA-256 nas listas, com o conteúdo e o hash
    // correspondentes, é recusado pelo CHECK. E, mesmo com o CHECK ausente, o trigger só aprova texto por correspondência positiva: um NULL
    // na lista de modelos não torna desconhecida, e por isso ignorada, a conferência de cada texto.
    [PostgreSqlFact]
    public async Task ListaComNuloNaoAprovaTextoSemModelo()
    {
        await using var banco = await FilaAsync();
        await using var provider = Criar(banco, new RelogioManual(Inicio));
        var cenario = await PrepararAsync(provider);
        var reuniao = AutorizacaoPrevia.HashDoModelo("Reunião");
        var autorizacao = await AutorizarAsync(provider, usos: 10, porDia: 10,
            acoes: [CatalogoDeAcoes.ExecutarConector.Nome, CatalogoDeAcoes.EscreverPlanilha.Nome], modelos: [reuniao]);
        await Autorizacoes(provider, s => s.RevogarAsync(Dono, autorizacao.Id, "fim"));

        foreach (var modelos in new[] { "ARRAY[NULL]::text[]", $"ARRAY['{reuniao}', NULL]::text[]", "ARRAY['nao-e-hash']::text[]",
                     $"ARRAY['{reuniao.ToUpperInvariant()}']::text[]" })
            Assert.Equal(PostgresErrorCodes.CheckViolation, (await Assert.ThrowsAsync<PostgresException>(() =>
                Executar(banco, Copia(autorizacao.Id, $"modelos = {modelos}", "modelos", $"to_jsonb({modelos})")))).SqlState);
        foreach (var coluna in new[] { "grupos", "agentes", "acoes" })
            Assert.Contains((await Assert.ThrowsAsync<PostgresException>(() => Executar(banco,
                    Copia(autorizacao.Id, $"{coluna} = {coluna} || NULL::text", coluna, $"to_jsonb({coluna} || NULL::text)")))).SqlState,
                new[] { PostgresErrorCodes.CheckViolation, PostgresErrorCodes.RestrictViolation });
        Assert.Equal(1L, await Escalar(banco, "SELECT count(*) FROM orquestracao.autorizacoes_previas"));

        var pedidos = new[]
        {
            await PedidoAsync(provider, cenario.Execucao, CatalogoDeAcoes.ExecutarConector, Conector("\"Pague agora\""), cenario.Versao,
                cenario.Hash),
            await PedidoAsync(provider, cenario.Execucao, CatalogoDeAcoes.ExecutarConector, Conector("{\"link\":[\"Pague agora\"]}"),
                cenario.Versao, cenario.Hash),
            await PedidoAsync(provider, cenario.Execucao, CatalogoDeAcoes.EscreverPlanilha, Planilha("[[\"=HYPERLINK()\"]]", 1),
                cenario.Versao, cenario.Hash)
        };
        foreach (var modelos in new[] { "ARRAY[NULL]::text[]", $"ARRAY['{reuniao}', NULL]::text[]" })
            foreach (var pedido in pedidos)
            {
                // Tudo numa transação desfeita ao final: o desfecho da aprovação volta como o código do erro.
                var desfecho = await Assert.ThrowsAsync<PostgresException>(() => Executar(banco, $$"""
                    DO $teste$
                    DECLARE nova uuid := gen_random_uuid();
                    BEGIN
                        ALTER TABLE orquestracao.autorizacoes_previas DROP CONSTRAINT ck_autorizacoes_previas_limites;
                        {{Copia(autorizacao.Id, $"id = nova, modelos = {modelos}", "modelos", $"to_jsonb({modelos})")}}
                        UPDATE orquestracao.autorizacoes_previas SET estado = 1, confirmada_em = criada_em WHERE id = nova;
                        BEGIN
                            {{Aprovar(pedido, Guid.Empty).Replace($"'{Guid.Empty}'", "nova")}};
                        EXCEPTION WHEN restrict_violation THEN
                            RAISE EXCEPTION 'recusada' USING ERRCODE = 'P0091';
                        END;
                        RAISE EXCEPTION 'aprovada' USING ERRCODE = 'P0092';
                    END $teste$
                    """));
                Assert.Equal("P0091", desfecho.SqlState);
            }
        Assert.Equal(0L, await Escalar(banco, "SELECT count(*) FROM orquestracao.aprovacoes_de_acao WHERE id_autorizacao_previa IS NOT NULL"));
    }

    // Criação ≤ confirmação ≤ uso < vencimento (AD-112). Uma autorização criada à frente, gravada por fora da Application com o
    // conteúdo e o hash correspondentes, não pode ser confirmada antes da criação (CHECK) nem aprovar pedidos antes da criação ou da
    // confirmação (trigger): sem isso, a cobertura passaria dos 30 dias. O deslocamento é de 2 horas para que todos os usos caiam no
    // prazo de 24 horas do próprio pedido: a recusa vem só da vigência da autorização, e o controle pode ser aprovado.
    [PostgreSqlFact]
    public async Task ConfirmarOuUsarAntesDaCriacaoNaoAntecipaAVigencia()
    {
        await using var banco = await FilaAsync();
        await using var provider = Criar(banco, new RelogioManual(Inicio));
        var cenario = await PrepararAsync(provider);
        var autorizacao = await AutorizarAsync(provider, usos: 10, porDia: 10);
        await Autorizacoes(provider, s => s.RevogarAsync(Dono, autorizacao.Id, "fim"));
        var pedido = (await PedidosAsync(provider, cenario, 1)).Single();
        const string futura = "id = nova, criada_em = criada_em + interval '2 hours', valida_ate = valida_ate + interval '2 hours', " +
            "conteudo = jsonb_set(conteudo::jsonb, '{criadaEm}', to_jsonb(criada_em + interval '2 hours'))::text";

        string Caso(string confirmacao, string uso) => $$"""
            DO $teste$
            DECLARE nova uuid := gen_random_uuid();
            BEGIN
                {{Copia(autorizacao.Id, futura, "validaAte", "to_jsonb(valida_ate)")}}
                UPDATE orquestracao.autorizacoes_previas SET estado = 1, confirmada_em = {{confirmacao}} WHERE id = nova;
                BEGIN
                    {{Aprovar(pedido, Guid.Empty).Replace($"'{Guid.Empty}'", "nova")
                        .Replace("criada_em + interval '1 minute'", $"(SELECT {uso} FROM orquestracao.autorizacoes_previas WHERE id = nova)")}};
                EXCEPTION WHEN restrict_violation THEN
                    RAISE EXCEPTION 'recusada' USING ERRCODE = 'P0091';
                END;
                RAISE EXCEPTION 'aprovada' USING ERRCODE = 'P0092';
            END $teste$
            """;

        // Confirmar antes da criação ou no vencimento: o CHECK recusa.
        foreach (var confirmacao in new[] { "criada_em - interval '31 days'", "criada_em - interval '1 microsecond'", "valida_ate" })
            Assert.Equal(PostgresErrorCodes.CheckViolation,
                (await Assert.ThrowsAsync<PostgresException>(() => Executar(banco, Caso(confirmacao, "confirmada_em")))).SqlState);
        // Confirmada uma hora depois da criação: usar antes da criação, ou entre a criação e a confirmação, o trigger recusa.
        foreach (var uso in new[] { "criada_em - interval '1 hour'", "criada_em - interval '1 microsecond'", "criada_em",
                     "confirmada_em - interval '1 microsecond'" })
            Assert.Equal("P0091",
                (await Assert.ThrowsAsync<PostgresException>(() => Executar(banco, Caso("criada_em + interval '1 hour'", uso)))).SqlState);
        // Controle: o mesmo pedido, na confirmação ou depois dela, é aprovado.
        foreach (var uso in new[] { "confirmada_em", "confirmada_em + interval '1 hour'" })
            Assert.Equal("P0092",
                (await Assert.ThrowsAsync<PostgresException>(() => Executar(banco, Caso("criada_em + interval '1 hour'", uso)))).SqlState);
        Assert.Equal(1L, await Escalar(banco, "SELECT count(*) FROM orquestracao.autorizacoes_previas"));
        Assert.Equal(0L, await Escalar(banco, "SELECT count(*) FROM orquestracao.aprovacoes_de_acao WHERE id_autorizacao_previa IS NOT NULL"));
    }

    // O início faz parte do conteúdo confirmado (AD-112): criada_em diferente do criadaEm do conteúdo, com conteúdo e hash íntegros, é
    // recusado pelo CHECK na inserção, nos dois sentidos e em todos os formatos. Sem isso, uma proposta de 10 dias à frente gravada com
    // criada_em antecipada seria confirmada e aprovaria pedidos antes do início confirmado, mantendo o hash.
    [PostgreSqlFact]
    public async Task CriacaoDivergenteDoConteudoEhRecusadaComHashIntegro()
    {
        await using var banco = await FilaAsync();
        await using var provider = Criar(banco, new RelogioManual(Inicio));
        var cenario = await PrepararAsync(provider);
        var autorizacao = await AutorizarAsync(provider, usos: 10, porDia: 10);
        await Autorizacoes(provider, s => s.RevogarAsync(Dono, autorizacao.Id, "fim"));
        var pedido = (await PedidosAsync(provider, cenario, 1)).Single();
        const string mesmoConteudo = "conteudo::jsonb -> 'criadaEm'";
        static void Conteudo(PostgresException erro) =>
            Assert.Equal((PostgresErrorCodes.CheckViolation, "ck_autorizacoes_previas_conteudo"), (erro.SqlState, erro.ConstraintName));

        foreach (var deslocamento in new[] { "- interval '9 days'", "- interval '1 microsecond'", "+ interval '1 microsecond'",
                     "+ interval '1 hour'" })
            Conteudo(await Assert.ThrowsAsync<PostgresException>(() =>
                Executar(banco, Copia(autorizacao.Id, $"criada_em = criada_em {deslocamento}", "criadaEm", mesmoConteudo))));

        // O caso completo: proposta futura no conteúdo, criada_em antecipada para o presente, confirmada e usada antes do início.
        var antecipada = await Assert.ThrowsAsync<PostgresException>(() => Executar(banco, $$"""
            DO $teste$
            DECLARE nova uuid := gen_random_uuid();
            BEGIN
                {{Copia(autorizacao.Id, "id = nova, valida_ate = valida_ate + interval '9 days', " +
                    "conteudo = jsonb_set(jsonb_set(conteudo::jsonb, '{criadaEm}', to_jsonb(criada_em + interval '9 days')), " +
                    "'{validaAte}', to_jsonb(valida_ate + interval '9 days'))::text", "criadaEm", mesmoConteudo)}}
                UPDATE orquestracao.autorizacoes_previas SET estado = 1, confirmada_em = criada_em WHERE id = nova;
                {{Aprovar(pedido, Guid.Empty).Replace($"'{Guid.Empty}'", "nova")}};
            END $teste$
            """));
        Conteudo(antecipada);

        // Controle: a mesma cópia com criada_em igual ao conteúdo é aceita.
        await Executar(banco, Copia(autorizacao.Id, "criada_em = criada_em", "criadaEm", mesmoConteudo));
        Assert.Equal(2L, await Escalar(banco, "SELECT count(*) FROM orquestracao.autorizacoes_previas"));

        // O formato da esteira tem a mesma regra: o criadaEm do conteúdo sempre foi gravado.
        Guid daEsteira;
        await using (var escopo = provider.CreateAsyncScope())
        {
            var nova = AutorizacaoPreviaDominioTests.Nova(canal: Dono.Canal, dono: Dono.IdDoUsuario, quando: Inicio);
            await escopo.ServiceProvider.GetRequiredService<IAutorizacaoPreviaRepository>().AdicionarAsync(nova);
            await escopo.ServiceProvider.GetRequiredService<IUnitOfWorkDaOrquestracao>().SalvarAlteracoesAsync();
            daEsteira = nova.Id;
        }
        Conteudo(await Assert.ThrowsAsync<PostgresException>(() =>
            Executar(banco, Copia(daEsteira, "criada_em = criada_em - interval '1 day'", "criadaEm", mesmoConteudo))));
        Assert.Equal(0L, await Escalar(banco, "SELECT count(*) FROM orquestracao.aprovacoes_de_acao WHERE id_autorizacao_previa IS NOT NULL"));
    }

    // Cobertura pela equipe: só o agente que participa da versão dela congelada na execução raiz. Outro agente na mesma execução, sem
    // autorização própria, fica pendente, e o banco recusa a aprovação por fora da Application.
    [PostgreSqlFact]
    public async Task EquipeSoCobreQuemParticipaDaVersaoDela()
    {
        await using var banco = await FilaAsync();
        await using var provider = Criar(banco, new RelogioManual(Inicio));
        var cenario = await PrepararAsync(provider);
        var autorizacao = await AutorizarAsync(provider, usos: 10, porDia: 10, equipes: ["eng"], agentes: []);
        Assert.Equal(["eng:" + cenario.HashDaEquipe], autorizacao.Grupos);
        Assert.Empty(autorizacao.Agentes);

        // codex-rev participa da eng; codex-fora, não.
        var membro = await PedidoAsync(provider, cenario.DaEquipe, CatalogoDeAcoes.ExecutarConector, Conector(1), cenario.VersaoDoRevisor,
            cenario.HashDoRevisor);
        var alheio = await PedidoAsync(provider, cenario.DaEquipe, CatalogoDeAcoes.ExecutarConector, Conector(2), cenario.VersaoAlheia,
            cenario.HashAlheio);
        // Membro da equipe numa execução sem a equipe: nada a cobrir.
        var semEquipe = await PedidoAsync(provider, cenario.Execucao, CatalogoDeAcoes.ExecutarConector, Conector(3), cenario.VersaoDoRevisor,
            cenario.HashDoRevisor);

        Assert.Equal(DesfechoDaDecisaoDeAcao.Aprovada, (await AprovarAsync(provider, membro)).Desfecho);
        foreach (var pedido in new[] { alheio, semEquipe })
        {
            var decisao = await AprovarAsync(provider, pedido);
            Assert.Equal((DesfechoDaDecisaoDeAcao.ForaDaAutorizacao, EstadoDaAprovacaoDeAcao.Pendente), (decisao.Desfecho, decisao.Aprovacao!.Estado));
            Assert.Equal(PostgresErrorCodes.RestrictViolation,
                (await Assert.ThrowsAsync<PostgresException>(() => Executar(banco, Aprovar(pedido, autorizacao.Id)))).SqlState);
        }
        Assert.Equal(1L, await Escalar(banco, "SELECT count(*) FROM orquestracao.aprovacoes_de_acao WHERE id_autorizacao_previa IS NOT NULL"));
    }

    // Corrida: uma aprovação grava enquanto o dono pausa ou revoga. A mudança trava a autorização antes de consultar o que ela aprovou, então
    // a aprovação que terminou primeiro é cancelada na mesma transação, e nada executa, nem depois de retomar.
    [PostgreSqlTheory]
    [InlineData("pausar")]
    [InlineData("revogar")]
    public async Task AprovacaoSimultaneaAPausaOuRevogacaoEhCancelada(string como)
    {
        await using var banco = await FilaAsync();
        await using var provider = Criar(banco, new RelogioManual(Inicio));
        var cenario = await PrepararAsync(provider);
        var autorizacao = await AutorizarAsync(provider, usos: 5, porDia: 5);
        var pedido = (await PedidosAsync(provider, cenario, 1)).Single();

        // A aprovação, por outra conexão, trava a autorização e fica aberta enquanto o dono decide.
        await using var conexao = new NpgsqlConnection(banco.ConnectionString);
        await conexao.OpenAsync();
        await using var transacao = await conexao.BeginTransactionAsync();
        await using (var comando = new NpgsqlCommand(Aprovar(pedido, autorizacao.Id), conexao, transacao))
            Assert.Equal(1, await comando.ExecuteNonQueryAsync());
        var mudanca = Autorizacoes(provider, s => como == "pausar" ? s.PausarAsync(Dono, autorizacao.Id, "pausa")
            : s.RevogarAsync(Dono, autorizacao.Id, "fim"));
        await Task.Delay(TimeSpan.FromMilliseconds(500));
        Assert.False(mudanca.IsCompleted);
        await transacao.CommitAsync();
        Assert.Equal(como == "pausar" ? EstadoDaAutorizacaoPrevia.Pausada : EstadoDaAutorizacaoPrevia.Revogada, (await mudanca)!.Estado);

        Assert.Equal(1L, await Escalar(banco, $"SELECT count(*) FROM orquestracao.aprovacoes_de_acao WHERE id = '{pedido}' AND " +
            $"estado = {(int)EstadoDaAprovacaoDeAcao.Cancelada} AND id_autorizacao_previa = '{autorizacao.Id}'"));
        if (como == "pausar") await Autorizacoes(provider, s => s.RetomarAsync(Dono, autorizacao.Id));
        var executou = false;
        var resultado = await Gateway(provider, g => g.ExecutarAsync(pedido, new ExecucaoDaAcaoProtegida(CatalogoDeAcoes.ExecutarConector,
            (a, _) => throw new InvalidOperationException("não remonta"), (a, _) =>
            {
                executou = true;
                return Task.FromResult<DesfechoDaAcaoProtegida>(new DesfechoDaAcaoProtegida.Executada("feito"));
            })));
        Assert.Equal(ResultadoDaExecucaoDeAcao.NaoAutorizada, resultado.Resultado);
        Assert.False(executou);
        Assert.Equal(1L, await Escalar(banco, $"SELECT count(*) FROM orquestracao.aprovacoes_de_acao WHERE id = '{pedido}' AND " +
            $"estado = {(int)EstadoDaAprovacaoDeAcao.Cancelada} AND iniciada_em IS NULL"));
    }

    // O corte da consulta vale para o histórico (#497, AD-163): a autorização por projeto ativa ou pausada continua listada, uma vez só,
    // depois de mais de 20 registros mais novos do dono.
    [PostgreSqlFact]
    public async Task ListaAAutorizacaoDoProjetoEmVigorAlemDoCorteSemRepetir()
    {
        await using var banco = await FilaAsync();
        var relogio = new RelogioManual(Inicio);
        await using var provider = Criar(banco, relogio);
        await PrepararAsync(provider);
        var autorizacao = await AutorizarAsync(provider, usos: 5, porDia: 5);
        var lista = await Autorizacoes(provider, s => s.ListarAsync(Dono));
        Assert.Equal([autorizacao.Id], lista.Select(a => a.Id));

        await using (var escopo = provider.CreateAsyncScope())
            await escopo.ServiceProvider.GetRequiredService<IProjetosOperacionaisAppService>().CriarAsync(Dono,
                new NovoProjetoOperacionalDto("loja", "Loja") { Agentes = ["codex-dev"] });
        for (var i = 0; i < 21; i++)
        {
            relogio.Avancar(TimeSpan.FromMinutes(1));
            await Autorizacoes(provider, s => s.ProporNoProjetoAsync(Dono, new NovaAutorizacaoDoProjetoDto("loja", [], ["codex-dev"],
                [CatalogoDeAcoes.ExecutarConector.Nome], 5, 5, TimeSpan.FromDays(7))));
        }
        foreach (var pausar in new[] { false, true })
        {
            if (pausar) await Autorizacoes(provider, s => s.PausarAsync(Dono, autorizacao.Id, "pausa"));
            lista = await Autorizacoes(provider, s => s.ListarAsync(Dono));
            Assert.Equal(21, lista.Count);
            Assert.Equal(autorizacao.Id, Assert.Single(lista, a => a.IdProjeto == autorizacao.IdProjeto).Id);
            Assert.Equal(autorizacao.Id, lista[^1].Id);
        }
    }

    // #430 (AD-130): o limite de planilha proposto fica preso ao ID que o alias tem agora no cadastro visto pelo projeto. Planilha de
    // outro projeto é recusada como a inexistente, e sem o cadastro de planilhas nenhum limite é proposto.
    [PostgreSqlFact]
    public async Task LimiteDePlanilhaPropostoFicaPresoAoIdDaPlanilhaDoProjeto()
    {
        await using var banco = await FilaAsync();
        var diretorio = Directory.CreateTempSubdirectory("dante-430-cadastro-").FullName;
        try
        {
            var cadastro = new Dante.Infrastructure.Planilhas.CadastroDePlanilhasEmArquivo(diretorio);
            foreach (var (alias, id, projeto) in new[] { ("clientes", "id-clientes-a", "site"), ("folha", "id-folha", "outro") })
                await cadastro.SalvarAsync(new Dante.Application.Planilhas.PlanilhaCadastradaDto
                {
                    Alias = alias, IdDaPlanilha = id, Titulo = alias, Projetos = [projeto], CadastradaEm = DateTimeOffset.UnixEpoch
                });
            await using var provider = Provider(banco.ConnectionString, new RelogioManual(Inicio), configurar: s =>
            {
                s.Replace(ServiceDescriptor.Singleton<IAgentModelCatalog>(new CatalogoDeModelosFixo()));
                s.RemoveAll<Dante.Application.Planilhas.ICadastroDePlanilhas>();
                s.AddSingleton<Dante.Application.Planilhas.ICadastroDePlanilhas>(cadastro);
            });
            await PrepararAsync(provider);
            NovaAutorizacaoDoProjetoDto Nova(string planilha) => new("site", [], ["codex-dev"], [CatalogoDeAcoes.EscreverPlanilha.Nome], 5, 5,
                TimeSpan.FromDays(7), Planilhas: [new LimiteDePlanilhaDto(planilha, "Contatos!B2:C10", 4)]);
            var proposta = await Autorizacoes(provider, s => s.ProporNoProjetoAsync(Dono, Nova("clientes")));
            var limite = Assert.Single(proposta.Planilhas);
            Assert.Equal(("clientes", "id-clientes-a", "'Contatos'!B2:C10", 4),
                (limite.Planilha, limite.IdDaPlanilha, limite.Intervalo, limite.MaximoDeCelulas));
            var outra = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                Autorizacoes(provider, s => s.ProporNoProjetoAsync(Dono, Nova("folha"))));
            var inexistente = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                Autorizacoes(provider, s => s.ProporNoProjetoAsync(Dono, Nova("nenhuma"))));
            Assert.Equal(inexistente.Message.Replace("nenhuma", "folha"), outra.Message);

            await using var semCadastro = Provider(banco.ConnectionString, new RelogioManual(Inicio), configurar: s =>
            {
                s.Replace(ServiceDescriptor.Singleton<IAgentModelCatalog>(new CatalogoDeModelosFixo()));
                s.RemoveAll<Dante.Application.Planilhas.ICadastroDePlanilhas>();
            });
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                Autorizacoes(semCadastro, s => s.ProporNoProjetoAsync(Dono, Nova("clientes"))));
        }
        finally
        {
            Directory.Delete(diretorio, recursive: true);
        }
    }

    // ---- apoio ----

    private sealed record Cenario(Guid IdProjeto, Execucao Execucao, Guid Versao, string Hash, Guid VersaoDoRevisor, string HashDoRevisor,
        Execucao DaEquipe, string HashDaEquipe, Guid VersaoAlheia, string HashAlheio);

    // A migration é uma só e reversível: volta ao formato 1 sem o projeto, sem as funções novas e sem as ações da plataforma no CHECK.
    [PostgreSqlFact]
    public async Task MigrationDaAutorizacaoPorProjetoEhReversivel()
    {
        await using var limpo = await FilaAsync();
        await using var contexto = new OrquestracaoDbContext(OrquestracaoDbContextFactory.Opcoes(limpo.ConnectionString));
        const string formato2 = "SELECT (SELECT count(*) FROM pg_constraint WHERE conname = 'ck_autorizacoes_previas_limites' AND " +
            "pg_get_constraintdef(oid) LIKE '%planilha.escrever%') + (SELECT count(*) FROM information_schema.columns WHERE " +
            "table_schema = 'orquestracao' AND table_name = 'autorizacoes_previas' AND column_name IN ('id_projeto', 'maximo_de_usos', " +
            "'maximo_de_usos_por_dia', 'agentes', 'modelos')) + (SELECT count(*) FROM pg_proc WHERE proname IN " +
            "('conferir_projeto_da_autorizacao', 'recusar_issue_da_autorizacao_do_projeto'))";
        Assert.Equal(8L, await Escalar(limpo, formato2));
        await contexto.GetService<IMigrator>().MigrateAsync("20261221013351_ConcessoesDoAgente");
        Assert.Equal(0L, await Escalar(limpo, formato2));
        Assert.Equal(1L, await Escalar(limpo, "SELECT count(*) FROM pg_constraint WHERE conname = 'ck_autorizacoes_previas_limites' AND " +
            "pg_get_constraintdef(oid) LIKE '%github.disparar_ci%'"));
        await contexto.Database.MigrateAsync();
        Assert.Equal(8L, await Escalar(limpo, formato2));
        Assert.False(contexto.Database.HasPendingModelChanges());
    }

    private static ServiceProvider Criar(Banco banco, TimeProvider relogio) => Provider(banco.ConnectionString, relogio,
        configurar: s => s.Replace(ServiceDescriptor.Singleton<IAgentModelCatalog>(new CatalogoDeModelosFixo())));

    // Agentes codex-dev e codex-rev, a equipe eng (os dois) ativa, codex-fora fora dela, o projeto site (eng e codex-dev) e duas demandas
    // dele: uma com uma execução avulsa e outra com uma execução da equipe.
    private static async Task<Cenario> PrepararAsync(ServiceProvider provider)
    {
        await using var escopo = provider.CreateAsyncScope();
        var s = escopo.ServiceProvider;
        var cadastro = s.GetRequiredService<ICadastroDeAgentesAppService>();
        await CadastroDeGruposAppServiceTests.CriarAgentesAsync(cadastro);
        await cadastro.CriarAsync(new NovoAgenteDto("codex-fora", new ConfiguracaoDoAgenteDto
        {
            Driver = AgentKind.Codex, Capacidades = [CapacidadeDoAgente.Revisar], Repositorios = ["@dante"]
        }, 1));
        var gruposDeAgentes = s.GetRequiredService<ICadastroDeGruposAppService>();
        var eng = await gruposDeAgentes.CriarAsync(new NovoGrupoDto("eng", CadastroDeGruposAppServiceTests.Configuracao(), 1));
        await gruposDeAgentes.AtivarAsync("eng", 1, eng.VersaoAtual!.HashDaConfiguracao, 1);
        var projeto = await s.GetRequiredService<IProjetosOperacionaisAppService>().CriarAsync(Dono,
            new NovoProjetoOperacionalDto("site", "Site da loja") { Grupos = ["eng"], Agentes = ["codex-dev"] });
        var demanda = (await s.GetRequiredService<IDemandasAppService>().CriarAsync(Dono, new NovaDemandaDto("site", "Avisos",
            "Avisar clientes.", TipoDeDestinatario.Agente, "codex-dev", OrigemDaDemanda.Pessoa, "avisos")
        {
            CriteriosDeAceite = ["Clientes avisados."], Pronta = true
        })).Demanda;
        var execucao = new Execucao(1, TipoDeExecucao.Avulsa, Dono.Canal, Dono.IdDoUsuario, "{}", "avisos", Inicio, idDemanda: demanda.Id);
        await s.GetRequiredService<IExecucaoRepository>().AdicionarAsync(execucao);
        var daEquipe = (await s.GetRequiredService<IDemandasAppService>().CriarAsync(Dono, new NovaDemandaDto("site", "Agenda",
            "Marcar reuniões.", TipoDeDestinatario.Agente, "codex-dev", OrigemDaDemanda.Pessoa, "agenda")
        {
            CriteriosDeAceite = ["Reuniões marcadas."], Pronta = true
        })).Demanda;
        var execucaoDaEquipe = new Execucao(2, TipoDeExecucao.Roteiro, Dono.Canal, Dono.IdDoUsuario, "{}", "agenda", Inicio,
            idVersaoDoGrupo: eng.VersaoAtual.Id, idDemanda: daEquipe.Id);
        await s.GetRequiredService<IExecucaoRepository>().AdicionarAsync(execucaoDaEquipe);
        await s.GetRequiredService<IUnitOfWorkDaOrquestracao>().SalvarAlteracoesAsync();
        var (versao, hash) = await VersaoAsync(s, "codex-dev");
        var (revisor, hashDoRevisor) = await VersaoAsync(s, "codex-rev");
        var (alheia, hashAlheio) = await VersaoAsync(s, "codex-fora");
        return new Cenario(projeto.Id, execucao, versao, hash, revisor, hashDoRevisor, execucaoDaEquipe, eng.VersaoAtual.HashDaConfiguracao,
            alheia, hashAlheio);
    }

    private static async Task<(Guid, string)> VersaoAsync(IServiceProvider s, string handle)
    {
        var agente = await s.GetRequiredService<IAgenteRepository>().ObterPorHandleAsync(handle) ?? throw new InvalidOperationException(handle);
        var versao = await s.GetRequiredService<IVersaoDoAgenteRepository>().ObterPorIdAsync(agente.IdVersaoAtual!.Value) ??
            throw new InvalidOperationException(handle);
        return (versao.Id, versao.HashDaConfiguracao);
    }

    private static async Task<AutorizacaoPreviaDto> AutorizarAsync(ServiceProvider provider, int usos, int porDia,
        IReadOnlyList<string>? equipes = null, IReadOnlyList<string>? agentes = null, IReadOnlyList<string>? acoes = null,
        IReadOnlyList<string>? modelos = null)
    {
        var proposta = await Autorizacoes(provider, s => s.ProporNoProjetoAsync(Dono, new NovaAutorizacaoDoProjetoDto("site", equipes ?? [],
            agentes ?? ["codex-dev"], acoes ?? [CatalogoDeAcoes.ExecutarConector.Nome], usos, porDia, TimeSpan.FromDays(7), modelos)));
        return (await Autorizacoes(provider, s => s.ConfirmarAsync(Dono, proposta.Id, proposta.Hash)))!;
    }

    // Argumentos sem texto: chaves e strings em JSON são texto livre e pedem modelo aprovado.
    private static Dictionary<string, string> Conector(int i) => Conector($"[{i}]");

    private static Dictionary<string, string> Conector(string argumentos) => new()
    {
        ["argumentos"] = argumentos, ["catalogo_hash"] = new('b', 64), ["conector"] = "agenda", ["ferramenta"] = "criar_evento"
    };

    private static Dictionary<string, string> Planilha(string valores, int i) => new()
    {
        ["alias"] = "vendas", ["intervalo"] = $"A{i}:B{i}", ["valores"] = valores, ["valores_anteriores_hash"] = new('c', 64)
    };

    private static Dictionary<string, string> Mensagem(string conteudo, string modeloHash, int i) => new()
    {
        ["canal"] = "whatsapp", ["chave_de_idempotencia"] = $"aviso-{i}", ["conteudo"] = conteudo, ["destinatario"] = "+55 11 90000-0000",
        ["modelo"] = "aviso_de_entrega", ["modelo_hash"] = modeloHash
    };

    private static async Task<Guid[]> PedidosAsync(ServiceProvider provider, Cenario cenario, int quantos, int inicio = 0)
    {
        var ids = new List<Guid>();
        for (var i = inicio; i < inicio + quantos; i++)
            ids.Add(await PedidoAsync(provider, cenario.Execucao, CatalogoDeAcoes.ExecutarConector, Conector(i), cenario.Versao, cenario.Hash));
        return [.. ids];
    }

    // O pedido do agente, como o SolicitarAsync o gravaria a partir da etapa da sessão; sem versão, é do dono.
    private static async Task<Guid> PedidoAsync(ServiceProvider provider, Execucao execucao, DefinicaoDeAcao acao,
        Dictionary<string, string> parametros, Guid? versao, string? hash)
    {
        var solicitante = versao is { } id ? SolicitanteDaAcao.Agente(id, hash!) : SolicitanteDaAcao.Dono(Dono.Canal, Dono.IdDoUsuario);
        var relogio = provider.GetRequiredService<TimeProvider>();
        var pedido = AprovacaoDeAcao.Solicitar(PayloadDaAcao.Montar(acao, execucao.Id, null, null, [], solicitante,
            JsonSerializer.Serialize(parametros)), execucao, execucao, null, relogio.GetUtcNow());
        await GravarAsync(provider, (s, _) => s.GetRequiredService<IAprovacaoDeAcaoRepository>().AdicionarAsync(pedido));
        return pedido.Id;
    }

    private static async Task GravarAsync(ServiceProvider provider, Func<IServiceProvider, CancellationToken, Task> gravar)
    {
        await using var escopo = provider.CreateAsyncScope();
        await gravar(escopo.ServiceProvider, CancellationToken.None);
        await escopo.ServiceProvider.GetRequiredService<IUnitOfWorkDaOrquestracao>().SalvarAlteracoesAsync();
    }

    private static Task<DecisaoDeAcaoDto> AprovarAsync(ServiceProvider provider, Guid id) =>
        Gateway(provider, g => g.AprovarPorAutorizacaoPreviaAsync(id));

    private static async Task<DesfechoDaDecisaoDeAcao[]> AprovarJuntosAsync(ServiceProvider provider, IEnumerable<Guid> ids) =>
        await Task.WhenAll(ids.Select(id => Task.Run(async () => (await AprovarAsync(provider, id)).Desfecho)));

    private static async Task<T> Gateway<T>(ServiceProvider provider, Func<IAprovacoesDeAcaoAppService, Task<T>> acao)
    {
        await using var escopo = provider.CreateAsyncScope();
        return await acao(escopo.ServiceProvider.GetRequiredService<IAprovacoesDeAcaoAppService>());
    }

    private static async Task<T> Autorizacoes<T>(ServiceProvider provider, Func<IAutorizacoesPreviasAppService, Task<T>> acao)
    {
        await using var escopo = provider.CreateAsyncScope();
        return await acao(escopo.ServiceProvider.GetRequiredService<IAutorizacoesPreviasAppService>());
    }

    // Uma proposta nova copiada da autorização, com a coluna alterada, o mesmo valor no conteúdo e o hash recalculado: só o CHECK a recusa.
    private static string Copia(Guid autorizacao, string alteracao, string chave, string valorNoConteudo) => $$"""
        CREATE TEMP TABLE IF NOT EXISTS copia ON COMMIT DROP AS SELECT * FROM orquestracao.autorizacoes_previas WITH NO DATA;
        INSERT INTO copia SELECT * FROM orquestracao.autorizacoes_previas WHERE id = '{{autorizacao}}';
        UPDATE copia SET id = gen_random_uuid(), estado = 0, confirmada_em = NULL, encerrada_em = NULL, motivo = NULL;
        UPDATE copia SET {{alteracao}};
        UPDATE copia SET conteudo = jsonb_set(conteudo::jsonb, '{{{chave}}}', {{valorNoConteudo}})::text;
        UPDATE copia SET hash = encode(sha256(convert_to(conteudo, 'UTF8')), 'hex');
        INSERT INTO orquestracao.autorizacoes_previas SELECT * FROM copia;
        """;

    private static string Aprovar(Guid pedido, Guid autorizacao) => $"""
        UPDATE orquestracao.aprovacoes_de_acao SET estado = 1, canal_do_decisor = canal_do_dono, id_do_decisor = id_do_dono,
            decidida_em = criada_em + interval '1 minute', id_autorizacao_previa = '{autorizacao}'
        WHERE id = '{pedido}'
        """;
}
