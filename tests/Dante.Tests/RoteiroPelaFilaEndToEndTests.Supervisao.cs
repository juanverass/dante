using Dante.Application.Execucoes;
using Dante.Application.Grupos;
using Dante.Application.IntegracaoDeCodigo;
using Dante.Application.Supervisao;
using Dante.Cli.Supervisao;
using Dante.Domain.Execucoes;
using Dante.Worker.Execucoes;
using Dante.Worker.Supervisao;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using static Dante.Infrastructure.Supervisao.IdentidadeDoSocketLocal;
using static Dante.Tests.FilaDuravelPostgreSqlTests;

namespace Dante.Tests;

public sealed partial class RoteiroPelaFilaEndToEndTests
{
    [PostgreSqlFact]
    public async Task SupervisaoMantemRoteiroPendenteAteClaimExecutadoEReutilizaAprovacaoEAuditoria()
    {
        if (!OperatingSystem.IsLinux()) return;
        await using var banco = await FilaAsync();
        await using var a = await Ambiente.CriarAsync(banco);
        await a.IniciarAsync();
        await a.GrupoAtivoAsync(rodadas: 0);

        var uid = UidAtual;
        var dono = new ProprietarioDaExecucao("cli-local", uid);
        var idDoPedido = Guid.NewGuid();
        var chave = $"{dono.Autor}:@first:385:{idDoPedido:N}";
        using var prazo = new CancellationTokenSource(TimeSpan.FromSeconds(35));
        var token = prazo.Token;
        var pasta = Directory.CreateTempSubdirectory("dante-int-").FullName;
        try
        {
            await using var escopo = a.Provider.CreateAsyncScope();
            var s = escopo.ServiceProvider;
            var grupo = await s.GetRequiredService<ICadastroDeGruposAppService>().ResolverParaExecucaoAsync("eng", token);
            var resolver = new AgentContextResolver(s.GetRequiredService<IWorkspaceGeral>(), a.Registro);
            var contexto = resolver.ResolveContext(uid, Dante.Domain.Agentes.AgentKind.Codex, "@first").Context!;
            var numero = await s.GetRequiredService<IExecucaoRepository>().ReservarNumeroAsync(0, token);
            var criado = (await s.GetRequiredService<IRoteirosAppService>().EnfileirarAsync(
                new(grupo, "Documentar a esteira.", contexto, numero, dono.Canal, dono.IdDoUsuario, chave, AguardarClaim: true),
                token)).Execucao;
            var repetido = await s.GetRequiredService<IRoteirosAppService>().EnfileirarAsync(
                new(grupo, "Documentar a esteira.", contexto, numero, dono.Canal, dono.IdDoUsuario, chave, AguardarClaim: true),
                token);
            Assert.False(repetido.Execucao.Novo);
            Assert.Equal(criado.IdExecucao, repetido.Execucao.IdExecucao);
            Assert.Equal(DateTimeOffset.MaxValue, (await TrabalhoAsync(a.Provider, chave)).DisponivelEm);
            Assert.Null(await ReivindicarAsync(a.Provider, Processador()));
            Assert.Empty(a.Drivers.Created);

            var acao = CatalogoDeAcoes.ReivindicarIssue;
            var capacidades = MutacoesDeCodigoAppService.Capacidades(acao);
            var parametros = System.Text.Json.JsonSerializer.Serialize(new Dictionary<string, string>
            {
                ["adicionar"] = "status:in-progress", ["base_branch"] = "main", ["base_sha"] = RepositorioGitDeTeste.Git(a.Primeiro, "rev-parse", "HEAD"),
                ["comentario"] = "claim", ["issue"] = "385", ["issue_id"] = "1", ["politica_hash"] = new('c', 64),
                ["politica_versao"] = "1", ["remover"] = "status:ready", ["repositorio_id"] = "1"
            });
            var pedido = await s.GetRequiredService<IAprovacoesDeAcaoAppService>().SolicitarAsync(
                new(acao.Nome, criado.IdExecucao, null, "@first", capacidades, parametros, dono), token);
            var id = pedido.Aprovacao.Id;
            var comandos = new ComandosDaSupervisao(a.Escopos, null!, a.Jobs, a.Sinal);
            using (var socket = new SocketDaSupervisao(uid, pasta, () => true, comandos.AtenderAsync,
                       NullLogger<SocketDaSupervisao>.Instance))
            {
                await socket.StartAsync(token);
                Assert.Equal(3, (await Cli("aprovar", id.ToString(), "000000000000")).Codigo);
                Assert.Equal(0, (await Cli("aprovar", id.ToString(), pedido.Aprovacao.HashCurto)).Codigo);
                Assert.Equal(3, (await Cli("iniciar", criado.Codigo, id.ToString())).Codigo);
                // Repetir a preparação devolve o mesmo roteiro; o mesmo UUID com outra tarefa é recusado.
                var repeticao = await Cli("preparar", "@first", "eng", "385", idDoPedido.ToString(), new string('a', 12),
                    "Documentar a esteira.");
                Assert.Equal(criado.Codigo, repeticao.Dados!.Value.GetProperty("codigo").GetString());
                Assert.Equal(3, (await Cli("preparar", "@first", "eng", "385", idDoPedido.ToString(), new string('a', 12),
                    "Outra tarefa.")).Codigo);
                Assert.Null(await ReivindicarAsync(a.Provider, Processador()));
                await socket.StopAsync(token);
            }
            Assert.Empty(a.Drivers.Created);

            // O mesmo ledger é reaberto. A camada externa do claim é sintética; a aprovação, o CAS e a fila são reais.
            await using (var depois = a.Provider.CreateAsyncScope())
            {
                var gateway = depois.ServiceProvider.GetRequiredService<IAprovacoesDeAcaoAppService>();
                await gateway.RecuperarAposReinicioAsync(token);
                var execucao = await gateway.ExecutarAsync(id, new ExecucaoDaAcaoProtegida(acao,
                    (aprovacao, _) => Task.FromResult(PayloadDaAcao.Montar(acao, aprovacao.IdExecucao, null, "@first",
                        capacidades, SolicitanteDaAcao.Dono(dono.Canal, dono.IdDoUsuario), parametros)),
                    (_, _) => Task.FromResult<DesfechoDaAcaoProtegida>(new DesfechoDaAcaoProtegida.Executada("claim"))
                    ), token);
                Assert.Equal(ResultadoDaExecucaoDeAcao.Executada, execucao.Resultado);
            }
            using (var socket = new SocketDaSupervisao(uid, pasta, () => true, comandos.AtenderAsync,
                       NullLogger<SocketDaSupervisao>.Instance))
            {
                await socket.StartAsync(token);
                Assert.Equal(0, (await Cli("iniciar", criado.Codigo, id.ToString())).Codigo);
                Assert.Equal(0, (await Cli("iniciar", criado.Codigo, id.ToString())).Codigo);
                var implementador = await a.DriverAsync(c => c.StartsWith("turn:Tarefa do grupo eng"));
                File.WriteAllText(Path.Combine(implementador.StartOptions!.WorkingDirectory, "fluxo.md"), "Fluxo supervisionado\n");
                Concluir(implementador, "Documentação escrita.");

                var revisor = await a.DriverAsync(c => c.StartsWith("turn:Revisão da rodada 0"));
                await EntregarAsync(revisor, "aprovado", "documentação conferida", []);
                Concluir(revisor, "Revisão registrada.");
                var estado = await AguardarArtefatoAsync(criado.Codigo);
                var hash = estado.GetProperty("pedidoPendente").GetProperty("hashDoArtefato").GetString()!;
                Assert.Equal(0, (await Cli("artefato-aprovar", criado.Codigo, hash)).Codigo);
                var entrega = (await Cli("entrega", criado.Codigo)).Dados!.Value.GetProperty("aprovacao");
                var entregaId = entrega.GetProperty("id").GetGuid().ToString();
                Assert.Equal(0, (await Cli("aprovar", entregaId, entrega.GetProperty("hashCurto").GetString()!)).Codigo);
                Assert.Equal("Aprovada", (await Cli("entrega", criado.Codigo)).Dados!.Value
                    .GetProperty("aprovacao").GetProperty("estado").GetString());
                Assert.Equal(0, (await Cli("executar", entregaId)).Codigo);
                Assert.Equal(3, (await Cli("executar", entregaId)).Codigo);
                await socket.StopAsync(token);
            }

            var eventos = await s.GetRequiredService<IEventoDeOrquestracaoRepository>().ListarDaExecucaoAsync(criado.IdExecucao, token);
            // As sessões do roteiro ficam no ledger com o dono local, nunca como usuário do Telegram.
            Assert.Equal("cli-local", (await LinhaAsync(banco,
                "SELECT string_agg(DISTINCT canal, ',') FROM orquestracao.sessoes_de_agente"))[0]);
            Assert.Single(eventos, e => e.Tipo == TipoDeEventoDeOrquestracao.RoteiroLiberadoAposClaim);
        }
        finally
        {
            Directory.Delete(pasta, recursive: true);
        }

        Task<RespostaDaSupervisao> Cli(params string[] args) =>
            ClienteDaSupervisao.EnviarAsync(Path.Combine(pasta, Subdiretorio), uid, args, token);

        async Task<System.Text.Json.JsonElement> AguardarArtefatoAsync(string codigo)
        {
            while (true)
            {
                token.ThrowIfCancellationRequested();
                var resposta = await Cli("estado", codigo);
                if (resposta.Dados is { } dados && dados.GetProperty("pedidoPendente").ValueKind != System.Text.Json.JsonValueKind.Null)
                    return dados;
                await Task.Delay(30, token);
            }
        }
    }

