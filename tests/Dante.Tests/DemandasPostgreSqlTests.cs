using Dante.Application;
using Dante.Application.Agentes;
using Dante.Application.Comum;
using Dante.Application.Demandas;
using Dante.Application.Execucoes;
using Dante.Application.Grupos;
using Dante.Domain.Demandas;
using Dante.Domain.Execucoes;
using Dante.Infrastructure;
using Dante.Infrastructure.Data.Orquestracao;
using Dante.Infrastructure.Modulos.Demandas;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Npgsql;

namespace Dante.Tests;

// #399 (AD-103): projetos operacionais e demandas contra PostgreSQL real e descartável (DANTE_TEST_POSTGRES), no schema da
// orquestração. As regras do domínio são repetidas pelos triggers da migration; sem a variável, os testes são pulados.
[Collection("AdministracaoConsole")]
public sealed class DemandasPostgreSqlTests
{
    private static readonly ProprietarioDaExecucao Dono = DemandasEmMemoria.Dono;
    private static readonly ProprietarioDaExecucao OutroDono = DemandasEmMemoria.OutroDono;

    [PostgreSqlFact]
    public async Task ProjetoSemRepositorioPersisteEDemandaVoltaIgualDepoisDeRecarregar()
    {
        await using var banco = await CadastroAsync();
        await using var provider = Provider(banco.ConnectionString);
        DemandaDto criada;
        await using (var escopo = provider.CreateAsyncScope())
        {
            await PrepararAsync(escopo);
            criada = (await Demandas(escopo).CriarAsync(Dono, Demanda("a") with
            {
                Prazo = new DateTimeOffset(2030, 1, 15, 12, 0, 0, TimeSpan.Zero), ReferenciaDaOrigem = "conversa 19/12"
            })).Demanda;
            await Demandas(escopo).CriarAsync(Dono, Demanda("b") with { Dependencias = [criada.Codigo] });
        }
        await using (var escopo = provider.CreateAsyncScope())
        {
            var projeto = (await Projetos(escopo).ObterAsync(Dono, "site"))!;
            Assert.Empty(projeto.AliasesDeRepositorio);
            Assert.Equal(["eng"], projeto.Grupos);
            Assert.Equal(["codex-dev"], projeto.Agentes);
            var lida = (await Demandas(escopo).ObterAsync(Dono, criada.Codigo))!;
            Assert.Equal((criada.HashDoObjetivoOriginal, "conversa 19/12", criada.Prazo),
                (lida.HashDoObjetivoOriginal, lida.ReferenciaDaOrigem, lida.Prazo));
            Assert.Equal(criada.CriteriosDeAceite, lida.CriteriosDeAceite);
            var dependente = (await Demandas(escopo).ObterAsync(Dono, "D2"))!;
            Assert.Equal([criada.Codigo], dependente.Dependencias);
            Assert.Null(await Demandas(escopo).ObterAsync(OutroDono, criada.Codigo));
        }
    }

    [PostgreSqlFact]
    public async Task PrazoComDeslocamentoGravaERelêOMesmoInstanteEmUtc()
    {
        await using var banco = await CadastroAsync();
        await using var provider = Provider(banco.ConnectionString);
        var prazo = new DateTimeOffset(2030, 1, 15, 9, 30, 0, TimeSpan.FromHours(-3));
        DemandaDto criada;
        await using (var escopo = provider.CreateAsyncScope())
        {
            await PrepararAsync(escopo);
            criada = (await Demandas(escopo).CriarAsync(Dono, Demanda("a") with { Prazo = prazo })).Demanda;
        }
        Assert.True(criada.Prazo!.Value.EqualsExact(prazo.ToUniversalTime()));
        await using (var escopo = provider.CreateAsyncScope())
        {
            var lida = (await Demandas(escopo).ObterAsync(Dono, criada.Codigo))!;
            Assert.Equal(prazo, lida.Prazo);
            Assert.Equal(TimeSpan.Zero, lida.Prazo!.Value.Offset);
        }
        Assert.Equal(1, await Escalar(banco,
            "SELECT count(*) FROM orquestracao.demandas WHERE prazo = timestamptz '2030-01-15 12:30:00+00'"));
    }

    // A corrida perdida é reproduzida sem depender do acaso: a conferência prévia da chave não vê a demanda já gravada, como
    // quando a outra gravação confirma entre a conferência e o SaveChanges. O escopo perdedor continua utilizável.
    [PostgreSqlFact]
    public async Task CorridaPerdidaDevolveAVencedoraENaoDeixaRestoParaAProximaGravacaoDoEscopo()
    {
        await using var banco = await CadastroAsync();
        await using var provider = Provider(banco.ConnectionString, corridaPerdida: true);
        DemandaDto vencedora;
        await using (var escopo = provider.CreateAsyncScope())
        {
            await PrepararAsync(escopo);
            vencedora = (await Demandas(escopo).CriarAsync(Dono, Demanda("mesma"))).Demanda;
        }
        await using (var escopo = provider.CreateAsyncScope())
        {
            var repetida = await Demandas(escopo).CriarAsync(Dono, Demanda("mesma") with { Dependencias = [vencedora.Codigo] });
            Assert.False(repetida.Criada);
            Assert.Equal(vencedora.Id, repetida.Demanda.Id);
            Assert.Empty(repetida.Demanda.Dependencias);
            // Sem descarte, esta gravação tentaria de novo a perdedora e a aresta dela.
            var seguinte = await Demandas(escopo).CriarAsync(Dono, Demanda("outra"));
            Assert.True(seguinte.Criada);
            await Demandas(escopo).CancelarAsync(Dono, seguinte.Demanda.Codigo, null);
            await Projetos(escopo).CriarAsync(Dono, Projeto("blog"));
        }
        Assert.Equal(2, await Escalar(banco, "SELECT count(*) FROM orquestracao.demandas"));
        Assert.Equal(0, await Escalar(banco, "SELECT count(*) FROM orquestracao.dependencias_de_demanda"));
        Assert.Equal(1, await Escalar(banco,
            "SELECT count(*) FROM orquestracao.demandas WHERE chave_de_deduplicacao = 'mesma'"));
        Assert.Equal(2, await Escalar(banco, "SELECT count(*) FROM orquestracao.projetos_operacionais"));
    }

