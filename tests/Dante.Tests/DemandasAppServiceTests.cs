using Dante.Application.Agentes;
using Dante.Application.Demandas;
using Dante.Application.Grupos;
using Dante.Domain.Demandas;
using Microsoft.Extensions.DependencyInjection;

namespace Dante.Tests;

// #399 (AD-103): casos de uso de projetos operacionais e demandas sobre portas em memória. Grupos e agentes são cadastrados
// de verdade (cadastro real sobre as portas em memória dos testes de grupos).
public sealed class DemandasAppServiceTests : IAsyncLifetime
{
    private readonly CadastroDeGruposEmMemoria grupos = new(new CadastroDeAgentesEmMemoria());
    private readonly DemandasEmMemoria.Loja loja = new();
    private ServiceProvider provider = null!;
    private IProjetosOperacionaisAppService projetos = null!;
    private IDemandasAppService demandas = null!;

    public async Task InitializeAsync()
    {
        provider = grupos.Provider();
        await CadastroDeGruposAppServiceTests.CriarAgentesAsync(provider.GetRequiredService<ICadastroDeAgentesAppService>());
        await provider.GetRequiredService<ICadastroDeGruposAppService>()
            .CriarAsync(new NovoGrupoDto("eng", CadastroDeGruposAppServiceTests.Configuracao(), 1));
        (projetos, demandas) = DemandasEmMemoria.Servicos(loja, grupos);
    }

    public async Task DisposeAsync() => await provider.DisposeAsync();

    private static NovoProjetoOperacionalDto Projeto(string chave = "site") =>
        new(chave, "Site da loja") { Grupos = ["eng"], Agentes = ["codex-dev"] };

    private static NovaDemandaDto Demanda(string chave = "pedido-1", string projeto = "site") =>
        new(projeto, "Página de contato", "Criar a página de contato.", TipoDeDestinatario.Grupo, "eng",
            OrigemDaDemanda.Conversa, chave)
        {
            CriteriosDeAceite = ["Formulário envia e-mail."],
            Pronta = true
        };

    [Fact]
    public async Task ProjetoSemRepositorioECriadoEAceitaDemanda()
    {
        var projeto = await projetos.CriarAsync(DemandasEmMemoria.Dono, Projeto());
        Assert.Empty(projeto.AliasesDeRepositorio);
        var criacao = await demandas.CriarAsync(DemandasEmMemoria.Dono, Demanda());
        Assert.True(criacao.Criada);
        Assert.Equal(("D1", "site", EstadoDaDemanda.Pronta), (criacao.Demanda.Codigo, criacao.Demanda.ChaveDoProjeto,
            criacao.Demanda.Estado));
        var lida = await demandas.ObterAsync(DemandasEmMemoria.Dono, "D1");
        Assert.Equal(criacao.Demanda.HashDoObjetivoOriginal, lida!.HashDoObjetivoOriginal);
    }