    [PostgreSqlFact]
    public async Task SupervisaoCancelaRoteiroQueAindaAguardaOClaim()
    {
        if (!OperatingSystem.IsLinux()) return;
        await using var banco = await FilaAsync();
        await using var a = await Ambiente.CriarAsync(banco);
        await a.IniciarAsync();
        await a.GrupoAtivoAsync(rodadas: 0);
        var dono = new ProprietarioDaExecucao("cli-local", UidAtual);
        var chave = $"{dono.Autor}:@first:385:{Guid.NewGuid():N}";
        await using var escopo = a.Provider.CreateAsyncScope();
        var s = escopo.ServiceProvider;
        var grupo = await s.GetRequiredService<ICadastroDeGruposAppService>().ResolverParaExecucaoAsync("eng");
        var contexto = new AgentContextResolver(s.GetRequiredService<IWorkspaceGeral>(), a.Registro)
            .ResolveContext(UidAtual, Dante.Domain.Agentes.AgentKind.Codex, "@first").Context!;
        var numero = await s.GetRequiredService<IExecucaoRepository>().ReservarNumeroAsync(0);
        var criado = (await s.GetRequiredService<IRoteirosAppService>().EnfileirarAsync(new(grupo, "Documentar a esteira.",
            contexto, numero, dono.Canal, dono.IdDoUsuario, chave, AguardarClaim: true))).Execucao;
        var comandos = new ComandosDaSupervisao(a.Escopos, null!, a.Jobs, a.Sinal);

        // Outro UID não é o dono: não vê nem cancela o roteiro.
        Assert.Equal(3, (await Comando(UidAtual + 1, "estado", criado.Codigo)).Codigo);
        Assert.True((await Comando(UidAtual, "estado", criado.Codigo)).Dados!.Value.GetProperty("aguardandoClaim").GetBoolean());
        Assert.Equal(0, (await Comando(UidAtual, "cancelar", criado.Codigo)).Codigo);

        Assert.Equal(EstadoDoTrabalho.Descartado, (await TrabalhoAsync(a.Provider, chave)).Estado);
        Assert.Equal(3, (await Comando(UidAtual, "iniciar", criado.Codigo, Guid.NewGuid().ToString())).Codigo);
        Assert.Empty(a.Drivers.Created);

        Task<RespostaDaSupervisao> Comando(uint uid, params string[] args) =>
            comandos.AtenderAsync(uid, new(ProtocoloDaSupervisao.Versao, args), CancellationToken.None);
    }
}
