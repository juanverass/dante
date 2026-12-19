using System.Text.Json;
using Dante.Application.Execucoes;
using Dante.Application.Grupos;
using Dante.Application.IntegracaoDeCodigo;
using Dante.Application.Supervisao;
using Dante.Domain.Execucoes;
using Dante.Worker.Execucoes;
using Dante.Worker.Supervisao;
using Microsoft.Extensions.DependencyInjection;
using static Dante.Infrastructure.Supervisao.IdentidadeDoSocketLocal;
using static Dante.Tests.FilaDuravelPostgreSqlTests;

namespace Dante.Tests;

public sealed partial class RoteiroPelaFilaEndToEndTests
{
    // #402 (AD-106): roteiro criado pelo Telegram, aguardando claim, com a chave gravada pela identidade do Telegram. A CLI
    // supervisionada do mesmo dono (UID ligado na configuração do host) pede o claim, aprova e libera o roteiro pela chave
    // do criador. Outro UID, ou o mesmo UID sem o vínculo, recebe exatamente o que receberia com um roteiro inexistente.
    [PostgreSqlFact]
    public async Task RoteiroDoTelegramELiberadoPelaCliDoMesmoDonoPelaChaveDoCriador()
    {
        if (!OperatingSystem.IsLinux()) return;
        await using var banco = await FilaAsync();
        await using var a = await Ambiente.CriarAsync(banco);
        await a.IniciarAsync();
        await a.GrupoAtivoAsync(rodadas: 0);

        var uid = UidAtual;
        var criador = new ProprietarioDaExecucao("telegram", 123);
        var identidades = new IdentidadesDoHost(new IdentidadesDoDono([new DonoConfigurado("principal",
            [new IdentidadeDeCanal("telegram", 123), new IdentidadeDeCanal("cli-local", uid)])]));
        var pelaCli = identidades.Resolver("cli-local", uid);
        var chave = ChaveDoRoteiroComClaim.De(criador, "@first", 385, Guid.NewGuid());
        await using var escopo = a.Provider.CreateAsyncScope();
        var s = escopo.ServiceProvider;
        var grupo = await s.GetRequiredService<ICadastroDeGruposAppService>().ResolverParaExecucaoAsync("eng");
        var contexto = new AgentContextResolver(s.GetRequiredService<IWorkspaceGeral>(), a.Registro)
            .ResolveContext(criador.IdDoUsuario, Dante.Domain.Agentes.AgentKind.Codex, "@first").Context!;
        var numero = await s.GetRequiredService<IExecucaoRepository>().ReservarNumeroAsync(0);
        var criado = (await s.GetRequiredService<IRoteirosAppService>().EnfileirarAsync(new(grupo, "Documentar a esteira.",
            contexto, numero, criador.Canal, criador.IdDoUsuario, chave, AguardarClaim: true))).Execucao;
        var ligada = new ComandosDaSupervisao(a.Escopos, null!, a.Jobs, a.Sinal, identidades);
        var semVinculo = new ComandosDaSupervisao(a.Escopos, null!, a.Jobs, a.Sinal);

        // Claim: a CLI ligada passa da conferência da chave (a do criador) e segue para os fatos do provedor, que este
        // ambiente não tem; sem o vínculo, ou com outro UID, o roteiro não existe para ela.
        string? motivoDoClaim;
        try
        {
            motivoDoClaim = (await Comando(ligada, uid, "claim", criado.Codigo, "@first", "385")).Erro;
        }
        catch (Exception falha) when (falha is not Xunit.Sdk.XunitException)
        {
            // Sem provedor neste ambiente, a recusa dos fatos vem como exceção, que o socket transforma em resposta.
            motivoDoClaim = falha.Message;
        }
        Assert.NotEqual("O roteiro não aguarda claim para esta Issue.", motivoDoClaim);
        Assert.NotEqual("Execução não encontrada para o repositório.", motivoDoClaim);
        Assert.Equal("O roteiro não aguarda claim para esta Issue.",
            (await Comando(ligada, uid, "claim", criado.Codigo, "@first", "386")).Erro);
        Assert.Equal("Execução não encontrada para o repositório.",
            (await Comando(semVinculo, uid, "claim", criado.Codigo, "@first", "385")).Erro);
        Assert.Equal("Execução não encontrada para o repositório.",
            (await Comando(ligada, uid + 1, "claim", criado.Codigo, "@first", "385")).Erro);

        // O pedido do claim vem da CLI ligada; o solicitante gravado é o dono da raiz (Telegram), como o banco exige.
        var acao = CatalogoDeAcoes.ReivindicarIssue;
        var capacidades = MutacoesDeCodigoAppService.Capacidades(acao);
        var parametros = JsonSerializer.Serialize(new Dictionary<string, string>
        {
            ["adicionar"] = "status:in-progress", ["base_branch"] = "main", ["base_sha"] = RepositorioGitDeTeste.Git(a.Primeiro, "rev-parse", "HEAD"),
            ["comentario"] = "claim", ["issue"] = "385", ["issue_id"] = "1", ["politica_hash"] = new('c', 64),
            ["politica_versao"] = "1", ["remover"] = "status:ready", ["repositorio_id"] = "1"
        });
        var gateway = s.GetRequiredService<IAprovacoesDeAcaoAppService>();
        var pedido = await gateway.SolicitarAsync(new(acao.Nome, criado.IdExecucao, null, "@first", capacidades, parametros, pelaCli));
        var id = pedido.Aprovacao.Id;

        Assert.Equal(3, (await Comando(semVinculo, uid, "aprovar", id.ToString(), pedido.Aprovacao.HashCurto)).Codigo);
        Assert.Equal(0, (await Comando(ligada, uid, "aprovar", id.ToString(), pedido.Aprovacao.HashCurto)).Codigo);
        await using (var depois = a.Provider.CreateAsyncScope())
        {
            var execucao = await depois.ServiceProvider.GetRequiredService<IAprovacoesDeAcaoAppService>().ExecutarAsync(id,
                new ExecucaoDaAcaoProtegida(acao,
                    (aprovacao, _) => Task.FromResult(PayloadDaAcao.Montar(acao, aprovacao.IdExecucao, null, "@first",
                        capacidades, SolicitanteDaAcao.Dono(criador.Canal, criador.IdDoUsuario), parametros)),
                    (_, _) => Task.FromResult<DesfechoDaAcaoProtegida>(new DesfechoDaAcaoProtegida.Executada("claim"))));
            Assert.Equal(ResultadoDaExecucaoDeAcao.Executada, execucao.Resultado);
        }

        // Liberação: outro UID e o mesmo UID sem vínculo são recusados e o trabalho continua aguardando.
        await a.PararProcessadorAsync();
        Assert.Equal("Execução não encontrada.", (await Comando(ligada, uid + 1, "iniciar", criado.Codigo, id.ToString())).Erro);
        Assert.Equal("Execução não encontrada.", (await Comando(semVinculo, uid, "iniciar", criado.Codigo, id.ToString())).Erro);
        Assert.Equal(DateTimeOffset.MaxValue, (await TrabalhoAsync(a.Provider, chave)).DisponivelEm);

        // A CLI ligada libera o trabalho gravado com a chave do Telegram; repetir não libera duas vezes.
        Assert.Equal(0, (await Comando(ligada, uid, "iniciar", criado.Codigo, id.ToString())).Codigo);
        Assert.Equal(0, (await Comando(ligada, uid, "iniciar", criado.Codigo, id.ToString())).Codigo);
        Assert.NotEqual(DateTimeOffset.MaxValue, (await TrabalhoAsync(a.Provider, chave)).DisponivelEm);

        await using var leitura = a.Provider.CreateAsyncScope();
        var lida = (await leitura.ServiceProvider.GetRequiredService<IAprovacaoDeAcaoRepository>().ObterPorIdAsync(id))!;
        Assert.Equal(("telegram", 123L), (lida.CanalDoDono, lida.IdDoDono));
        Assert.Equal(("telegram", 123L), (lida.CanalDoDecisor, lida.IdDoDecisor));
        var eventos = await leitura.ServiceProvider.GetRequiredService<IEventoDeOrquestracaoRepository>()
            .ListarDaExecucaoAsync(criado.IdExecucao);
        var liberacao = Assert.Single(eventos, e => e.Tipo == TipoDeEventoDeOrquestracao.RoteiroLiberadoAposClaim);
        Assert.Equal($"cli-local:{uid}", JsonDocument.Parse(liberacao.Dados!).RootElement.GetProperty("autor").GetString());
        var decisao = Assert.Single(eventos, e => e.Tipo == TipoDeEventoDeOrquestracao.SolicitacaoResolvida &&
            JsonDocument.Parse(e.Dados!).RootElement.TryGetProperty("aprovacao", out var aprovacao) &&
            aprovacao.ValueKind == JsonValueKind.String && aprovacao.GetString() == id.ToString("D"));
        Assert.Equal($"cli-local:{uid}", JsonDocument.Parse(decisao.Dados!).RootElement.GetProperty("autor").GetString());

        static Task<RespostaDaSupervisao> Comando(ComandosDaSupervisao comandos, uint uid, params string[] args) =>
            comandos.AtenderAsync(uid, new(ProtocoloDaSupervisao.Versao, args), CancellationToken.None);
    }
}