    [PostgreSqlFact]
    public async Task AlterarColecaoDoDtoNaoMudaAEntidadeNemAProximaGravacao()
    {
        await using var banco = await CadastroAsync();
        await using var provider = Provider(banco.ConnectionString);
        await using (var escopo = provider.CreateAsyncScope())
        {
            await PrepararAsync(escopo);
            var projeto = (await Projetos(escopo).ObterAsync(Dono, "site"))!;
            var demanda = (await Demandas(escopo).CriarAsync(Dono, Demanda("a"))).Demanda;
            foreach (var colecao in new[] { projeto.Agentes, projeto.Grupos, projeto.AliasesDeRepositorio,
                         demanda.CriteriosDeAceite, demanda.Dependencias })
            {
                Assert.IsNotType<string[]>(colecao);
                if (colecao.Count > 0)
                    Assert.Throws<NotSupportedException>(() => ((IList<string>)colecao)[0] = "intruso");
            }
            await Demandas(escopo).CriarAsync(Dono, Demanda("b"));
        }
        Assert.Equal(1, await Escalar(banco,
            "SELECT count(*) FROM orquestracao.projetos_operacionais WHERE agentes = '{codex-dev}' AND grupos = '{eng}'"));
        Assert.Equal(2, await Escalar(banco,
            "SELECT count(*) FROM orquestracao.demandas WHERE criterios_de_aceite = '{\"Formulário envia e-mail.\"}'"));
    }