    [Fact]
    public async Task ProjetoRecusaChaveRepetidaParticipanteInexistenteECredencial()
    {
        await projetos.CriarAsync(DemandasEmMemoria.Dono, Projeto());
        Assert.Contains("Já existe", (await Assert.ThrowsAsync<InvalidOperationException>(() =>
            projetos.CriarAsync(DemandasEmMemoria.Dono, Projeto()))).Message);
        // Para outro dono, a chave só não está disponível: nada sobre o projeto alheio.
        Assert.Contains("não está disponível", (await Assert.ThrowsAsync<InvalidOperationException>(() =>
            projetos.CriarAsync(DemandasEmMemoria.OutroDono, Projeto()))).Message);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            projetos.CriarAsync(DemandasEmMemoria.Dono, Projeto("outro") with { Grupos = ["inexistente"] }));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            projetos.CriarAsync(DemandasEmMemoria.Dono, Projeto("outro") with { Agentes = ["fantasma"] }));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            projetos.CriarAsync(DemandasEmMemoria.Dono, new NovoProjetoOperacionalDto("vazio", "Sem ninguém")));
        await Assert.ThrowsAsync<ArgumentException>(() => projetos.CriarAsync(DemandasEmMemoria.Dono,
            Projeto("outro") with { Nome = "token=ghp_abcdefghijklmnopqrstuvwxyz0123" }));
        Assert.Single(loja.Projetos);
    }

    [Fact]
    public async Task ObjetivoQueParecaConterCredencialERecusadoSemGravar()
    {
        await projetos.CriarAsync(DemandasEmMemoria.Dono, Projeto());
        var erro = await Assert.ThrowsAsync<ArgumentException>(() => demandas.CriarAsync(DemandasEmMemoria.Dono,
            Demanda() with { Objetivo = "Use a chave sk-abcdefghijklmnopqrstuvwxyz para publicar." }));
        Assert.Contains("credencial", erro.Message);
        Assert.DoesNotContain("sk-", erro.Message);
        await Assert.ThrowsAsync<ArgumentException>(() => demandas.CriarAsync(DemandasEmMemoria.Dono,
            Demanda() with { CriteriosDeAceite = ["senha: hunter22"] }));
        Assert.Empty(loja.Demandas);
    }

    [Fact]
    public async Task MesmaChaveDeDeduplicacaoDevolveADemandaExistente()
    {
        await projetos.CriarAsync(DemandasEmMemoria.Dono, Projeto());
        var primeira = await demandas.CriarAsync(DemandasEmMemoria.Dono, Demanda());
        var repetida = await demandas.CriarAsync(DemandasEmMemoria.Dono, Demanda() with { Titulo = "Outro título" });
        Assert.False(repetida.Criada);
        Assert.Equal((primeira.Demanda.Id, "Página de contato"), (repetida.Demanda.Id, repetida.Demanda.Titulo));
        // Outra chave cria outra demanda; a mesma chave em outro projeto também.
        await projetos.CriarAsync(DemandasEmMemoria.Dono, Projeto("loja"));
        Assert.True((await demandas.CriarAsync(DemandasEmMemoria.Dono, Demanda("pedido-2"))).Criada);
        Assert.True((await demandas.CriarAsync(DemandasEmMemoria.Dono, Demanda(projeto: "loja"))).Criada);
        Assert.Equal(3, loja.Demandas.Count);
    }

    [Fact]
    public async Task GravacoesConcorrentesDaMesmaChaveDeixamUmaDemandaSo()
    {
        await projetos.CriarAsync(DemandasEmMemoria.Dono, Projeto());
        loja.SincronizarGravacoes(2);
        var (_, primeira) = DemandasEmMemoria.Servicos(loja, grupos);
        var (_, segunda) = DemandasEmMemoria.Servicos(loja, grupos);
        var resultados = await Task.WhenAll(
            Task.Run(() => primeira.CriarAsync(DemandasEmMemoria.Dono, Demanda())),
            Task.Run(() => segunda.CriarAsync(DemandasEmMemoria.Dono, Demanda())));
        Assert.Single(loja.Demandas);
        Assert.Equal([false, true], resultados.Select(resultado => resultado.Criada).Order());
        Assert.All(resultados, resultado => Assert.Equal(loja.Demandas[0].Id, resultado.Demanda.Id));
    }

    [Fact]
    public async Task ConsultasSaoFiltradasPeloDono()
    {
        await projetos.CriarAsync(DemandasEmMemoria.Dono, Projeto());
        await demandas.CriarAsync(DemandasEmMemoria.Dono, Demanda());
        Assert.Null(await projetos.ObterAsync(DemandasEmMemoria.OutroDono, "site"));
        Assert.Empty(await projetos.ListarAsync(DemandasEmMemoria.OutroDono));
        Assert.Null(await demandas.ObterAsync(DemandasEmMemoria.OutroDono, "D1"));
        Assert.Empty(await demandas.ListarAsync(DemandasEmMemoria.OutroDono));
        Assert.Empty(await demandas.ListarAsync(DemandasEmMemoria.OutroDono, "site"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => demandas.CancelarAsync(DemandasEmMemoria.OutroDono, "D1", null));
        // Criar no projeto alheio: tratado como inexistente.
        await Assert.ThrowsAsync<InvalidOperationException>(() => demandas.CriarAsync(DemandasEmMemoria.OutroDono, Demanda("x")));
        Assert.Single(await demandas.ListarAsync(DemandasEmMemoria.Dono, "site"));
        Assert.Single(await projetos.ListarAsync(DemandasEmMemoria.Dono));
        Assert.Equal(EstadoDaDemanda.Pronta, (await demandas.ObterAsync(DemandasEmMemoria.Dono, "D1"))!.Estado);
    }

    [Fact]
    public async Task ListaOrdenaPorPrioridadeENumeroEFiltraPorEstado()
    {
        await projetos.CriarAsync(DemandasEmMemoria.Dono, Projeto());
        await demandas.CriarAsync(DemandasEmMemoria.Dono, Demanda("a") with { Prioridade = PrioridadeDaDemanda.Baixa });
        await demandas.CriarAsync(DemandasEmMemoria.Dono, Demanda("b") with { Prioridade = PrioridadeDaDemanda.Critica });
        await demandas.CriarAsync(DemandasEmMemoria.Dono, Demanda("c") with { Pronta = false });
        Assert.Equal(["D2", "D3", "D1"], (await demandas.ListarAsync(DemandasEmMemoria.Dono)).Select(d => d.Codigo));
        Assert.Equal(["D3"], (await demandas.ListarAsync(DemandasEmMemoria.Dono, estado: EstadoDaDemanda.Rascunho))
            .Select(d => d.Codigo));
    }

    [Fact]
    public async Task TransicoesPeloCasoDeUsoERecusaDaIlegal()
    {
        await projetos.CriarAsync(DemandasEmMemoria.Dono, Projeto());
        await demandas.CriarAsync(DemandasEmMemoria.Dono, Demanda() with { Pronta = false });
        Assert.Equal(EstadoDaDemanda.Pronta, (await demandas.MarcarProntaAsync(DemandasEmMemoria.Dono, "D1")).Estado);
        Assert.Equal(EstadoDaDemanda.Rascunho, (await demandas.VoltarParaRascunhoAsync(DemandasEmMemoria.Dono, "D1")).Estado);
        await Assert.ThrowsAsync<Dante.Domain.Execucoes.TransicaoInvalidaException>(() =>
            demandas.VoltarParaRascunhoAsync(DemandasEmMemoria.Dono, "D1"));
        var cancelada = await demandas.CancelarAsync(DemandasEmMemoria.Dono, "d1", "Não precisa mais.");
        Assert.Equal((EstadoDaDemanda.Cancelada, "Não precisa mais."), (cancelada.Estado, cancelada.Motivo));
        await Assert.ThrowsAsync<Dante.Domain.Execucoes.TransicaoInvalidaException>(() =>
            demandas.MarcarProntaAsync(DemandasEmMemoria.Dono, "D1"));
    }

    [Fact]
    public async Task DependenciasPeloCasoDeUsoRecusamCicloOutroDonoEProjetoArquivado()
    {
        await projetos.CriarAsync(DemandasEmMemoria.Dono, Projeto());
        await demandas.CriarAsync(DemandasEmMemoria.Dono, Demanda("a"));
        var b = await demandas.CriarAsync(DemandasEmMemoria.Dono, Demanda("b") with { Dependencias = ["D1"] });
        Assert.Equal(["D1"], b.Demanda.Dependencias);
        await demandas.CriarAsync(DemandasEmMemoria.Dono, Demanda("c") with { Dependencias = ["D2"] });
        // D1 ← D2 ← D3: D1 depender de D3 fecharia o ciclo.
        Assert.Contains("ciclo", (await Assert.ThrowsAsync<InvalidOperationException>(() =>
            demandas.AdicionarDependenciaAsync(DemandasEmMemoria.Dono, "D1", "D3"))).Message);
        Assert.Equal(2, loja.Dependencias.Count);

        await projetos.CriarAsync(DemandasEmMemoria.OutroDono, Projeto("alheio"));
        var alheia = await demandas.CriarAsync(DemandasEmMemoria.OutroDono, Demanda("x", "alheio"));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            demandas.AdicionarDependenciaAsync(DemandasEmMemoria.Dono, "D1", alheia.Demanda.Codigo));
        await Assert.ThrowsAsync<InvalidOperationException>(() => demandas.CriarAsync(DemandasEmMemoria.Dono,
            Demanda("d") with { Dependencias = [alheia.Demanda.Codigo] }));

        // Projeto arquivado: só depois de encerradas as demandas dele, e então não serve de dependência.
        await projetos.CriarAsync(DemandasEmMemoria.Dono, Projeto("antigo"));
        var antiga = await demandas.CriarAsync(DemandasEmMemoria.Dono, Demanda("e", "antigo"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => projetos.ArquivarAsync(DemandasEmMemoria.Dono, "antigo"));
        await demandas.CancelarAsync(DemandasEmMemoria.Dono, antiga.Demanda.Codigo, null);
        Assert.Equal(EstadoDoProjetoOperacional.Arquivado,
            (await projetos.ArquivarAsync(DemandasEmMemoria.Dono, "antigo")).Estado);
        Assert.Contains("arquivado", (await Assert.ThrowsAsync<InvalidOperationException>(() =>
            demandas.CriarAsync(DemandasEmMemoria.Dono, Demanda("f", "antigo")))).Message);
        Assert.Equal(2, loja.Dependencias.Count);
    }

    [Fact]
    public async Task DependenciaDeProjetoArquivadoERecusadaPeloCasoDeUso()
    {
        await projetos.CriarAsync(DemandasEmMemoria.Dono, Projeto());
        await projetos.CriarAsync(DemandasEmMemoria.Dono, Projeto("antigo"));
        await demandas.CriarAsync(DemandasEmMemoria.Dono, Demanda("a"));
        var antiga = await demandas.CriarAsync(DemandasEmMemoria.Dono, Demanda("b", "antigo"));
        // Concluída pelo domínio (executar está fora do escopo do caso de uso).
        var gravada = loja.Demandas.Single(demanda => demanda.Id == antiga.Demanda.Id);
        gravada.Iniciar([], DateTimeOffset.UtcNow);
        gravada.Concluir(DateTimeOffset.UtcNow);
        await projetos.ArquivarAsync(DemandasEmMemoria.Dono, "antigo");
        Assert.Contains("arquivado", (await Assert.ThrowsAsync<InvalidOperationException>(() =>
            demandas.AdicionarDependenciaAsync(DemandasEmMemoria.Dono, "D1", antiga.Demanda.Codigo))).Message);
        Assert.Empty(loja.Dependencias);
    }

    [Fact]
    public async Task CorridaPerdidaNaoDeixaRestoParaAProximaGravacaoDoMesmoEscopo()
    {
        await projetos.CriarAsync(DemandasEmMemoria.Dono, Projeto());
        await demandas.CriarAsync(DemandasEmMemoria.Dono, Demanda("base"));
        loja.SincronizarGravacoes(2);
        var (_, primeira) = DemandasEmMemoria.Servicos(loja, grupos);
        var (_, segunda) = DemandasEmMemoria.Servicos(loja, grupos);
        var resultados = await Task.WhenAll(
            Task.Run(() => primeira.CriarAsync(DemandasEmMemoria.Dono, Demanda() with { Dependencias = ["D1"] })),
            Task.Run(() => segunda.CriarAsync(DemandasEmMemoria.Dono, Demanda() with { Dependencias = ["D1"] })));
        Assert.Equal([false, true], resultados.Select(resultado => resultado.Criada).Order());
        loja.Sincronizacao = null;
        // As duas sessões seguem gravando: a perdedora não tenta de novo a demanda nem a aresta recusadas.
        Assert.True((await primeira.CriarAsync(DemandasEmMemoria.Dono, Demanda("pedido-2"))).Criada);
        Assert.True((await segunda.CriarAsync(DemandasEmMemoria.Dono, Demanda("pedido-3"))).Criada);
        Assert.Equal(4, loja.Demandas.Count);
        Assert.Single(loja.Demandas, demanda => demanda.ChaveDeDeduplicacao == "pedido-1");
        Assert.Single(loja.Dependencias);
    }

    [Fact]
    public async Task ColecoesDosDtosSaoCopiasQueNaoAlteramAEntidade()
    {
        var projeto = await projetos.CriarAsync(DemandasEmMemoria.Dono, Projeto() with { AliasesDeRepositorio = ["@site"] });
        await demandas.CriarAsync(DemandasEmMemoria.Dono, Demanda("a"));
        var demanda = (await demandas.CriarAsync(DemandasEmMemoria.Dono, Demanda("b") with { Dependencias = ["D1"] })).Demanda;
        var listados = (await projetos.ListarAsync(DemandasEmMemoria.Dono)).Single();
        foreach (var colecao in new[] { projeto.Agentes, projeto.Grupos, projeto.AliasesDeRepositorio, listados.Agentes,
                     demanda.CriteriosDeAceite, demanda.Dependencias })
        {
            Assert.IsNotType<string[]>(colecao);
            Assert.Throws<NotSupportedException>(() => ((IList<string>)colecao)[0] = "intruso");
        }
        var gravado = loja.Projetos.Single();
        Assert.Equal(["codex-dev"], gravado.Agentes);
        Assert.Equal(["eng"], gravado.Grupos);
        Assert.Equal(["@site"], gravado.AliasesDeRepositorio);
        Assert.Equal(["Formulário envia e-mail."], loja.Demandas.Single(item => item.Id == demanda.Id).CriteriosDeAceite);
        // Duas leituras não compartilham coleção.
        Assert.NotSame((await projetos.ObterAsync(DemandasEmMemoria.Dono, "site"))!.Agentes, projeto.Agentes);
    }

    // O chamador troca um elemento das coleções do pedido enquanto o caso de uso espera a consulta do projeto: o que foi
    // conferido (sem credencial, participantes) é o que se grava. Nenhum texto não verificado chega ao ledger.
    [Fact]
    public async Task ColecoesDoPedidoTrocadasDuranteAEsperaNaoMudamOQueEGravado()
    {
        string[] aliases = ["@site"], nomesDeGrupos = ["eng"], handles = ["codex-dev"];
        loja.AoConsultarProjeto = () =>
        {
            aliases[0] = "@intruso";
            nomesDeGrupos[0] = "fantasma";
            handles[0] = "codex-rev";
        };
        await projetos.CriarAsync(DemandasEmMemoria.Dono,
            new NovoProjetoOperacionalDto("site", "Site") { AliasesDeRepositorio = aliases, Grupos = nomesDeGrupos, Agentes = handles });
        var projeto = loja.Projetos.Single();
        Assert.Equal(["@site"], projeto.AliasesDeRepositorio);
        Assert.Equal(["eng"], projeto.Grupos);
        Assert.Equal(["codex-dev"], projeto.Agentes);

        string[] criterios = ["Formulário envia e-mail."];
        string[] dependencias = ["D1"];
        loja.AoConsultarProjeto = null;
        await demandas.CriarAsync(DemandasEmMemoria.Dono, Demanda("a"));
        loja.AoConsultarProjeto = () =>
        {
            criterios[0] = "senha: hunter22";
            dependencias[0] = "D999";
        };
        var criada = (await demandas.CriarAsync(DemandasEmMemoria.Dono,
            Demanda("b") with { CriteriosDeAceite = criterios, Dependencias = dependencias })).Demanda;
        Assert.Equal(["Formulário envia e-mail."], loja.Demandas.Single(item => item.Id == criada.Id).CriteriosDeAceite);
        Assert.Equal(["D1"], criada.Dependencias);
        Assert.DoesNotContain(loja.Demandas, item => item.CriteriosDeAceite.Any(texto => texto.Contains("hunter22")));

        // Coleção que muda a cada leitura: só a primeira (a verificada) vale.
        loja.AoConsultarProjeto = null;
        var instavel = new ColecaoInstavel("Página responde em 1 s.", "senha: hunter22");
        var outra = (await demandas.CriarAsync(DemandasEmMemoria.Dono, Demanda("c") with { CriteriosDeAceite = instavel })).Demanda;
        Assert.Equal(["Página responde em 1 s."], loja.Demandas.Single(item => item.Id == outra.Id).CriteriosDeAceite);
        Assert.Equal(1, instavel.Leituras);
    }

    // Devolve o primeiro texto na primeira enumeração e o segundo nas seguintes.
    private sealed class ColecaoInstavel(string primeiro, string depois) : IReadOnlyList<string>
    {
        internal int Leituras { get; private set; }
        public int Count => 1;
        public string this[int index] => index == 0 ? (Leituras == 0 ? primeiro : depois) : throw new ArgumentOutOfRangeException(nameof(index));

        public IEnumerator<string> GetEnumerator()
        {
            var texto = Leituras++ == 0 ? primeiro : depois;
            yield return texto;
        }

        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
    }

    [Fact]
    public async Task ProjetoRecusaGrupoEAgenteArquivadosSemGravar()
    {
        var agentes = provider.GetRequiredService<ICadastroDeAgentesAppService>();
        await agentes.CriarAsync(new NovoAgenteDto("codex-velho", new ConfiguracaoDoAgenteDto
        {
            Driver = Dante.Domain.Agentes.AgentKind.Codex, Capacidades = [Dante.Domain.Agentes.CapacidadeDoAgente.Revisar],
            Repositorios = ["@dante"]
        }, 1));
        await agentes.DesativarAsync("codex-velho");
        await agentes.ArquivarAsync("codex-velho");
        var cadastroDeGrupos = provider.GetRequiredService<ICadastroDeGruposAppService>();
        await cadastroDeGrupos.CriarAsync(new NovoGrupoDto("antiga", CadastroDeGruposAppServiceTests.Configuracao(), 1));
        await cadastroDeGrupos.DesativarAsync("antiga");
        await cadastroDeGrupos.ArquivarAsync("antiga");
        Assert.Contains("grupo antiga está arquivado", (await Assert.ThrowsAsync<InvalidOperationException>(() =>
            projetos.CriarAsync(DemandasEmMemoria.Dono, Projeto() with { Grupos = ["antiga"] }))).Message);
        Assert.Contains("agente codex-velho está arquivado", (await Assert.ThrowsAsync<InvalidOperationException>(() =>
            projetos.CriarAsync(DemandasEmMemoria.Dono, Projeto() with { Grupos = [], Agentes = ["codex-velho"] }))).Message);
        // Um arquivado entre participantes válidos também recusa o projeto inteiro.
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            projetos.CriarAsync(DemandasEmMemoria.Dono, Projeto() with { Agentes = ["codex-dev", "codex-velho"] }));
        Assert.Empty(loja.Projetos);
        Assert.Null(await projetos.ObterAsync(DemandasEmMemoria.Dono, "site"));
    }
}