    // Dois escopos vivos sobre o mesmo banco: o que A já carregou não pode mascarar o que B gravou depois. Obter e listar
    // devolvem a linha atual, os filtros batem com o DTO e a próxima alteração em A parte do estado atual.
    [PostgreSqlFact]
    public async Task ObterEListarRefletemAlteracoesDeOutroEscopoERespeitamOsFiltros()
    {
        await using var banco = await CadastroAsync();
        await using var provider = Provider(banco.ConnectionString);
        await using var a = provider.CreateAsyncScope();
        await using var b = provider.CreateAsyncScope();
        await PrepararAsync(a);
        await Projetos(a).CriarAsync(Dono, Projeto("blog"));
        var d1 = (await Demandas(a).CriarAsync(Dono, Demanda("a"))).Demanda;
        Assert.Equal(EstadoDaDemanda.Pronta, (await Demandas(a).ObterAsync(Dono, d1.Codigo))!.Estado);
        Assert.Contains(await Demandas(a).ListarAsync(Dono, estado: EstadoDaDemanda.Pronta), x => x.Id == d1.Id);
        Assert.Equal(EstadoDoProjetoOperacional.Ativo, (await Projetos(a).ObterAsync(Dono, "blog"))!.Estado);
        Assert.Contains(await Projetos(a).ListarAsync(Dono), x => x.Chave == "blog");

        await Demandas(b).CancelarAsync(Dono, d1.Codigo, "mudou de ideia");
        await Projetos(b).ArquivarAsync(Dono, "blog");

        var lida = (await Demandas(a).ObterAsync(Dono, d1.Codigo))!;
        Assert.Equal((EstadoDaDemanda.Cancelada, "mudou de ideia"), (lida.Estado, lida.Motivo));
        var canceladas = await Demandas(a).ListarAsync(Dono, estado: EstadoDaDemanda.Cancelada);
        Assert.All(canceladas, x => Assert.Equal(EstadoDaDemanda.Cancelada, x.Estado));
        Assert.Contains(canceladas, x => x.Id == d1.Id);
        Assert.DoesNotContain(await Demandas(a).ListarAsync(Dono, estado: EstadoDaDemanda.Pronta), x => x.Id == d1.Id);
        Assert.All(await Demandas(a).ListarAsync(Dono, "site"), x => Assert.Equal(EstadoDaDemanda.Cancelada, x.Estado));
        // A alteração seguinte em A parte da linha atual: o domínio recusa, sem tentar gravar sobre a versão antiga.
        Assert.Contains("Cancelada", (await Assert.ThrowsAsync<Dante.Domain.Execucoes.TransicaoInvalidaException>(() =>
            Demandas(a).MarcarProntaAsync(Dono, d1.Codigo))).Message);

        Assert.Equal(EstadoDoProjetoOperacional.Arquivado, (await Projetos(a).ObterAsync(Dono, "blog"))!.Estado);
        Assert.DoesNotContain(await Projetos(a).ListarAsync(Dono), x => x.Chave == "blog");
        Assert.Contains(await Projetos(a).ListarAsync(Dono, incluirArquivados: true),
            x => x.Chave == "blog" && x.Estado == EstadoDoProjetoOperacional.Arquivado);
        Assert.Contains("arquivado", (await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Demandas(a).CriarAsync(Dono, Demanda("b", "blog")))).Message);
        Assert.Equal(0, await Escalar(banco,
            "SELECT count(*) FROM orquestracao.demandas d JOIN orquestracao.projetos_operacionais p ON p.id = d.id_projeto " +
            "WHERE p.chave = 'blog'"));
    }

    // A já leu o grupo e o agente (ativos) ao criar o primeiro projeto; B os arquiva; A tenta outro projeto com eles. A
    // leitura antiga do escopo não pode deixar passar: a gravação é recusada e o projeto não fica no banco.
    [PostgreSqlFact]
    public async Task ParticipanteArquivadoEmOutroEscopoNaoEntraEmProjetoNovo()
    {
        await using var banco = await CadastroAsync();
        await using var provider = Provider(banco.ConnectionString);
        await using var a = provider.CreateAsyncScope();
        await using var b = provider.CreateAsyncScope();
        await PrepararAsync(a);
        await Projetos(a).CriarAsync(Dono, new NovoProjetoOperacionalDto("blog", "Blog") { Agentes = ["codex-rev"] });

        var grupos = b.ServiceProvider.GetRequiredService<ICadastroDeGruposAppService>();
        await grupos.DesativarAsync("eng");
        await grupos.ArquivarAsync("eng");
        var agentes = b.ServiceProvider.GetRequiredService<ICadastroDeAgentesAppService>();
        await agentes.DesativarAsync("codex-rev");
        await agentes.ArquivarAsync("codex-rev");

        Assert.Contains("grupo eng está arquivado", await MotivoAsync(() =>
            Projetos(a).CriarAsync(Dono, new NovoProjetoOperacionalDto("loja", "Loja") { Grupos = ["eng"] })));
        Assert.Contains("agente codex-rev está arquivado", await MotivoAsync(() =>
            Projetos(a).CriarAsync(Dono, new NovoProjetoOperacionalDto("app", "App") { Agentes = ["codex-rev"] })));
        Assert.Equal(0, await Escalar(banco,
            "SELECT count(*) FROM orquestracao.projetos_operacionais WHERE chave IN ('loja', 'app')"));
        // O escopo continua utilizável: um projeto com participante vigente é gravado.
        await Projetos(a).CriarAsync(Dono, new NovoProjetoOperacionalDto("docs", "Docs") { Agentes = ["codex-dev"] });
        Assert.Equal(3, await Escalar(banco, "SELECT count(*) FROM orquestracao.projetos_operacionais"));
    }

    // A recusa pode vir da conferência da aplicação ou, se ela leu uma versão antiga, do trigger na gravação; nos dois casos
    // o chamador recebe a recusa de estado pública do contrato (InvalidOperationException), nunca a exceção do provedor.
    private static async Task<string> MotivoAsync(Func<Task> gravar)
    {
        var erro = await Assert.ThrowsAsync<InvalidOperationException>(gravar);
        Assert.Null(erro.InnerException);
        return erro.Message;
    }

    // A gravação que só o trigger recusa (a aplicação foi contornada) chega ao chamador como InvalidOperationException com o
    // motivo do banco, sem SQL nem exceção do provedor, e o escopo continua utilizável depois de descartar a recusada.
    [PostgreSqlFact]
    public async Task RecusaDoTriggerNaGravacaoViraRecusaDeEstadoPublica()
    {
        await using var banco = await CadastroAsync();
        await using var provider = Provider(banco.ConnectionString);
        await using var escopo = provider.CreateAsyncScope();
        await PrepararAsync(escopo);
        var grupos = escopo.ServiceProvider.GetRequiredService<ICadastroDeGruposAppService>();
        await grupos.CriarAsync(new NovoGrupoDto("velho", CadastroDeGruposAppServiceTests.Configuracao(), 1));
        await grupos.DesativarAsync("velho");
        await grupos.ArquivarAsync("velho");
        var agentes = escopo.ServiceProvider.GetRequiredService<ICadastroDeAgentesAppService>();
        await agentes.DesativarAsync("codex-rev");
        await agentes.ArquivarAsync("codex-rev");
        var repositorio = escopo.ServiceProvider.GetRequiredService<IProjetoOperacionalRepository>();
        var unidade = escopo.ServiceProvider.GetRequiredService<IUnitOfWorkDaOrquestracao>();
        foreach (var (projeto, motivo) in new[]
                 {
                     (new ProjetoOperacional("loja", "Loja", "telegram", 42, [], ["velho"], [], null, null, DateTimeOffset.UtcNow),
                         "O grupo velho está arquivado."),
                     (new ProjetoOperacional("app", "App", "telegram", 42, [], [], ["codex-rev"], null, null, DateTimeOffset.UtcNow),
                         "O agente codex-rev está arquivado.")
                 })
        {
            await repositorio.AdicionarAsync(projeto);
            var erro = await Assert.ThrowsAsync<InvalidOperationException>(() => unidade.SalvarAlteracoesAsync());
            Assert.Equal(motivo, erro.Message);
            Assert.Null(erro.InnerException);
            repositorio.Descartar(projeto);
        }
        Assert.Equal(0, await Escalar(banco,
            "SELECT count(*) FROM orquestracao.projetos_operacionais WHERE chave IN ('loja', 'app')"));
        await Projetos(escopo).CriarAsync(Dono, new NovoProjetoOperacionalDto("docs", "Docs") { Agentes = ["codex-dev"] });
    }

    // Grupo ou agente destinatário de demanda em aberto não sai do projeto (removido ou substituído): a demanda ficaria sem
    // destinatário participante e não poderia mais ser iniciada. Sem demanda em aberto destinada a ele, a remoção passa.
    [PostgreSqlFact]
    public async Task BancoRecusaRemoverParticipanteDestinatarioDeDemandaEmAberto()
    {
        await using var banco = await CadastroAsync();
        await using var provider = Provider(banco.ConnectionString);
        await using (var escopo = provider.CreateAsyncScope())
        {
            await PrepararAsync(escopo);
            // D1 Pronta para o grupo eng; D2 em rascunho para o agente codex-dev.
            await Demandas(escopo).CriarAsync(Dono, Demanda("a"));
            await Demandas(escopo).CriarAsync(Dono, Demanda("b") with
            {
                TipoDeDestinatario = TipoDeDestinatario.Agente, Destinatario = "codex-dev", Pronta = false
            });
        }
        const string Site = " WHERE chave = 'site'";
        foreach (var (sql, trecho) in new[]
                 {
                     ("UPDATE orquestracao.projetos_operacionais SET grupos = '{}'" + Site, "participante eng"),
                     ("UPDATE orquestracao.projetos_operacionais SET grupos = '{}', agentes = '{codex-dev,codex-rev}'" + Site,
                         "participante eng"),
                     ("UPDATE orquestracao.projetos_operacionais SET agentes = '{}'" + Site, "participante codex-dev"),
                     ("UPDATE orquestracao.projetos_operacionais SET agentes = '{codex-rev}'" + Site, "participante codex-dev")
                 })
        {
            var erro = await Assert.ThrowsAsync<PostgresException>(() => Executar(banco, sql));
            Assert.Equal(PostgresErrorCodes.RestrictViolation, erro.SqlState);
            Assert.Contains(trecho, erro.MessageText);
        }
        Assert.Equal(1, await Escalar(banco,
            "SELECT count(*) FROM orquestracao.projetos_operacionais WHERE grupos = '{eng}' AND agentes = '{codex-dev}'"));
        // D1 continua podendo ser iniciada.
        await Executar(banco, "UPDATE orquestracao.demandas SET estado = 2 WHERE numero = 1");

        // Incluir outro participante não esbarra nas demandas abertas.
        await Executar(banco, "UPDATE orquestracao.projetos_operacionais SET agentes = '{codex-dev,codex-rev}'" + Site);
        // Agente sem demanda aberta destinada a ele sai.
        await Executar(banco, "UPDATE orquestracao.projetos_operacionais SET agentes = '{codex-dev}'" + Site);
        // Encerradas não prendem: com D2 cancelada, codex-dev sai; com D1 concluída, eng sai.
        await Executar(banco, "UPDATE orquestracao.demandas SET estado = 5 WHERE numero = 2");
        await Executar(banco, "UPDATE orquestracao.projetos_operacionais SET agentes = '{}'" + Site);
        await Executar(banco, "UPDATE orquestracao.demandas SET estado = 4 WHERE numero = 1");
        await Executar(banco, "UPDATE orquestracao.projetos_operacionais SET grupos = '{}', agentes = '{codex-dev}'" + Site);
        Assert.Equal(1, await Escalar(banco,
            "SELECT count(*) FROM orquestracao.projetos_operacionais WHERE grupos = '{}' AND agentes = '{codex-dev}'"));
    }

    // O banco confere os participantes na gravação, independentemente da aplicação: na criação e ao incluir participante.
    [PostgreSqlFact]
    public async Task BancoRecusaParticipanteArquivadoOuInexistenteNoProjeto()
    {
        await using var banco = await CadastroAsync();
        await using var provider = Provider(banco.ConnectionString);
        await using (var escopo = provider.CreateAsyncScope())
        {
            await PrepararAsync(escopo);
            var grupos = escopo.ServiceProvider.GetRequiredService<ICadastroDeGruposAppService>();
            await grupos.CriarAsync(new NovoGrupoDto("velho", CadastroDeGruposAppServiceTests.Configuracao(), 1));
            await grupos.DesativarAsync("velho");
            await grupos.ArquivarAsync("velho");
            var agentes = escopo.ServiceProvider.GetRequiredService<ICadastroDeAgentesAppService>();
            await agentes.DesativarAsync("codex-rev");
            await agentes.ArquivarAsync("codex-rev");
        }
        static string Insert(string chave, string grupos, string agentes) =>
            "INSERT INTO orquestracao.projetos_operacionais (id, chave, nome, estado, canal_do_dono, id_do_dono, " +
            "aliases_de_repositorio, grupos, agentes, criado_em, atualizado_em) VALUES (gen_random_uuid(), " +
            $"'{chave}', 'x', 0, 'telegram', 1, '{{}}', '{grupos}', '{agentes}', now(), now())";
        foreach (var (sql, trecho) in new[]
                 {
                     (Insert("p1", "{velho}", "{}"), "grupo velho está arquivado"),
                     (Insert("p2", "{}", "{codex-rev}"), "agente codex-rev está arquivado"),
                     (Insert("p3", "{fantasma}", "{}"), "grupo fantasma não existe"),
                     (Insert("p4", "{}", "{fantasma}"), "agente fantasma não existe"),
                     ("UPDATE orquestracao.projetos_operacionais SET grupos = '{eng,velho}' WHERE chave = 'site'",
                         "grupo velho está arquivado"),
                     ("UPDATE orquestracao.projetos_operacionais SET agentes = '{codex-dev,codex-rev}' WHERE chave = 'site'",
                         "agente codex-rev está arquivado")
                 })
        {
            var erro = await Assert.ThrowsAsync<PostgresException>(() => Executar(banco, sql));
            Assert.Equal(PostgresErrorCodes.RestrictViolation, erro.SqlState);
            Assert.Contains(trecho, erro.MessageText);
        }
        Assert.Equal(1, await Escalar(banco, "SELECT count(*) FROM orquestracao.projetos_operacionais"));
        // Tirar um participante não depende do estado dos que ficam; incluir um vigente passa.
        await Executar(banco, "UPDATE orquestracao.projetos_operacionais SET agentes = '{}' WHERE chave = 'site'");
        await Executar(banco, "UPDATE orquestracao.projetos_operacionais SET agentes = '{codex-dev}' WHERE chave = 'site'");
    }

    [PostgreSqlFact]
    public async Task GravacoesConcorrentesDaMesmaChaveDeixamUmaLinhaEDevolvemAMesmaDemanda()
    {
        await using var banco = await CadastroAsync();
        await using var provider = Provider(banco.ConnectionString);
        await using (var escopo = provider.CreateAsyncScope()) await PrepararAsync(escopo);
        var resultados = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(async () =>
        {
            await using var escopo = provider.CreateAsyncScope();
            return await Demandas(escopo).CriarAsync(Dono, Demanda("mesma"));
        })));
        Assert.Equal(1, await Escalar(banco, "SELECT count(*) FROM orquestracao.demandas"));
        Assert.Single(resultados, resultado => resultado.Criada);
        Assert.Single(resultados.Select(resultado => resultado.Demanda.Id).Distinct());
    }

    [PostgreSqlFact]
    public async Task BancoRecusaTransicaoIlegalRemocaoETrocaDeIdentidade()
    {
        await using var banco = await CadastroAsync();
        await using var provider = Provider(banco.ConnectionString);
        await using (var escopo = provider.CreateAsyncScope())
        {
            await PrepararAsync(escopo);
            await Demandas(escopo).CriarAsync(Dono, Demanda("a"));
            await Demandas(escopo).CriarAsync(Dono, Demanda("b") with { Pronta = false });
        }
        foreach (var sql in new[]
                 {
                     // Pronta → Concluida e Rascunho → EmExecucao pulam estados.
                     "UPDATE orquestracao.demandas SET estado = 4 WHERE numero = 1",
                     "UPDATE orquestracao.demandas SET estado = 2 WHERE numero = 2",
                     "UPDATE orquestracao.demandas SET numero = 99 WHERE numero = 1",
                     "UPDATE orquestracao.demandas SET id_do_dono = 7 WHERE numero = 1",
                     // Conteúdo fora de rascunho.
                     "UPDATE orquestracao.demandas SET titulo = 'outro' WHERE numero = 1",
                     "DELETE FROM orquestracao.demandas",
                     "UPDATE orquestracao.projetos_operacionais SET chave = 'outra'",
                     "DELETE FROM orquestracao.projetos_operacionais",
                     // Demanda que nasce já em execução.
                     """
                     INSERT INTO orquestracao.demandas (id, numero, id_projeto, canal_do_dono, id_do_dono, titulo, objetivo,
                         hash_do_objetivo_original, criterios_de_aceite, tipo_de_destinatario, destinatario, prioridade, origem,
                         chave_de_deduplicacao, estado, criada_em, atualizada_em)
                     SELECT gen_random_uuid(), 50, id, canal_do_dono, id_do_dono, 't', 'o', repeat('a', 64), '{c}', 1, 'eng', 0, 0,
                         'nova', 2, now(), now() FROM orquestracao.projetos_operacionais
                     """
                 })
            Assert.Equal(PostgresErrorCodes.RestrictViolation,
                (await Assert.ThrowsAsync<PostgresException>(() => Executar(banco, sql))).SqlState);
        // Transição legal passa: Pronta → EmExecucao sem dependências, e o conteúdo muda em rascunho.
        await Executar(banco, "UPDATE orquestracao.demandas SET estado = 2 WHERE numero = 1");
        await Executar(banco, "UPDATE orquestracao.demandas SET titulo = 'revisto' WHERE numero = 2");
        // Encerrada não muda mais.
        await Executar(banco, "UPDATE orquestracao.demandas SET estado = 4 WHERE numero = 1");
        Assert.Equal(PostgresErrorCodes.RestrictViolation, (await Assert.ThrowsAsync<PostgresException>(() =>
            Executar(banco, "UPDATE orquestracao.demandas SET estado = 5 WHERE numero = 1"))).SqlState);
    }

    [PostgreSqlFact]
    public async Task BancoRecusaDependenciaCiclicaDeOutroDonoEDeProjetoArquivado()
    {
        await using var banco = await CadastroAsync();
        await using var provider = Provider(banco.ConnectionString);
        await using (var escopo = provider.CreateAsyncScope())
        {
            await PrepararAsync(escopo);
            await Demandas(escopo).CriarAsync(Dono, Demanda("a"));
            await Demandas(escopo).CriarAsync(Dono, Demanda("b") with { Dependencias = ["D1"] });
            await Projetos(escopo).CriarAsync(OutroDono, Projeto("alheio"));
            await Demandas(escopo).CriarAsync(OutroDono, Demanda("x", "alheio"));
            await Projetos(escopo).CriarAsync(Dono, Projeto("antigo"));
            await Demandas(escopo).CriarAsync(Dono, Demanda("c", "antigo"));
            await Demandas(escopo).CriarAsync(Dono, Demanda("e", "antigo"));
        }
        // D5 termina concluída (a execução das demandas fica fora desta entrega): seu estado admite ser dependência, então só
        // o arquivamento do projeto pode recusá-la.
        await Executar(banco, "UPDATE orquestracao.demandas SET estado = 2 WHERE numero = 5");
        await Executar(banco, "UPDATE orquestracao.demandas SET estado = 4 WHERE numero = 5");
        await using (var escopo = provider.CreateAsyncScope())
        {
            await Demandas(escopo).CancelarAsync(Dono, "D4", null);
            await Projetos(escopo).ArquivarAsync(Dono, "antigo");
        }
        foreach (var (de, para, recusa) in new[]
                 {
                     (1, 2, "fecharia um ciclo"), (1, 1, "fecharia um ciclo"), (1, 3, "de outro dono"),
                     (2, 4, "estado das demandas"), (1, 5, "projeto operacional arquivado")
                 })
        {
            var erro = await Assert.ThrowsAsync<PostgresException>(() => Executar(banco, Aresta(de, para)));
            Assert.Equal(PostgresErrorCodes.RestrictViolation, erro.SqlState);
            Assert.Contains(recusa, erro.MessageText);
        }
        Assert.Equal(1, await Escalar(banco, "SELECT count(*) FROM orquestracao.dependencias_de_demanda"));
        // A aresta existente não muda nem sai.
        Assert.Equal(PostgresErrorCodes.RestrictViolation, (await Assert.ThrowsAsync<PostgresException>(() =>
            Executar(banco, "DELETE FROM orquestracao.dependencias_de_demanda"))).SqlState);
        // Projeto arquivado não recebe demanda, e a encerrada dele não muda.
        Assert.Equal(PostgresErrorCodes.RestrictViolation, (await Assert.ThrowsAsync<PostgresException>(() => Executar(banco,
            """
            INSERT INTO orquestracao.demandas (id, numero, id_projeto, canal_do_dono, id_do_dono, titulo, objetivo,
                hash_do_objetivo_original, criterios_de_aceite, tipo_de_destinatario, destinatario, prioridade, origem,
                chave_de_deduplicacao, estado, criada_em, atualizada_em)
            SELECT gen_random_uuid(), 50, id, canal_do_dono, id_do_dono, 't', 'o', repeat('a', 64), '{c}', 1, 'eng', 0, 0,
                'nova', 0, now(), now() FROM orquestracao.projetos_operacionais WHERE chave = 'antigo'
            """))).SqlState);
        Assert.Equal(PostgresErrorCodes.RestrictViolation, (await Assert.ThrowsAsync<PostgresException>(() => Executar(banco,
            "UPDATE orquestracao.demandas SET estado = 1 WHERE numero = 4"))).SqlState);
    }

    [PostgreSqlFact]
    public async Task BancoSoIniciaDemandaComTodasAsDependenciasConcluidas()
    {
        await using var banco = await CadastroAsync();
        await using var provider = Provider(banco.ConnectionString);
        await using (var escopo = provider.CreateAsyncScope())
        {
            await PrepararAsync(escopo);
            await Demandas(escopo).CriarAsync(Dono, Demanda("a"));
            await Demandas(escopo).CriarAsync(Dono, Demanda("b") with { Dependencias = ["D1"] });
        }
        // D1 ainda pronta: D2 não entra em execução.
        var erro = await Assert.ThrowsAsync<PostgresException>(() =>
            Executar(banco, "UPDATE orquestracao.demandas SET estado = 2 WHERE numero = 2"));
        Assert.Equal(PostgresErrorCodes.RestrictViolation, erro.SqlState);
        Assert.Contains("dependência não concluída", erro.MessageText);
        // D1 em execução ainda não basta; concluída, libera.
        await Executar(banco, "UPDATE orquestracao.demandas SET estado = 2 WHERE numero = 1");
        Assert.Contains("dependência não concluída", (await Assert.ThrowsAsync<PostgresException>(() =>
            Executar(banco, "UPDATE orquestracao.demandas SET estado = 2 WHERE numero = 2"))).MessageText);
        await Executar(banco, "UPDATE orquestracao.demandas SET estado = 4 WHERE numero = 1");
        await Executar(banco, "UPDATE orquestracao.demandas SET estado = 2 WHERE numero = 2");
        Assert.Equal(2, await Escalar(banco, "SELECT estado FROM orquestracao.demandas WHERE numero = 2"));
    }

    // Em REPEATABLE READ, duas transações com snapshot anterior ao primeiro commit gravariam A→B e B→A: a consulta do ciclo,
    // mesmo depois da trava, não vê o commit da outra. O banco recusa gravar fora de READ COMMITTED.
    [PostgreSqlFact]
    public async Task BancoRecusaGravacaoForaDeReadCommittedEArestasOpostasNaoFechamCiclo()
    {
        await using var banco = await CadastroAsync();
        await using var provider = Provider(banco.ConnectionString);
        await using (var escopo = provider.CreateAsyncScope())
        {
            await PrepararAsync(escopo);
            await Demandas(escopo).CriarAsync(Dono, Demanda("a"));
            await Demandas(escopo).CriarAsync(Dono, Demanda("b"));
        }
        await using var primeira = new NpgsqlConnection(banco.ConnectionString);
        await using var segunda = new NpgsqlConnection(banco.ConnectionString);
        await primeira.OpenAsync();
        await segunda.OpenAsync();
        await using var t1 = await primeira.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead);
        await using var t2 = await segunda.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead);
        // Os dois snapshots ficam fixos antes de qualquer aresta.
        Assert.Equal(0L, await EscalarEm(primeira, t1, "SELECT count(*) FROM orquestracao.dependencias_de_demanda"));
        Assert.Equal(0L, await EscalarEm(segunda, t2, "SELECT count(*) FROM orquestracao.dependencias_de_demanda"));
        foreach (var (conexao, transacao, de, para) in new[] { (primeira, t1, 1, 2), (segunda, t2, 2, 1) })
        {
            var erro = await Assert.ThrowsAsync<PostgresException>(() => ExecutarEm(conexao, transacao, Aresta(de, para)));
            Assert.Equal(PostgresErrorCodes.RestrictViolation, erro.SqlState);
            Assert.Contains("READ COMMITTED", erro.MessageText);
        }
        await t1.RollbackAsync();
        await t2.RollbackAsync();
        Assert.Equal(0, await Escalar(banco, "SELECT count(*) FROM orquestracao.dependencias_de_demanda"));
        // A mesma recusa vale para as outras conferências que leem outras linhas: iniciar e arquivar.
        foreach (var isolamento in new[] { System.Data.IsolationLevel.RepeatableRead, System.Data.IsolationLevel.Serializable })
        foreach (var sql in new[]
                 {
                     "UPDATE orquestracao.demandas SET estado = 2 WHERE numero = 1",
                     "UPDATE orquestracao.projetos_operacionais SET estado = 1",
                     Aresta(1, 2)
                 })
        {
            await using var transacao = await primeira.BeginTransactionAsync(isolamento);
            Assert.Contains("READ COMMITTED", (await Assert.ThrowsAsync<PostgresException>(() =>
                ExecutarEm(primeira, transacao, sql))).MessageText);
            await transacao.RollbackAsync();
        }
        // Em READ COMMITTED, as mesmas arestas opostas em transações abertas juntas deixam uma só.
        await using var r1 = await primeira.BeginTransactionAsync(System.Data.IsolationLevel.ReadCommitted);
        await using var r2 = await segunda.BeginTransactionAsync(System.Data.IsolationLevel.ReadCommitted);
        await ExecutarEm(primeira, r1, Aresta(1, 2));
        var bloqueada = ExecutarEm(segunda, r2, Aresta(2, 1));
        await Task.Delay(200);
        Assert.False(bloqueada.IsCompleted);
        await r1.CommitAsync();
        Assert.Contains("fecharia um ciclo", (await Assert.ThrowsAsync<PostgresException>(() => bloqueada)).MessageText);
        await r2.RollbackAsync();
        Assert.Equal(1, await Escalar(banco, "SELECT count(*) FROM orquestracao.dependencias_de_demanda"));
    }

    [PostgreSqlFact]
    public async Task ArestasConcorrentesOpostasNaoFechamCiclo()
    {
        await using var banco = await CadastroAsync();
        await using var provider = Provider(banco.ConnectionString);
        await using (var escopo = provider.CreateAsyncScope())
        {
            await PrepararAsync(escopo);
            await Demandas(escopo).CriarAsync(Dono, Demanda("a"));
            await Demandas(escopo).CriarAsync(Dono, Demanda("b"));
        }
        var tentativas = await Task.WhenAll(new[] { (1, 2), (2, 1) }.Select(par => Task.Run(async () =>
        {
            try { await Executar(banco, Aresta(par.Item1, par.Item2)); return true; }
            catch (PostgresException) { return false; }
        })));
        Assert.Single(tentativas, gravou => gravou);
        Assert.Equal(1, await Escalar(banco, "SELECT count(*) FROM orquestracao.dependencias_de_demanda"));
    }

    [PostgreSqlFact]
    public async Task ExecucaoSemDemandaContinuaValidaEComDemandaSoDoMesmoDono()
    {
        await using var banco = await CadastroAsync();
        await using var provider = Provider(banco.ConnectionString);
        Guid idDemanda;
        await using (var escopo = provider.CreateAsyncScope())
        {
            await PrepararAsync(escopo);
            idDemanda = (await Demandas(escopo).CriarAsync(Dono, Demanda("a"))).Demanda.Id;
        }
        Assert.Equal(1, await Escalar(banco, """
            SELECT count(*) FROM information_schema.columns
            WHERE table_schema = 'orquestracao' AND table_name = 'execucoes' AND column_name = 'id_demanda' AND is_nullable = 'YES'
            """));
        await GravarExecucaoAsync(provider, new Execucao(1, TipoDeExecucao.Avulsa, "telegram", 42, "{}", "sem demanda",
            DateTimeOffset.UtcNow));
        await GravarExecucaoAsync(provider, new Execucao(2, TipoDeExecucao.Avulsa, "telegram", 42, "{}", "com demanda",
            DateTimeOffset.UtcNow, idDemanda: idDemanda));
        var recusa = await Assert.ThrowsAnyAsync<Exception>(() => GravarExecucaoAsync(provider,
            new Execucao(3, TipoDeExecucao.Avulsa, "telegram", 7, "{}", "de outro dono", DateTimeOffset.UtcNow,
                idDemanda: idDemanda)));
        Assert.Equal(PostgresErrorCodes.RestrictViolation,
            Assert.IsType<PostgresException>(recusa.InnerException ?? recusa).SqlState);
        Assert.Equal(PostgresErrorCodes.RestrictViolation, (await Assert.ThrowsAsync<PostgresException>(() =>
            Executar(banco, "UPDATE orquestracao.execucoes SET id_demanda = NULL WHERE numero = 2"))).SqlState);
        Assert.Equal(1, await Escalar(banco, "SELECT count(*) FROM orquestracao.execucoes WHERE id_demanda IS NULL"));
    }

    private static async Task GravarExecucaoAsync(ServiceProvider provider, Execucao execucao)
    {
        await using var escopo = provider.CreateAsyncScope();
        await escopo.ServiceProvider.GetRequiredService<IExecucaoRepository>().AdicionarAsync(execucao);
        await escopo.ServiceProvider.GetRequiredService<IUnitOfWorkDaOrquestracao>().SalvarAlteracoesAsync();
    }

    private static string Aresta(int de, int para) => $"""
        INSERT INTO orquestracao.dependencias_de_demanda (id, id_demanda, id_depende_de, criada_em)
        SELECT gen_random_uuid(), a.id, b.id, now() FROM orquestracao.demandas a, orquestracao.demandas b
        WHERE a.numero = {de} AND b.numero = {para}
        """;

    private static NovoProjetoOperacionalDto Projeto(string chave = "site") =>
        new(chave, "Site da loja") { Grupos = ["eng"], Agentes = ["codex-dev"] };

    private static NovaDemandaDto Demanda(string chave, string projeto = "site") =>
        new(projeto, "Página de contato", "Criar a página de contato.", TipoDeDestinatario.Grupo, "eng",
            OrigemDaDemanda.Pessoa, chave)
        {
            CriteriosDeAceite = ["Formulário envia e-mail."],
            Pronta = true
        };

    private static async Task PrepararAsync(AsyncServiceScope escopo)
    {
        await CadastroDeGruposAppServiceTests.CriarAgentesAsync(
            escopo.ServiceProvider.GetRequiredService<ICadastroDeAgentesAppService>());
        await escopo.ServiceProvider.GetRequiredService<ICadastroDeGruposAppService>()
            .CriarAsync(new NovoGrupoDto("eng", CadastroDeGruposAppServiceTests.Configuracao(), 1));
        await Projetos(escopo).CriarAsync(Dono, Projeto());
    }

    private static IProjetosOperacionaisAppService Projetos(AsyncServiceScope escopo) =>
        escopo.ServiceProvider.GetRequiredService<IProjetosOperacionaisAppService>();

    private static IDemandasAppService Demandas(AsyncServiceScope escopo) =>
        escopo.ServiceProvider.GetRequiredService<IDemandasAppService>();

    private static ServiceProvider Provider(string connectionString, bool corridaPerdida = false)
    {
        var services = new ServiceCollection().AddLogging().AddApplication().AddInfrastructure(
            new ConfigurationBuilder().AddInMemoryCollection(
                new Dictionary<string, string?> { ["ConnectionStrings:Dante"] = connectionString }).Build());
        services.Replace(ServiceDescriptor.Singleton<IAgentModelCatalog>(new CatalogoDeModelosFixo()));
        if (corridaPerdida)
            services.Replace(ServiceDescriptor.Scoped<IDemandaRepository>(sp =>
                new ConferenciaQueNaoVeAChave(new DemandaRepository(sp.GetRequiredService<OrquestracaoDbContext>()))));
        return services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
    }

    private static async Task<Banco> CadastroAsync()
    {
        var banco = await Banco.CriarAsync(migrar: false);
        await using var contexto = new OrquestracaoDbContext(OrquestracaoDbContextFactory.Opcoes(banco.ConnectionString));
        await contexto.Database.MigrateAsync();
        return banco;
    }

    private static async Task Executar(Banco banco, string sql)
    {
        await using var conexao = new NpgsqlConnection(banco.ConnectionString);
        await conexao.OpenAsync();
        await using var comando = new NpgsqlCommand(sql, conexao);
        await comando.ExecuteNonQueryAsync();
    }

    private static async Task ExecutarEm(NpgsqlConnection conexao, NpgsqlTransaction transacao, string sql)
    {
        await using var comando = new NpgsqlCommand(sql, conexao, transacao);
        await comando.ExecuteNonQueryAsync();
    }

    private static async Task<long> EscalarEm(NpgsqlConnection conexao, NpgsqlTransaction transacao, string sql)
    {
        await using var comando = new NpgsqlCommand(sql, conexao, transacao);
        return Convert.ToInt64(await comando.ExecuteScalarAsync());
    }

    private static async Task<long> Escalar(Banco banco, string sql)
    {
        await using var conexao = new NpgsqlConnection(banco.ConnectionString);
        await conexao.OpenAsync();
        await using var comando = new NpgsqlCommand(sql, conexao);
        return Convert.ToInt64(await comando.ExecuteScalarAsync());
    }

    // A primeira conferência da chave em cada escopo não vê a demanda já gravada; a releitura depois do conflito vê.
    private sealed class ConferenciaQueNaoVeAChave(DemandaRepository real) : IDemandaRepository
    {
        private bool conferida;

        public async Task<Demanda?> ObterPorChaveDeDeduplicacaoAsync(Guid idProjeto, string chave,
            CancellationToken cancellationToken = default)
        {
            if (!conferida)
            {
                conferida = true;
                return null;
            }
            return await real.ObterPorChaveDeDeduplicacaoAsync(idProjeto, chave, cancellationToken);
        }

        public void Descartar(Demanda entidade) => real.Descartar(entidade);
        public Task<long> ReservarNumeroAsync(CancellationToken cancellationToken = default) =>
            real.ReservarNumeroAsync(cancellationToken);
        public Task<Demanda?> ObterPorNumeroAsync(long numero, CancellationToken cancellationToken = default) =>
            real.ObterPorNumeroAsync(numero, cancellationToken);
        public Task<IReadOnlyList<Demanda>> ListarDoDonoAsync(string canal, long idDoDono, Guid? idProjeto,
            EstadoDaDemanda? estado, CancellationToken cancellationToken = default) =>
            real.ListarDoDonoAsync(canal, idDoDono, idProjeto, estado, cancellationToken);
        public Task<IReadOnlyList<Demanda>> ListarPorIdsAsync(IReadOnlyCollection<Guid> ids,
            CancellationToken cancellationToken = default) => real.ListarPorIdsAsync(ids, cancellationToken);
        public Task<Demanda?> ObterPorIdAsync(Guid id, CancellationToken cancellationToken = default) =>
            real.ObterPorIdAsync(id, cancellationToken);
        public Task AdicionarAsync(Demanda entidade, CancellationToken cancellationToken = default) =>
            real.AdicionarAsync(entidade, cancellationToken);
        public void Atualizar(Demanda entidade) => real.Atualizar(entidade);
        public void Remover(Demanda entidade) => real.Remover(entidade);
    }
}
