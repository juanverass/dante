using System.Text.Json;
using Dante.Application.Esteira;
using Dante.Application.Execucoes;
using Dante.Application.IntegracaoDeCodigo;
using Dante.Application.Uso;
using Dante.Domain.Execucoes;
using Dante.Infrastructure.Contextos;
using Dante.Application.Agentes;
using Dante.Domain.Agentes;
using Dante.Domain.Grupos;
using Dante.Worker.Execucoes;
using Dante.Worker.Sessions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Dante.Tests;

// #423 (AD-134): a esteira atualiza a PR entregue que ficou atrás da branch principal, um passo por chamada, com o Git fechado de
// verdade na worktree da execução e o ledger, os eventos e o provedor em memória. Cada passo é dado por um serviço novo: tudo o
// que decide (rodada usada, revisão, validação, limite, parada) vem do que foi gravado, então um reinício decide o mesmo.
public sealed class AtualizacaoDaPrAppServiceTests : IDisposable
{
    private const string Canal = "cli-local";
    private const long Dono = 990;
    private const int Pr = 500;
    private static readonly AutorDoCommit Autor = new("Dante Bot", "dante@example.com");
    private readonly RepositorioGitDeTeste temp = new();

    private readonly List<IAsyncDisposable> descartaveis = [];

    public void Dispose()
    {
        foreach (var descartavel in descartaveis) descartavel.DisposeAsync().AsTask().GetAwaiter().GetResult();
        temp.Dispose();
    }

    [Fact]
    public async Task SemConflitoIntegraValidaEPublicaOMergeDepoisDeUmMergeNaPrincipal()
    {
        var c = await CenarioAsync();
        Assert.Equal(TipoDePassoDaAtualizacao.Nada, (await c.AvancarAsync()).Passo);
        Assert.Empty(c.Passos());

        // Outra PR foi mesclada na principal: a PR ficou atrasada.
        var principal = c.CommitNaPrincipal("README.md", "# mudado por outra PR\n");
        var passos = await c.AteParar();

        Assert.Equal([TipoDePassoDaAtualizacao.Integrar, TipoDePassoDaAtualizacao.Validar, TipoDePassoDaAtualizacao.Publicar,
            TipoDePassoDaAtualizacao.Publicar], passos);
        var merge = Git(c, "rev-parse", "HEAD");
        Assert.Equal($"{c.Head} {principal}", Git(c, "log", "-1", "--format=%P"));
        // A validação rodou uma vez, no hash do commit gravado; a publicação é do merge, sobre o head do ledger.
        Assert.Single(c.Validacoes);
        var publicacao = Assert.Single(c.Ledger, a => a.Acao == CatalogoDeAcoes.AtualizarBranch.Nome);
        Assert.Equal((EstadoDaAprovacaoDeAcao.Executada, merge, c.Head),
            (publicacao.Estado, PayloadDaAcao.Parametro(publicacao.Payload, "commit"), PayloadDaAcao.Parametro(publicacao.Payload, "head")));
        Assert.Equal(merge, c.Remoto);
        Assert.Empty(c.Rodadas);
        Assert.Empty(c.Revisoes);
        // Em dia: nada mais.
        var depois = await c.AvancarAsync();
        Assert.Equal(TipoDePassoDaAtualizacao.Nada, depois.Passo);
        Assert.Contains("em dia", depois.Motivo);
    }

    [Fact]
    public async Task ConflitoTemUmaRodadaValidacaoERevisaoNoMesmoHashAntesDePublicar()
    {
        var c = await CenarioAsync();
        var principal = c.CommitNaPrincipal("codigo.txt", "da principal\n");
        var passos = await c.AteParar();

        Assert.Equal([TipoDePassoDaAtualizacao.Integrar, TipoDePassoDaAtualizacao.CorrigirConflito, TipoDePassoDaAtualizacao.Validar,
            TipoDePassoDaAtualizacao.Revisar, TipoDePassoDaAtualizacao.Concluir, TipoDePassoDaAtualizacao.Publicar,
            TipoDePassoDaAtualizacao.Publicar], passos);
        Assert.Equal(["codigo.txt"], Assert.Single(c.Rodadas).Arquivos);
        // A revisão foi do hash validado, e o merge gravado é esse conteúdo.
        var revisao = Assert.Single(c.Revisoes);
        Assert.Equal(Assert.Single(c.Validacoes), revisao.Hash);
        Assert.Equal($"{c.Head} {principal}", Git(c, "log", "-1", "--format=%P"));
        Assert.Equal("da PR e da principal", Git(c, "show", "HEAD:codigo.txt"));
        Assert.Equal(Git(c, "rev-parse", "HEAD"), c.Remoto);
    }

    // A resolução mudou depois da revisão (alguém mexeu na worktree): validação e revisão de novo, nunca a conclusão no hash antigo.
    [Fact]
    public async Task ArtefatoQueMudaDepoisDaRevisaoExigeNovaValidacaoERevisao()
    {
        var c = await CenarioAsync();
        c.CommitNaPrincipal("codigo.txt", "da principal\n");
        foreach (var _ in Enumerable.Range(0, 4)) await c.AvancarAsync();
        Assert.Single(c.Revisoes);
        File.WriteAllText(Path.Combine(c.Worktree.Caminho, "codigo.txt"), "mudado depois da revisão\n");

        Assert.Equal(TipoDePassoDaAtualizacao.Validar, (await c.AvancarAsync()).Passo);
        Assert.Equal(TipoDePassoDaAtualizacao.Revisar, (await c.AvancarAsync()).Passo);
        Assert.Equal(2, c.Validacoes.Count);
        Assert.Equal(c.Validacoes[1], c.Revisoes[1].Hash);
        Assert.NotEqual(c.Validacoes[0], c.Validacoes[1]);
        Assert.Equal(TipoDePassoDaAtualizacao.Concluir, (await c.AvancarAsync()).Passo);
        Assert.Equal("mudado depois da revisão", Git(c, "show", "HEAD:codigo.txt"));
        Assert.Single(c.Rodadas);
    }

    [Fact]
    public async Task RevisaoRecusadaChamaODonoUmaVezSemSegundaRodada()
    {
        var c = await CenarioAsync();
        c.AprovarRevisao = false;
        c.CommitNaPrincipal("codigo.txt", "da principal\n");
        var passos = await c.AteParar();

        Assert.Equal(TipoDePassoDaAtualizacao.ChamarPessoa, passos[^1]);
        Assert.Contains("rodada do implementador já foi usada", c.UltimoMotivo);
        Assert.Single(c.Rodadas);
        // O dono foi chamado: o mesmo caso não o chama de novo nem roda outra vez.
        var depois = await c.AvancarAsync();
        Assert.Equal(TipoDePassoDaAtualizacao.Nada, depois.Passo);
        Assert.Contains("aguardando o dono", depois.Motivo);
        Assert.Single(c.Passos(), p => p.Fase == FaseDaAtualizacao.Parada);
        Assert.DoesNotContain(c.Ledger, a => a.Acao == CatalogoDeAcoes.AtualizarBranch.Nome);
        Assert.Equal(c.Head, c.Remoto);
    }

    // O host parou no meio da rodada: ela conta como feita, sem término registrado; quem obtém a trava depois sabe que ninguém
    // escreve mais, e o próximo passo lê a resolução, sem outra rodada.
    [Fact]
    public async Task RetomadaDepoisDeQuedaNaRodadaNaoAbreOutra()
    {
        var c = await CenarioAsync();
        c.CommitNaPrincipal("codigo.txt", "da principal\n");
        Assert.Equal(TipoDePassoDaAtualizacao.Integrar, (await c.AvancarAsync()).Passo);
        c.CairNaRodada = true;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => c.AvancarAsync());
        c.CairNaRodada = false;
        Assert.DoesNotContain(c.Passos(), p => p.Fase == FaseDaAtualizacao.RodadaConcluida);

        Assert.Equal(TipoDePassoDaAtualizacao.Validar, (await c.AvancarAsync()).Passo);
        Assert.Single(c.Rodadas);
        Assert.Single(c.Passos(), p => p.Fase == FaseDaAtualizacao.RodadaIniciada);
    }

    [Fact]
    public async Task LimiteDeAtualizacoesPorPrPersisteEChamaODono()
    {
        var c = await CenarioAsync();
        for (var vez = 1; vez <= DecisaoDaAtualizacaoDaPr.MaximoDeAtualizacoes; vez++)
        {
            c.CommitNaPrincipal($"outro-{vez}.txt", $"{vez}\n");
            Assert.Equal(TipoDePassoDaAtualizacao.Publicar, (await c.AteParar())[^1]);
        }
        Assert.Equal(DecisaoDaAtualizacaoDaPr.MaximoDeAtualizacoes,
            c.Ledger.Count(a => a is { Acao: "github.atualizar_branch", Estado: EstadoDaAprovacaoDeAcao.Executada }));

        c.CommitNaPrincipal("outro-4.txt", "4\n");
        var limite = await c.AvancarAsync();
        Assert.Equal(TipoDePassoDaAtualizacao.ChamarPessoa, limite.Passo);
        Assert.Contains("limite", limite.Motivo);
        Assert.Equal(TipoDePassoDaAtualizacao.Nada, (await c.AvancarAsync()).Passo);
        Assert.Equal(DecisaoDaEsteira.MaximoSemEfeito, c.Validacoes.Count);
    }

    [Fact]
    public async Task ConflitoEmMigrationParaEExplicaSemRodadaNemMigrationGerada()
    {
        var migration = "src/Infra/Migrations/20261219_Nova.cs";
        var c = await CenarioAsync(migration, "// da PR\n");
        c.CommitNaPrincipal(migration, "// da principal\n");

        Assert.Equal(TipoDePassoDaAtualizacao.Integrar, (await c.AvancarAsync()).Passo);
        var parada = await c.AvancarAsync();
        Assert.Equal(TipoDePassoDaAtualizacao.ChamarPessoa, parada.Passo);
        Assert.Contains(migration, parada.Motivo);
        Assert.Contains("não resolve nem gera migration", parada.Motivo);
        Assert.Equal(c.Head, Git(c, "rev-parse", "HEAD"));
        Assert.Equal("// da PR\n", File.ReadAllText(Path.Combine(c.Worktree.Caminho, migration)));
        Assert.Empty(c.Rodadas);
        Assert.Equal(TipoDePassoDaAtualizacao.Nada, (await c.AvancarAsync()).Passo);
    }

    // Um commit que o D.A.N.T.E. não publicou na PR: o dono, uma vez; nada é integrado.
    [Fact]
    public async Task CommitDePessoaNaPrChamaODonoSemIntegrar()
    {
        var c = await CenarioAsync();
        c.CommitNaPrincipal("README.md", "# mudado\n");
        c.HeadDaPr = new string('9', 40);
        var parada = await c.AvancarAsync();
        Assert.Equal(TipoDePassoDaAtualizacao.ChamarPessoa, parada.Passo);
        Assert.Contains("não publicou", parada.Motivo);
        Assert.Equal(c.Head, Git(c, "rev-parse", "HEAD"));
        Assert.Equal(TipoDePassoDaAtualizacao.Nada, (await c.AvancarAsync()).Passo);
    }

    // Falta do host recusa no passo que precisa dela, sem efeito nem registro, e o mesmo passo volta quando ela existe.
    [Theory]
    [InlineData("integracao")]
    [InlineData("base")]
    [InlineData("identidade")]
    [InlineData("autorizacao")]
    [InlineData("validacao")]
    [InlineData("agentes")]
    [InlineData("agentes-indisponiveis")]
    [InlineData("agentes-impedidos")]
    [InlineData("worktree")]
    public async Task DependenciaIndisponivelRecusaSemEfeitoERetomaQuandoExiste(string falta)
    {
        var c = await CenarioAsync();
        // A validação é o passo seguinte de uma integração limpa; a rodada, o de um conflito.
        c.CommitNaPrincipal(falta == "validacao" ? "README.md" : "codigo.txt", "da principal\n");
        // Até o passo que precisa da dependência.
        var antes = falta switch { "validacao" or "agentes" or "agentes-indisponiveis" or "agentes-impedidos" => 1, _ => 0 };
        for (var i = 0; i < antes; i++) await c.AvancarAsync();
        var eventos = c.Passos().Count;
        var head = Git(c, "rev-parse", "HEAD");
        c.Falta = falta;

        var recusa = await c.AvancarAsync();
        Assert.Equal((TipoDePassoDaAtualizacao.Nada, false), (recusa.Passo, recusa.Mudou));
        Assert.StartsWith("recusado:", recusa.Motivo);
        Assert.Equal(eventos, c.Passos().Count);
        Assert.Equal(head, Git(c, "rev-parse", "HEAD"));
        Assert.Empty(c.Rodadas);

        c.Falta = null;
        var retomado = await c.AvancarAsync();
        Assert.True(retomado.Mudou);
        Assert.Equal(falta switch
        {
            "validacao" => TipoDePassoDaAtualizacao.Validar,
            "agentes" or "agentes-indisponiveis" or "agentes-impedidos" => TipoDePassoDaAtualizacao.CorrigirConflito,
            _ => TipoDePassoDaAtualizacao.Integrar
        }, retomado.Passo);
    }

    [Fact]
    public async Task ValidacaoReprovadaNaoPublica()
    {
        var c = await CenarioAsync();
        c.Situacao = SituacaoDaValidacao.Reprovada;
        c.CommitNaPrincipal("README.md", "# mudado\n");
        var passos = await c.AteParar();
        Assert.Equal(TipoDePassoDaAtualizacao.ChamarPessoa, passos[^1]);
        Assert.Contains("reprovados", c.UltimoMotivo);
        Assert.DoesNotContain(c.Ledger, a => a.Acao == CatalogoDeAcoes.AtualizarBranch.Nome);
    }

    // A validação (AD-98) recebe a árvore exata do artefato com o hash dela, nos dois fluxos: o código da PR e o README da principal
    // estão nela, e um arquivo que a principal rastreia e o .gitignore da PR casaria também (nada é limpo por ignore).
    [Fact]
    public async Task ValidacaoRecebeAArvoreExataDoMergeComOsDoisLadosEOsRastreadosIgnorados()
    {
        var c = await CenarioAsync(".gitignore", "gerado/\n");
        c.CommitNaPrincipal("README.md", "# da principal\n", "gerado/tabela.txt", "rastreado pela principal\n");
        await c.AteParar();
        var limpa = Assert.Single(c.Arvores);
        // (o leitor do teste corta o fim de linha)
        Assert.Equal(("gerado/", "# da principal", "rastreado pela principal"),
            (limpa[".gitignore"], limpa["README.md"], limpa["gerado/tabela.txt"]));
        Assert.Equal("rastreado pela principal", Git(c, "show", "HEAD:gerado/tabela.txt"));

    }

    [Fact]
    public async Task ValidacaoDaResolucaoRecebeAArvoreExataComOsDoisLadosEOsRastreadosIgnorados()
    {
        var d = await CenarioAsync(".gitignore", "gerado/\n", "codigo.txt", "da PR\n");
        d.CommitNaPrincipal("codigo.txt", "da principal\n", "README.md", "# da principal\n", "gerado/tabela.txt", "rastreado\n");
        await d.AteParar();
        var resolvida = Assert.Single(d.Arvores);
        Assert.Equal(("da PR e da principal", "# da principal", "rastreado"),
            (resolvida["codigo.txt"], resolvida["README.md"], resolvida["gerado/tabela.txt"]));
        // O que foi validado é o que foi gravado e publicado.
        Assert.Equal(Git(d, "rev-parse", "HEAD"), d.Remoto);
        Assert.Equal("rastreado", Git(d, "show", "HEAD:gerado/tabela.txt"));
    }

    // A worktree muda durante a validação: o resultado não vale para o artefato, e nada é registrado.
    [Fact]
    public async Task ArtefatoQueMudaDuranteAValidacaoNaoRegistraOResultado()
    {
        var c = await CenarioAsync();
        c.CommitNaPrincipal("codigo.txt", "da principal\n");
        Assert.Equal(TipoDePassoDaAtualizacao.Integrar, (await c.AvancarAsync()).Passo);
        Assert.Equal(TipoDePassoDaAtualizacao.CorrigirConflito, (await c.AvancarAsync()).Passo);
        c.DuranteAValidacao = () => File.WriteAllText(Path.Combine(c.Worktree.Caminho, "codigo.txt"), "mudou no meio\n");
        var durante = await c.AvancarAsync();
        Assert.Equal((TipoDePassoDaAtualizacao.Validar, false), (durante.Passo, durante.Mudou));
        Assert.DoesNotContain(c.Passos(), p => p.Fase == FaseDaAtualizacao.Validada);
    }

    // Duas chamadas sobre a mesma PR: enquanto a rodada escreve, a outra espera, sem abrir outro implementador nem validar.
    [Fact]
    public async Task ChamadasAoMesmoTempoNaoAbremDuasRodadasNemValidamDuranteAEscrita()
    {
        var c = await CenarioAsync();
        c.CommitNaPrincipal("codigo.txt", "da principal\n");
        Assert.Equal(TipoDePassoDaAtualizacao.Integrar, (await c.AvancarAsync()).Passo);
        c.Escrevendo = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var primeira = c.AvancarAsync();
        await c.EscritaComecou.Task.WaitAsync(TimeSpan.FromSeconds(30));

        foreach (var _ in Enumerable.Range(0, 3))
        {
            var outra = await c.AvancarAsync();
            Assert.Equal((TipoDePassoDaAtualizacao.Aguardar, false), (outra.Passo, outra.Mudou));
            Assert.Contains("em curso", outra.Motivo);
        }
        Assert.Single(c.Rodadas);
        Assert.Empty(c.Validacoes);
        Assert.Single(c.Passos(), p => p.Fase == FaseDaAtualizacao.RodadaIniciada);

        c.Escrevendo.SetResult();
        Assert.Equal(TipoDePassoDaAtualizacao.CorrigirConflito, (await primeira).Passo);
        Assert.Equal(TipoDePassoDaAtualizacao.Validar, (await c.AvancarAsync()).Passo);
        Assert.Single(c.Rodadas);
    }

    // Duas chamadas lançadas juntas, várias vezes: uma só rodada, sempre.
    [Fact]
    public async Task ChamadasSimultaneasAbremUmaRodadaSo()
    {
        var c = await CenarioAsync();
        c.CommitNaPrincipal("codigo.txt", "da principal\n");
        Assert.Equal(TipoDePassoDaAtualizacao.Integrar, (await c.AvancarAsync()).Passo);
        var juntas = await Task.WhenAll(Enumerable.Range(0, 6).Select(_ => Task.Run(c.AvancarAsync)));
        Assert.Single(c.Rodadas);
        Assert.Single(c.Passos(), p => p.Fase == FaseDaAtualizacao.RodadaIniciada);
        Assert.Contains(juntas, a => a.Passo == TipoDePassoDaAtualizacao.CorrigirConflito);
    }

    // A rodada que abriu e não terminou (turno que falhou, prazo): o dono, uma vez; não há segunda rodada nem validação.
    [Fact]
    public async Task RodadaQueFalhaChamaODonoSemSegundaRodada()
    {
        var c = await CenarioAsync();
        c.RodadaFalha = "o turno passou do prazo";
        c.CommitNaPrincipal("codigo.txt", "da principal\n");
        var passos = await c.AteParar();
        Assert.Equal([TipoDePassoDaAtualizacao.Integrar, TipoDePassoDaAtualizacao.CorrigirConflito, TipoDePassoDaAtualizacao.ChamarPessoa],
            passos);
        Assert.Contains("o turno passou do prazo", c.UltimoMotivo);
        Assert.Contains("não há segunda", c.UltimoMotivo);
        Assert.Equal(TipoDePassoDaAtualizacao.Nada, (await c.AvancarAsync()).Passo);
        Assert.Single(c.Rodadas);
        Assert.Empty(c.Validacoes);
    }

    // A sessão nem abriu (sem vaga ou cota agora): nada foi escrito, a rodada não conta, e ela volta depois.
    [Fact]
    public async Task RodadaQueNaoIniciaNaoContaEVoltaDepois()
    {
        var c = await CenarioAsync();
        c.CommitNaPrincipal("codigo.txt", "da principal\n");
        Assert.Equal(TipoDePassoDaAtualizacao.Integrar, (await c.AvancarAsync()).Passo);
        c.RodadaNaoInicia = "as 1 vaga(s) da conta Claude estão ocupadas";
        var recusa = await c.AvancarAsync();
        Assert.Equal((TipoDePassoDaAtualizacao.CorrigirConflito, false), (recusa.Passo, recusa.Mudou));
        Assert.StartsWith("recusado:", recusa.Motivo);
        Assert.Empty(c.Rodadas);
        c.RodadaNaoInicia = null;
        Assert.Equal(TipoDePassoDaAtualizacao.CorrigirConflito, (await c.AvancarAsync()).Passo);
        Assert.Single(c.Rodadas);
        Assert.Equal(TipoDePassoDaAtualizacao.Validar, (await c.AvancarAsync()).Passo);
    }

    [Fact]
    public async Task RevisaoSemVereditoChamaODonoSemOutraRevisao()
    {
        var c = await CenarioAsync();
        c.RevisaoSemVeredito = "o revisor terminou sem registrar o veredito pela ferramenta";
        c.CommitNaPrincipal("codigo.txt", "da principal\n");
        var passos = await c.AteParar();
        Assert.Equal(TipoDePassoDaAtualizacao.ChamarPessoa, passos[^1]);
        Assert.Contains("sem veredito", c.UltimoMotivo);
        Assert.Single(c.Revisoes);
        Assert.DoesNotContain(c.Ledger, a => a.Acao == CatalogoDeAcoes.AtualizarBranch.Nome);
    }

    // Muitos conflitos com caminhos longos e acentuados: cada evento cabe no limite do registro, e o implementador e o revisor
    // recebem a lista inteira, recalculada do Git e conferida pelo total e pelo hash registrados.
    [Fact]
    public async Task MuitosConflitosComCaminhosAcentuadosChegamInteirosAosAgentesEOEventoCabe()
    {
        var caminhos = Enumerable.Range(0, 120)
            .Select(i => $"módulos/configuração-ação-çãõé-{i:000}/{new string('ã', 20)}-arquivo-{i:000}.txt").ToArray();
        var c = await CenarioAsync(mais: caminhos.SelectMany(p => new[] { p, "da PR\n" }).ToArray());
        c.CommitNaPrincipal(caminhos.SelectMany(p => new[] { p, "da principal\n" }).ToArray());

        var passos = await c.AteParar();
        Assert.Equal(TipoDePassoDaAtualizacao.Publicar, passos[^1]);
        var rodada = Assert.Single(c.Rodadas);
        Assert.Equal(caminhos.Order(StringComparer.Ordinal), rodada.Arquivos);
        Assert.Equal(caminhos.Length, Assert.Single(c.Revisoes).Arquivos.Count);
        var inicio = c.Passos().First(p => p.Fase == FaseDaAtualizacao.EmConflito);
        Assert.True(inicio.Conflitos.Count < caminhos.Length);
        Assert.Equal(caminhos.Length, inicio.TotalDeConflitos);
        Assert.All(c.Eventos(), e => Assert.True(e.Dados!.Length <= EventoDeOrquestracao.TamanhoMaximoDosDados));
    }

    // Outra PR já trouxe a mesma alteração: o merge não deixa diferença para a principal, e nada é pedido; é do dono.
    [Fact]
    public async Task PrSemDiferencaDepoisDoMergeChamaODonoSemPedirAtualizacao()
    {
        var c = await CenarioAsync();
        c.CommitNaPrincipal("codigo.txt", "da PR\n");
        var passos = await c.AteParar();
        Assert.Equal([TipoDePassoDaAtualizacao.Integrar, TipoDePassoDaAtualizacao.ChamarPessoa], passos);
        Assert.Contains("não tem mais diferença", c.UltimoMotivo);
        Assert.Empty(c.Validacoes);
        Assert.DoesNotContain(c.Ledger, a => a.Acao == CatalogoDeAcoes.AtualizarBranch.Nome);
        Assert.Equal(c.Head, c.Remoto);
    }

    // O aviso ao dono é a parada registrada: durável, à vista na consulta da esteira (Pendencia) e único, mesmo depois de serviços
    // novos (um reinício) chamarem de novo; o limite e a migration incluídos. Um ciclo novo o tira.
    [Theory]
    [InlineData("limite")]
    [InlineData("migration")]
    [InlineData("revisao")]
    public async Task AvisoAoDonoFicaAVistaEEhUnicoDepoisDaRetomada(string caso)
    {
        var migration = "src/Infra/Migrations/20261219_Nova.cs";
        var c = caso == "migration" ? await CenarioAsync(migration, "// da PR\n") : await CenarioAsync();
        if (caso == "limite")
            for (var vez = 1; vez <= DecisaoDaAtualizacaoDaPr.MaximoDeAtualizacoes; vez++)
            {
                c.CommitNaPrincipal($"outro-{vez}.txt", $"{vez}\n");
                await c.AteParar();
            }
        c.AprovarRevisao = caso != "revisao";
        c.CommitNaPrincipal(caso switch { "migration" => migration, "revisao" => "codigo.txt", _ => "outro-4.txt" }, "da principal\n");
        Assert.Equal(TipoDePassoDaAtualizacao.ChamarPessoa, (await c.AteParar())[^1]);
        var pendencia = RegistroDaAtualizacaoDaPr.Pendencia(c.Passos());
        Assert.NotNull(pendencia);
        Assert.Contains(caso switch { "migration" => migration, "revisao" => "revisão recusou", _ => "limite" }, pendencia);

        // Retomada: cada chamada é um serviço novo, como depois de um reinício. O aviso continua o mesmo e não se repete.
        foreach (var _ in Enumerable.Range(0, 3))
        {
            var depois = await c.AvancarAsync();
            Assert.Equal((TipoDePassoDaAtualizacao.Nada, false), (depois.Passo, depois.Mudou));
        }
        Assert.Single(c.Passos(), p => p.Fase == FaseDaAtualizacao.Parada);
        Assert.Equal(pendencia, RegistroDaAtualizacaoDaPr.Pendencia(c.Passos()));
        // O dono vê o motivo na consulta da esteira (o que o painel e o /esteira mostram), na Issue entregue.
        Assert.Equal(pendencia, await c.PendenciaNaEsteiraAsync());
    }

    // O revisor não lê o Git (a sessão é confinada à worktree): recebe do orquestrador os dois lados desde a base comum e todas as
    // mudanças da resolução sobre o merge automático, inclusive o que o implementador acrescentou ou removeu fora dos conflitos.
    [Fact]
    public async Task RevisorRecebeOsDoisLadosETodasAsMudancasDaResolucao()
    {
        var c = await CenarioAsync("codigo.txt", "da PR\n", "antigo.txt", "da PR, removido na resolução\n");
        var principal = c.CommitNaPrincipal("codigo.txt", "da principal\n", "README.md", "# da principal\n");
        c.AlemDosConflitos.Add(("novo/auxiliar.txt", "acrescentado na resolução\n"));
        c.AlemDosConflitos.Add(("antigo.txt", null));
        Assert.Equal(TipoDePassoDaAtualizacao.Publicar, (await c.AteParar())[^1]);

        var revisao = Assert.Single(c.Revisoes);
        var diferencas = Assert.IsType<DiferencasDaResolucaoDto>(revisao.Diferencas);
        Assert.Equal(Git(c, "merge-base", c.Head, principal), diferencas.BaseDoMerge);
        Assert.Contains("A antigo.txt", diferencas.LadoDaPr.Arquivos);
        Assert.Contains("M codigo.txt", diferencas.LadoDaPr.Arquivos);
        Assert.Contains("+da PR", diferencas.LadoDaPr.Patch);
        Assert.Equal(["M README.md", "M codigo.txt"], diferencas.LadoDaPrincipal.Arquivos.Order(StringComparer.Ordinal));
        Assert.Contains("+da principal", diferencas.LadoDaPrincipal.Patch);
        // Tudo o que a resolução escreveu, inclusive fora do arquivo em conflito, com o conteúdo.
        Assert.Equal(["A novo/auxiliar.txt", "D antigo.txt", "M codigo.txt"], diferencas.Resolucao.Arquivos.Order(StringComparer.Ordinal));
        Assert.Contains("+acrescentado na resolução", diferencas.Resolucao.Patch);
        Assert.Contains("-da PR, removido na resolução", diferencas.Resolucao.Patch);
        Assert.Contains("+da PR e da principal", diferencas.Resolucao.Patch);
        Assert.False(diferencas.LadoDaPr.Cortado || diferencas.LadoDaPrincipal.Cortado || diferencas.Resolucao.Cortado);
        // A revisão foi da árvore exata que foi gravada e publicada.
        Assert.Equal(Git(c, "rev-parse", "HEAD^{tree}"), revisao.Arvore);
    }

    // Uma resolução que muda mais do que cabe no pedido não é revisada pela metade: o revisor não é aberto, o dono é chamado com o
    // motivo, e nada é concluído nem publicado, nem depois da retomada. Já um lado do merge (o da principal ou o da PR) cortado no
    // pedido não impede a revisão: a resolução, inteira, é o que o revisor julga.
    [Theory]
    [InlineData("resolucao")]
    [InlineData("principal")]
    [InlineData("pr")]
    public async Task ResolucaoAcimaDoLimiteChamaODonoSemRevisaoParcialEUmLadoCortadoAindaERevisado(string cortado)
    {
        var grande = string.Join("\n", Enumerable.Range(0, 20_000).Select(i => $"linha {i} do arquivo grande")) + "\n";
        Assert.True(grande.Length > AtualizacaoDaPrAppService.LimiteDoDiffNaRevisao);
        var c = cortado == "pr" ? await CenarioAsync("codigo.txt", "da PR\n", "grande-da-pr.txt", grande) : await CenarioAsync();
        if (cortado == "principal") c.CommitNaPrincipal("codigo.txt", "da principal\n", "grande-da-principal.txt", grande);
        else c.CommitNaPrincipal("codigo.txt", "da principal\n");
        if (cortado == "resolucao") c.AlemDosConflitos.Add(("grande-da-resolucao.txt", grande));

        var passos = await c.AteParar();

        if (cortado != "resolucao")
        {
            Assert.Equal(TipoDePassoDaAtualizacao.Publicar, passos[^1]);
            var revisao = Assert.Single(c.Revisoes);
            var diferencas = Assert.IsType<DiferencasDaResolucaoDto>(revisao.Diferencas);
            Assert.Equal((cortado == "pr", cortado == "principal", false),
                (diferencas.LadoDaPr.Cortado, diferencas.LadoDaPrincipal.Cortado, diferencas.Resolucao.Cortado));
            Assert.Contains("+da PR e da principal", diferencas.Resolucao.Patch);
            Assert.Equal(Git(c, "rev-parse", "HEAD"), c.Remoto);
            return;
        }
        Assert.Equal([TipoDePassoDaAtualizacao.Integrar, TipoDePassoDaAtualizacao.CorrigirConflito, TipoDePassoDaAtualizacao.Validar,
            TipoDePassoDaAtualizacao.Revisar, TipoDePassoDaAtualizacao.ChamarPessoa], passos);
        Assert.Empty(c.Revisoes);
        Assert.Contains("nenhuma revisão parcial", c.UltimoMotivo);
        // Nem conclusão (o merge resolvido não é gravado) nem pedido de atualização da branch.
        Assert.Equal(c.Head, Git(c, "rev-parse", "HEAD"));
        Assert.Equal(c.Head, c.Remoto);
        Assert.DoesNotContain(c.Ledger, a => a.Acao == CatalogoDeAcoes.AtualizarBranch.Nome);
        Assert.Single(c.Passos(), p => p.Fase == FaseDaAtualizacao.Parada);
        Assert.Contains("nenhuma revisão parcial", await c.PendenciaNaEsteiraAsync());
        // A retomada não revisa nem conclui.
        for (var i = 0; i < 3; i++) Assert.False((await c.AvancarAsync()).Mudou);
        Assert.Empty(c.Revisoes);
        Assert.Equal(c.Head, Git(c, "rev-parse", "HEAD"));
        Assert.DoesNotContain(c.Ledger, a => a.Acao == CatalogoDeAcoes.AtualizarBranch.Nome);
    }

    // O hash canônico não vê o bit executável de um arquivo novo: mudá-lo depois da revisão muda a árvore, e a conclusão não grava
    // a árvore nova sem validação e revisão dela. A que sai é a revisada.
    [Fact]
    public async Task BitExecutavelDeArquivoNovoMudadoDepoisDaRevisaoExigeNovaValidacaoERevisao()
    {
        var c = await CenarioAsync();
        c.CommitNaPrincipal("codigo.txt", "da principal\n", "script.sh", "echo oi\n");
        foreach (var _ in Enumerable.Range(0, 4)) await c.AvancarAsync();
        var revisao = Assert.Single(c.Revisoes);
        File.SetUnixFileMode(Path.Combine(c.Worktree.Caminho, "script.sh"),
            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

        Assert.Equal(TipoDePassoDaAtualizacao.Validar, (await c.AvancarAsync()).Passo);
        // O mesmo hash, outra árvore.
        Assert.Equal(c.Validacoes[0], c.Validacoes[1]);
        Assert.Equal(TipoDePassoDaAtualizacao.Revisar, (await c.AvancarAsync()).Passo);
        Assert.Equal(revisao.Hash, c.Revisoes[1].Hash);
        Assert.NotEqual(revisao.Arvore, c.Revisoes[1].Arvore);
        Assert.Equal(TipoDePassoDaAtualizacao.Concluir, (await c.AvancarAsync()).Passo);
        Assert.Equal(c.Revisoes[1].Arvore, Git(c, "rev-parse", "HEAD^{tree}"));
        Assert.StartsWith("100755", Git(c, "ls-tree", "HEAD", "script.sh"));
        var validadas = c.Passos().Where(p => p.Fase == FaseDaAtualizacao.Validada).ToArray();
        Assert.Equal(c.Revisoes[1].Arvore, validadas[^1].Arvore);
        Assert.Equal(c.Revisoes[1].Arvore, c.Passos().Single(p => p.Fase == FaseDaAtualizacao.Concluida).Arvore);
    }

    // Três atualizações publicadas, a primeira com o push sem resposta (Incerto) que o remoto mostrou: ela continua contada depois
    // que a branch andou, e a quarta é do dono, também depois de uma retomada (cada chamada é um serviço novo).
    [Fact]
    public async Task AvancoIncertoComprovadoContaNoLimiteDepoisQueABranchAnda()
    {
        var c = await CenarioAsync();
        c.PublicacaoIncerta = true;
        c.CommitNaPrincipal("outro-1.txt", "1\n");
        await c.AteParar();
        var incerta = Assert.Single(c.Ledger, a => a.Acao == CatalogoDeAcoes.AtualizarBranch.Nome);
        Assert.Equal(EstadoDaAprovacaoDeAcao.Incerto, incerta.Estado);
        Assert.Equal(PayloadDaAcao.Parametro(incerta.Payload, "commit"), c.Remoto);
        for (var vez = 2; vez <= DecisaoDaAtualizacaoDaPr.MaximoDeAtualizacoes; vez++)
        {
            c.CommitNaPrincipal($"outro-{vez}.txt", $"{vez}\n");
            Assert.Equal(TipoDePassoDaAtualizacao.Publicar, (await c.AteParar())[^1]);
        }
        Assert.NotEqual(PayloadDaAcao.Parametro(incerta.Payload, "commit"), c.Remoto);

        c.CommitNaPrincipal("outro-4.txt", "4\n");
        var limite = await c.AvancarAsync();
        Assert.Equal(TipoDePassoDaAtualizacao.ChamarPessoa, limite.Passo);
        Assert.Contains($"atualizada {DecisaoDaAtualizacaoDaPr.MaximoDeAtualizacoes} vezes", limite.Motivo);
        Assert.Equal(TipoDePassoDaAtualizacao.Nada, (await c.AvancarAsync()).Passo);
        Assert.Equal(DecisaoDaAtualizacaoDaPr.MaximoDeAtualizacoes, c.Ledger.Count(a => a.Acao == CatalogoDeAcoes.AtualizarBranch.Nome));
    }

    // Uma chamada fica suspensa antes da trava enquanto outra publica a atualização: a primeira lê o ledger dentro da trava e vê a
    // publicação, sem tomar o merge publicado por commit alheio, sem parar a PR e sem pedir de novo.
    [Fact]
    public async Task ChamadaSuspensaAntesDaTravaLeOLedgerAtualizadoDepoisDaPublicacaoDeOutra()
    {
        var c = await CenarioAsync();
        c.CommitNaPrincipal("README.md", "# mudado\n");
        Assert.Equal(TipoDePassoDaAtualizacao.Integrar, (await c.AvancarAsync()).Passo);
        Assert.Equal(TipoDePassoDaAtualizacao.Validar, (await c.AvancarAsync()).Passo);

        var suspensa = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var chegou = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        c.AntesDaTrava = () =>
        {
            chegou.SetResult();
            return suspensa.Task;
        };
        var primeira = Task.Run(c.AvancarAsync);
        await chegou.Task.WaitAsync(TimeSpan.FromSeconds(30));
        // A outra pede e executa a atualização da branch.
        Assert.Equal([TipoDePassoDaAtualizacao.Publicar, TipoDePassoDaAtualizacao.Publicar], await c.AteParar());
        var merge = Git(c, "rev-parse", "HEAD");
        Assert.Equal(merge, c.Remoto);

        suspensa.SetResult();
        var depois = await primeira;
        Assert.NotEqual(TipoDePassoDaAtualizacao.ChamarPessoa, depois.Passo);
        Assert.False(depois.Mudou);
        Assert.DoesNotContain(c.Passos(), p => p.Fase == FaseDaAtualizacao.Parada);
        Assert.Single(c.Ledger, a => a.Acao == CatalogoDeAcoes.AtualizarBranch.Nome);
        Assert.Null(RegistroDaAtualizacaoDaPr.Pendencia(c.Passos()));
    }

    // O dono revoga a autorização enquanto a chamada está suspensa antes da trava, depois de ela já ter lido a autorização ativa:
    // dentro da trava a vigência é relida do banco, e nada é escrito (nem branch, nem worktree, nem eventos, nem ledger, nem
    // rodada). Com a autorização de volta, o mesmo passo anda.
    [Theory]
    [InlineData(TipoDePassoDaAtualizacao.Integrar)]
    [InlineData(TipoDePassoDaAtualizacao.CorrigirConflito)]
    [InlineData(TipoDePassoDaAtualizacao.Concluir)]
    [InlineData(TipoDePassoDaAtualizacao.Publicar)]
    public async Task RevogacaoDuranteAEsperaPelaTravaNaoEscreveNada(TipoDePassoDaAtualizacao passo)
    {
        var c = await CenarioAsync();
        var conflito = passo is TipoDePassoDaAtualizacao.CorrigirConflito or TipoDePassoDaAtualizacao.Concluir;
        c.CommitNaPrincipal(conflito ? "codigo.txt" : "README.md", "da principal\n");
        var antes = passo switch
        {
            TipoDePassoDaAtualizacao.Integrar => [],
            TipoDePassoDaAtualizacao.CorrigirConflito => [TipoDePassoDaAtualizacao.Integrar],
            TipoDePassoDaAtualizacao.Concluir => [TipoDePassoDaAtualizacao.Integrar, TipoDePassoDaAtualizacao.CorrigirConflito,
                TipoDePassoDaAtualizacao.Validar, TipoDePassoDaAtualizacao.Revisar],
            _ => new[] { TipoDePassoDaAtualizacao.Integrar, TipoDePassoDaAtualizacao.Validar }
        };
        foreach (var esperado in antes) Assert.Equal(esperado, (await c.AvancarAsync()).Passo);

        var head = Git(c, "rev-parse", "HEAD");
        var status = Git(c, "status", "--porcelain=v1", "--untracked-files=all");
        var mergeEmCurso = File.Exists(Path.Combine(Git(c, "rev-parse", "--absolute-git-dir"), "MERGE_HEAD"));
        var eventos = c.Eventos().Count;
        var ledger = c.Ledger.Count;
        c.AntesDaTrava = () =>
        {
            c.Revogada = true;
            return Task.CompletedTask;
        };
        var recusa = await c.AvancarAsync();

        Assert.Equal((TipoDePassoDaAtualizacao.Nada, false), (recusa.Passo, recusa.Mudou));
        Assert.StartsWith("recusado:", recusa.Motivo);
        Assert.Equal(head, Git(c, "rev-parse", "HEAD"));
        Assert.Equal(status, Git(c, "status", "--porcelain=v1", "--untracked-files=all"));
        Assert.Equal(mergeEmCurso, File.Exists(Path.Combine(Git(c, "rev-parse", "--absolute-git-dir"), "MERGE_HEAD")));
        Assert.Equal(eventos, c.Eventos().Count);
        Assert.Equal(ledger, c.Ledger.Count);
        Assert.Empty(c.Rodadas.Skip(conflito && passo == TipoDePassoDaAtualizacao.Concluir ? 1 : 0));
        Assert.Equal(c.Head, c.Remoto);

        c.Revogada = false;
        Assert.Equal(passo, (await c.AvancarAsync()).Passo);
    }

    // Muitos conflitos em migrations, com caminhos que enchem o evento até o limite: cada evento cabe, a parada é gravada uma vez
    // com o motivo, e o dono a vê na consulta da esteira depois da retomada.
    [Fact]
    public async Task MuitosConflitosEmMigrationsNoLimiteDoEventoParamEPersistemAParada()
    {
        var migrations = Enumerable.Range(0, 90)
            .Select(i => $"src/Infra/Migrations/{i:000}_Migração_{new string('ç', 12)}_{new string('x', 10 + i % 7)}.cs").ToArray();
        var c = await CenarioAsync(mais: migrations.SelectMany(m => new[] { m, "// da PR\n" }).ToArray());
        c.CommitNaPrincipal(migrations.SelectMany(m => new[] { m, "// da principal\n" }).ToArray());

        Assert.Equal([TipoDePassoDaAtualizacao.Integrar, TipoDePassoDaAtualizacao.ChamarPessoa], await c.AteParar());
        Assert.All(c.Eventos(), e => Assert.True(e.Dados!.Length <= EventoDeOrquestracao.TamanhoMaximoDosDados));
        var inicio = Assert.Single(c.Passos(), p => p.Fase == FaseDaAtualizacao.ConflitoEmMigration);
        Assert.Equal(migrations.Length, inicio.TotalDeMigrations);
        Assert.True(inicio.Migrations.Count < migrations.Length);
        var pendencia = RegistroDaAtualizacaoDaPr.Pendencia(c.Passos());
        Assert.Contains("conflito em migration", pendencia);
        // As que cabem no motivo, e a contagem exata das outras, que nunca é a parte cortada.
        var citadas = migrations.Count(m => pendencia!.Contains(m));
        Assert.InRange(citadas, 1, migrations.Length - 1);
        Assert.Contains($"e mais {migrations.Length - citadas}): a esteira não resolve", pendencia);
        foreach (var _ in Enumerable.Range(0, 2)) Assert.False((await c.AvancarAsync()).Mudou);
        Assert.Single(c.Passos(), p => p.Fase == FaseDaAtualizacao.Parada);
        Assert.Equal(pendencia, await c.PendenciaNaEsteiraAsync());
        Assert.Equal(c.Head, Git(c, "rev-parse", "HEAD"));
        Assert.Empty(c.Rodadas);
    }

    // O primeiro caminho de migration, sozinho, já passa do espaço do motivo (300 caracteres distribuídos em subdiretórios), e há
    // outro conflito: ele fica só na contagem, a outra migration que cabe continua citada, e o aviso persistido, lido na consulta
    // da esteira depois da retomada, tem inteiras a contagem e a explicação da recusa, sem corte.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PrimeiraMigrationLongaNaoCortaAContagemNemAExplicacaoDoAviso(bool outraMigration)
    {
        var longa = "src/Infra/Migrations/" + string.Join('/', Enumerable.Range(0, 6).Select(i => $"{i}{new string('d', 39)}")) +
                    "/20261221_Inicial.cs";
        longa = longa.Insert(longa.Length - 3, new string('x', 300 - longa.Length));
        Assert.Equal(300, longa.Length);
        const string curta = "src/Infra/Migrations/20261222_Outra.cs";
        string[] conflitos = outraMigration ? [longa, curta, "src/App/codigo.cs"] : [longa, "src/App/codigo.cs"];
        var c = await CenarioAsync(mais: conflitos.SelectMany(m => new[] { m, "// da PR\n" }).ToArray());
        c.CommitNaPrincipal(conflitos.SelectMany(m => new[] { m, "// da principal\n" }).ToArray());

        Assert.Equal([TipoDePassoDaAtualizacao.Integrar, TipoDePassoDaAtualizacao.ChamarPessoa], await c.AteParar());
        var pendencia = RegistroDaAtualizacaoDaPr.Pendencia(c.Passos());
        Assert.NotNull(pendencia);
        Assert.DoesNotContain("…", pendencia);
        Assert.DoesNotContain(longa, pendencia);
        Assert.EndsWith("): a esteira não resolve nem gera migration; a branch e a worktree ficaram como estavam", pendencia);
        Assert.StartsWith(outraMigration ? $"conflito em migration ({curta} e mais 1)" : "conflito em migration (1 arquivo(s))", pendencia);

        foreach (var _ in Enumerable.Range(0, 2)) Assert.False((await c.AvancarAsync()).Mudou);
        Assert.Single(c.Passos(), p => p.Fase == FaseDaAtualizacao.Parada);
        Assert.Equal(pendencia, await c.PendenciaNaEsteiraAsync());
        Assert.Equal(c.Head, Git(c, "rev-parse", "HEAD"));
        Assert.Empty(c.Rodadas);
    }

    // Numa operação permanente, a consulta mostra as 50 encerradas mais recentes; a PR entregue antes delas cuja atualização parou
    // à espera do dono continua no aviso, com o motivo, e as pendências são lidas numa consulta só.
    [Fact]
    public async Task PendenciaDaPrAntigaApareceAlemDasEncerradasMaisRecentes()
    {
        var quando = AutorizacaoPreviaDominioTests.Quando;
        var operacao = AutorizacaoPrevia.Permanente("@dante", Canal, Dono, new string('b', 64), [AutorizacaoPreviaDominioTests.Grupo],
            [CatalogoDeAcoes.AtualizarBranch.Nome],
            4, 2, quando);
        operacao.Confirmar(Canal, Dono, operacao.Hash, quando);
        var execucoes = new Dictionary<Guid, Execucao>();
        var eventos = new List<EventoDeOrquestracao>();
        var issues = new List<IssueDaEsteira>();
        for (var i = 0; i < 61; i++)
        {
            var execucao = new Execucao(i + 1, TipoDeExecucao.Tarefa, Canal, Dono, "{}", "x", quando, Guid.NewGuid());
            execucoes[execucao.Id] = execucao;
            var issue = new IssueDaEsteira(operacao, execucao, 100 + i, quando);
            issue.RegistrarPullRequest(600 + i, quando);
            issue.Entregar(quando.AddMinutes(i));
            issues.Add(issue);
        }
        // A mais antiga parou à espera do dono; outra, recente, também.
        eventos.Add(RegistroDaAtualizacaoDaPr.Evento(execucoes[issues[0].IdExecucao],
            new PassoRegistradoDaAtualizacao(FaseDaAtualizacao.Parada, 600) { Motivo = "conflito em migration (m.cs)" }, quando.AddDays(1)));
        eventos.Add(RegistroDaAtualizacaoDaPr.Evento(execucoes[issues[60].IdExecucao],
            new PassoRegistradoDaAtualizacao(FaseDaAtualizacao.Parada, 660) { Motivo = "limite" }, quando.AddDays(1)));
        var consultas = 0;
        T Nao<T>() where T : class => Falso<T>.Criar((m, _) => throw new NotSupportedException(m.Name)).Servico;
        var servico = new AutorizacoesPreviasAppService(
            Falso<IAutorizacaoPreviaRepository>.Criar((m, _) => m.Name is nameof(IAutorizacaoPreviaRepository.ListarDoDonoAsync)
                    or nameof(IAutorizacaoPreviaRepository.ListarEmVigorDoDonoAsync)
                ? Task.FromResult<IReadOnlyList<AutorizacaoPrevia>>([operacao]) : throw new NotSupportedException(m.Name)).Servico,
            Falso<IIssueDaEsteiraRepository>.Criar((m, _) => m.Name == nameof(IIssueDaEsteiraRepository.ListarDaAutorizacaoAsync)
                ? Task.FromResult<IReadOnlyList<IssueDaEsteira>>(issues.ToArray()) : throw new NotSupportedException(m.Name)).Servico,
            Falso<IExecucaoRepository>.Criar((m, argumentos) => m.Name == nameof(IExecucaoRepository.ObterPorIdAsync)
                ? Task.FromResult(execucoes.GetValueOrDefault((Guid)argumentos[0]!)) : throw new NotSupportedException(m.Name)).Servico,
            Nao<IPoliticasDaEsteira>(), Nao<Dante.Application.Grupos.ICadastroDeGruposAppService>(), Nao<IRoteiroDaExecucaoRepository>(),
            Nao<IAprovacaoDeAcaoRepository>(), Nao<IEventoDaAutorizacaoRepository>(), Nao<IFilaDeTrabalho>(), Nao<IUnitOfWorkDaOrquestracao>(),
            eventosDaExecucao: Falso<IEventoDeOrquestracaoRepository>.Criar((m, argumentos) =>
            {
                if (m.Name != nameof(IEventoDeOrquestracaoRepository.ConsultarDoTipoAsync)) throw new NotSupportedException(m.Name);
                consultas++;
                var ids = (IReadOnlyCollection<Guid>)argumentos[0]!;
                return Task.FromResult<IReadOnlyList<EventoDeOrquestracao>>(eventos
                    .Where(e => e.IdExecucao is { } id && ids.Contains(id) && e.Tipo == (TipoDeEventoDeOrquestracao)argumentos[1]!).ToArray());
            }).Servico);

        var assumidas = Assert.Single(await servico.ListarAsync(new ProprietarioDaExecucao(Canal, Dono))).IssuesAssumidas;
        Assert.Equal(51, assumidas.Count);
        Assert.Equal("conflito em migration (m.cs)", Assert.Single(assumidas, i => i.Issue == 100).PendenciaDaPr);
        Assert.Equal("limite", Assert.Single(assumidas, i => i.Issue == 160).PendenciaDaPr);
        Assert.DoesNotContain(assumidas, i => i.Issue is > 100 and < 111);
        Assert.Equal(2, assumidas.Count(i => i.PendenciaDaPr is not null));
        Assert.Equal(1, consultas);
    }

    // O caminho de sucesso da revisão pelo Worker, com a sessão confinada (sem o Git): o revisor recebe no pedido as diferenças
    // reais do merge, inclusive o que a resolução acrescentou e removeu fora do conflito, e registra o veredito pela ferramenta; o
    // merge resolvido é gravado e publicado.
    [Fact]
    public async Task RevisaoPeloWorkerSemGitRecebeAsDiferencasEAprovaAteAPublicacao()
    {
        var c = await CenarioAsync("codigo.txt", "da PR\n", "antigo.txt", "da PR, removido na resolução\n");
        c.CommitNaPrincipal("codigo.txt", "da principal\n", "README.md", "# lado da principal\n");
        c.AlemDosConflitos.Add(("novo/auxiliar.txt", "acrescentado na resolução\n"));
        c.AlemDosConflitos.Add(("antigo.txt", null));

        var hash = new string('e', 64);
        var revisor = new VersaoDoAgenteDto
        {
            Id = Guid.NewGuid(), Numero = 1, HashDaConfiguracao = hash,
            Configuracao = new ConfiguracaoDoAgente(AgentKind.Codex, AgentPermissionProfile.Plan, AgentPermissionProfile.Plan, false,
                capacidades: [CapacidadeDoAgente.Revisar], repositorios: ["*"])
        };
        var roteiro = new RoteiroDaExecucaoDto
        {
            IdExecucao = c.Issue.IdExecucao, Codigo = "E7", Canal = Canal, IdDoUsuarioNoCanal = Dono, NomeDoGrupo = "eng",
            NumeroDaVersaoDoGrupo = 1,
            Passos = [new PassoDoRoteiro(TipoDePassoDoRoteiro.Implementar, "dev"), new PassoDoRoteiro(TipoDePassoDoRoteiro.Revisar, "rev")],
            Participantes = [new ParticipanteDaExecucaoDto("dev", "claude-dev", Guid.NewGuid(), 1, hash, true, null),
                new ParticipanteDaExecucaoDto("rev", "codex-rev", revisor.Id, 1, hash, false, null)]
        };
        var roteiros = Falso<IRoteirosAppService>.Criar((m, argumentos) => m.Name switch
        {
            nameof(IRoteirosAppService.ObterAsync) => Task.FromResult<RoteiroDaExecucaoDto?>(roteiro),
            nameof(IRoteirosAppService.ConferirIntegridadeAsync) => Task.FromResult<string?>(null),
            nameof(IRoteirosAppService.ObterVersaoDoParticipanteAsync) => Task.FromResult((string)argumentos[1]! == "rev" ? revisor
                : throw new InvalidOperationException("só o revisor abre sessão aqui")),
            _ => throw new NotSupportedException(m.Name)
        });
        var catalogo = Falso<ICadastroDeAgentesAppService>.Criar((m, _) =>
            m.Name == nameof(ICadastroDeAgentesAppService.ConferirVersaoNoCatalogoAsync) ? Task.CompletedTask : throw new NotSupportedException(m.Name));
        await using var provider = new ServiceCollection()
            .AddSingleton(Falso<IIssueDaEsteiraRepository>.Criar((m, _) => m.Name == nameof(IIssueDaEsteiraRepository.ObterDaExecucaoAsync)
                ? Task.FromResult<IssueDaEsteira?>(c.Issue) : throw new NotSupportedException(m.Name)).Servico)
            .AddSingleton(Falso<IAutorizacaoPreviaRepository>.Criar((m, _) => m.Name == nameof(IAutorizacaoPreviaRepository.LerAtualAsync)
                ? Task.FromResult<AutorizacaoPrevia?>(c.AutorizacaoDaIssue) : throw new NotSupportedException(m.Name)).Servico)
            .AddSingleton(Falso<IFilaDeTrabalho>.Criar((m, _) => m.Name == "get_Agora" ? c.Agora : throw new NotSupportedException(m.Name)).Servico)
            .AddSingleton(roteiros.Servico).AddSingleton(catalogo.Servico).BuildServiceProvider();
        var drivers = new FakeSessionDriverFactory();
        var ferramentas = new FerramentasDaRevisao();
        await using var sessoes = new SessionRegistry(drivers, NullLogger<SessionRegistry>.Instance, toolServers: ferramentas);
        var worker = new AgentesDaAtualizacaoDaPrNoRoteiro(provider.GetRequiredService<IServiceScopeFactory>(), () => sessoes,
            NullLogger<AgentesDaAtualizacaoDaPrNoRoteiro>.Instance);
        string? prompt = null;
        c.Revisor = async pedido =>
        {
            // O revisor simulado só tem o prompt e a worktree: as comparações vêm do pedido. Lido o turno, ele registra o veredito
            // pelo destino da ferramenta e termina o turno.
            var revisao = worker.RevisarAsync(pedido);
            var driver = await EsperarAsync(() => drivers.Created.FirstOrDefault(d => d.TurnInputs.Count > 0));
            prompt = driver.TurnInputs[0].Text;
            Assert.True(driver.StartOptions!.LeituraConfinada);
            ferramentas.Destino!.Entregar(new VereditoInformadoDto(VereditoDeRevisao.Aprovado, "os dois lados estão na resolução", []));
            driver.Emit(new TurnCompletedEvent(AgentTurnOutcome.Completed));
            return await revisao;
        };

        var passos = await c.AteParar();
        Assert.Equal([TipoDePassoDaAtualizacao.Integrar, TipoDePassoDaAtualizacao.CorrigirConflito, TipoDePassoDaAtualizacao.Validar,
            TipoDePassoDaAtualizacao.Revisar, TipoDePassoDaAtualizacao.Concluir, TipoDePassoDaAtualizacao.Publicar,
            TipoDePassoDaAtualizacao.Publicar], passos);
        Assert.NotNull(prompt);
        Assert.Contains("fora do seu sandbox", prompt);
        // As mudanças da resolução fora do conflito, o lado da principal e o da PR, todos no texto que o revisor recebeu.
        Assert.Contains("+acrescentado na resolução", prompt);
        Assert.Contains("-da PR, removido na resolução", prompt);
        Assert.Contains("\"D antigo.txt\"", prompt);
        Assert.Contains("+# lado da principal", prompt);
        Assert.Contains("+da PR", prompt);
        Assert.Equal(Git(c, "rev-parse", "HEAD"), c.Remoto);
        Assert.Equal("acrescentado na resolução", Git(c, "show", "HEAD:novo/auxiliar.txt"));
        Assert.True(c.Passos().Single(p => p.Fase == FaseDaAtualizacao.Revisada).Aprovada);
    }

    // O caminho de sucesso da rodada pelo Worker: o participante congelado que corrigiria no roteiro abre uma única sessão de
    // escrita confinada, com a worktree da execução como diretório de trabalho e única raiz gravável (o checkout principal
    // declarado não confiável, sem ferramentas), recebe a lista dos conflitos, escreve a resolução e a sessão é encerrada antes
    // da validação.
    [Fact]
    public async Task RodadaPeloWorkerAbreUmaSessaoDeEscritaConfinadaNaWorktreeEEncerraAntesDaValidacao()
    {
        var c = await CenarioAsync();
        c.CommitNaPrincipal("codigo.txt", "da principal\n");
        var implementador = Versao(AgentKind.Codex, escreve: true);
        var (worker, drivers, versoes) = WorkerDaAtualizacao(c, implementador, Versao(AgentKind.Codex, escreve: false));
        string? prompt = null;
        c.Implementador = async pedido =>
        {
            var rodada = worker.ResolverConflitoAsync(pedido);
            var driver = await EsperarAsync(() => drivers.Created.FirstOrDefault(d => d.TurnInputs.Count > 0));
            prompt = driver.TurnInputs[0].Text;
            // O "agente" escreve só onde a sessão foi aberta: a worktree da execução.
            foreach (var arquivo in pedido.Arquivos)
                File.WriteAllText(Path.Combine(driver.StartOptions!.WorkingDirectory, arquivo), "da PR e da principal\n");
            Assert.DoesNotContain("close", driver.Calls);
            driver.Emit(new TurnCompletedEvent(AgentTurnOutcome.Completed));
            return await rodada;
        };
        var encerradaAntesDaValidacao = new List<bool>();
        c.DuranteAValidacao = () => encerradaAntesDaValidacao.Add(drivers.Created.All(d => d.Calls.Contains("close")));

        var passos = await c.AteParar();

        Assert.Equal([TipoDePassoDaAtualizacao.Integrar, TipoDePassoDaAtualizacao.CorrigirConflito, TipoDePassoDaAtualizacao.Validar,
            TipoDePassoDaAtualizacao.Revisar, TipoDePassoDaAtualizacao.Concluir, TipoDePassoDaAtualizacao.Publicar,
            TipoDePassoDaAtualizacao.Publicar], passos);
        var sessao = Assert.Single(drivers.Created);
        var opcoes = sessao.StartOptions!;
        Assert.Equal(c.Worktree.Caminho, opcoes.WorkingDirectory);
        Assert.True(opcoes.EscritaConfinada);
        Assert.False(opcoes.LeituraConfinada);
        Assert.Equal(implementador.Configuracao.PerfilPadrao, opcoes.Profile);
        Assert.Equal([c.Worktree.CaminhoDoRepositorio], opcoes.ProjetosNaoConfiaveis);
        Assert.Empty(opcoes.AdditionalDirectories ?? []);
        Assert.Empty(opcoes.ToolServers ?? []);
        Assert.Single(sessao.TurnInputs);
        Assert.Contains("close", sessao.Calls);
        // A versão aberta é a do participante congelado que corrige no roteiro, e só ela.
        Assert.Equal(["dev"], versoes);
        Assert.NotNull(prompt);
        Assert.Contains("em 1 arquivo(s)", prompt);
        Assert.Contains("[\"codigo.txt\"]", prompt);
        Assert.Contains(c.Head, prompt);
        Assert.Equal([true], encerradaAntesDaValidacao);
        Assert.Equal("da PR e da principal", Git(c, "show", "HEAD:codigo.txt"));
        Assert.Equal(Git(c, "rev-parse", "HEAD"), c.Remoto);
    }

    // Implementador cujo driver não tem confinamento de escrita neste Worker: nem a condução do Worker nem a chamada direta da
    // rodada abrem sessão; a rodada não é gasta e o conflito fica na worktree como estava.
    [Fact]
    public async Task RodadaPeloWorkerComDriverSemConfinamentoRecusaAntesDeAbrirSessao()
    {
        var c = await CenarioAsync();
        c.CommitNaPrincipal("codigo.txt", "da principal\n");
        var (worker, drivers, _) = WorkerDaAtualizacao(c, Versao(AgentKind.Claude, escreve: true), Versao(AgentKind.Codex, escreve: false));
        c.Conducao = worker.Conducao();
        Assert.Equal(TipoDePassoDaAtualizacao.Integrar, (await c.AvancarAsync()).Passo);
        var conflito = File.ReadAllText(Path.Combine(c.Worktree.Caminho, "codigo.txt"));
        Assert.Contains("<<<<<<<", conflito);

        var recusa = await c.AvancarAsync();
        Assert.Equal((TipoDePassoDaAtualizacao.Nada, false), (recusa.Passo, recusa.Mudou));
        Assert.Contains(ConfinamentoDeEscrita.RecusaDoClaude, recusa.Motivo);
        var direta = await worker.ResolverConflitoAsync(new PedidoDeResolucaoDeConflitoDto(c.Issue.IdExecucao, c.Worktree, Pr, c.Head,
            RepositorioGitDeTeste.Git(c.Repositorio, "rev-parse", "main"), ["codigo.txt"]));
        Assert.False(direta.Iniciada);
        Assert.Equal(ConfinamentoDeEscrita.RecusaDoClaude, direta.Falha);

        Assert.Empty(drivers.Created);
        Assert.Empty(c.Rodadas);
        Assert.DoesNotContain(c.Passos(), p => p.Fase == FaseDaAtualizacao.RodadaIniciada);
        Assert.Equal(conflito, File.ReadAllText(Path.Combine(c.Worktree.Caminho, "codigo.txt")));
    }

    // O dono revoga a autorização enquanto a rodada do Worker espera a leitura da cota da conta (depois do preparo, do catálogo e
    // da vaga do projeto): a autorização é lida de novo antes de abrir a sessão, nenhum driver abre, a rodada de escrita não é
    // gasta e o conflito fica como estava. Restaurada a autorização, a mesma rodada volta e abre a única sessão.
    [Fact]
    public async Task RevogacaoDuranteAEsperaPelaCotaNaoAbreARodadaNemAGasta()
    {
        var c = await CenarioAsync();
        c.CommitNaPrincipal("codigo.txt", "da principal\n");
        var cotas = new CotaQueEspera();
        var (worker, drivers, _) = WorkerDaAtualizacao(c, Versao(AgentKind.Codex, escreve: true), Versao(AgentKind.Codex, escreve: false),
            Contas(cotas));
        c.Conducao = worker.Conducao();
        Assert.Equal(TipoDePassoDaAtualizacao.Integrar, (await c.AvancarAsync()).Passo);
        var conflito = File.ReadAllText(Path.Combine(c.Worktree.Caminho, "codigo.txt"));

        var passo = c.AvancarAsync();
        await cotas.Lendo.Task.WaitAsync(TimeSpan.FromSeconds(30));
        c.Revogada = true;
        cotas.Liberar.SetResult();
        var recusa = await passo.WaitAsync(TimeSpan.FromSeconds(60));

        Assert.Equal((TipoDePassoDaAtualizacao.CorrigirConflito, false), (recusa.Passo, recusa.Mudou));
        Assert.StartsWith("recusado:", recusa.Motivo);
        Assert.Contains("não cobre a atualização da PR", recusa.Motivo);
        Assert.Empty(drivers.Created);
        Assert.Equal(conflito, File.ReadAllText(Path.Combine(c.Worktree.Caminho, "codigo.txt")));
        Assert.Equal(false, c.Passos().Last(p => p.Fase == FaseDaAtualizacao.RodadaConcluida).Iniciada);
        Assert.Equal(1, cotas.Leituras);

        // A rodada não foi gasta: com a autorização de volta, ela abre a sessão de escrita, uma vez.
        c.Revogada = false;
        var rodada = c.AvancarAsync();
        var driver = await EsperarAsync(() => drivers.Created.FirstOrDefault(d => d.TurnInputs.Count > 0));
        File.WriteAllText(Path.Combine(driver.StartOptions!.WorkingDirectory, "codigo.txt"), "da PR e da principal\n");
        driver.Emit(new TurnCompletedEvent(AgentTurnOutcome.Completed));
        Assert.Equal((TipoDePassoDaAtualizacao.CorrigirConflito, true), ((await rodada).Passo, (await rodada).Mudou));
        Assert.True(Assert.Single(drivers.Created).StartOptions!.EscritaConfinada);
    }

    // O mesmo na revisão: revogada enquanto o revisor espera a cota, a sessão de leitura não abre e não há veredito; nada é
    // concluído nem publicado com a autorização revogada.
    [Fact]
    public async Task RevogacaoDuranteAEsperaPelaCotaNaoAbreARevisao()
    {
        var c = await CenarioAsync();
        c.CommitNaPrincipal("codigo.txt", "da principal\n");
        var cotas = new CotaQueEspera();
        var (worker, drivers, _) = WorkerDaAtualizacao(c, Versao(AgentKind.Codex, escreve: true), Versao(AgentKind.Codex, escreve: false),
            Contas(cotas));
        RevisaoDaAtualizacaoDto? resultado = null;
        c.Revisor = async pedido =>
        {
            var revisao = worker.RevisarAsync(pedido);
            await cotas.Lendo.Task.WaitAsync(TimeSpan.FromSeconds(30));
            c.Revogada = true;
            cotas.Liberar.SetResult();
            return resultado = await revisao.WaitAsync(TimeSpan.FromSeconds(60));
        };
        foreach (var esperado in new[] { TipoDePassoDaAtualizacao.Integrar, TipoDePassoDaAtualizacao.CorrigirConflito,
                     TipoDePassoDaAtualizacao.Validar, TipoDePassoDaAtualizacao.Revisar })
            Assert.Equal(esperado, (await c.AvancarAsync()).Passo);

        Assert.NotNull(resultado);
        Assert.False(resultado.Aprovada);
        Assert.Contains("não cobre a atualização da PR", resultado.Falha);
        Assert.Empty(drivers.Created);
        Assert.Equal(1, cotas.Leituras);
        Assert.DoesNotContain(c.Passos(), p => p.Fase == FaseDaAtualizacao.Revisada && p.Aprovada == true);
        Assert.Equal(c.Head, Git(c, "rev-parse", "HEAD"));
        Assert.Equal(c.Head, c.Remoto);
    }

    // A autorização ainda Ativa vence durante a última leitura do Worker, depois da espera pela cota: a vigência é avaliada com o
    // horário de depois da consulta, nenhuma sessão de escrita abre e a rodada não é gasta.
    [Fact]
    public async Task AutorizacaoQueVenceDuranteAUltimaLeituraNaoAbreARodadaNemAGasta()
    {
        var c = await CenarioAsync();
        c.CommitNaPrincipal("codigo.txt", "da principal\n");
        var cotas = new CotaQueEspera();
        var (worker, drivers, _) = WorkerDaAtualizacao(c, Versao(AgentKind.Codex, escreve: true), Versao(AgentKind.Codex, escreve: false),
            Contas(cotas));
        c.Conducao = worker.Conducao();
        Assert.Equal(TipoDePassoDaAtualizacao.Integrar, (await c.AvancarAsync()).Passo);
        var conflito = File.ReadAllText(Path.Combine(c.Worktree.Caminho, "codigo.txt"));

        var passo = c.AvancarAsync();
        await cotas.Lendo.Task.WaitAsync(TimeSpan.FromSeconds(30));
        c.VencerNaProximaLeitura = true;
        cotas.Liberar.SetResult();
        var recusa = await passo.WaitAsync(TimeSpan.FromSeconds(60));

        Assert.False(c.VencerNaProximaLeitura);
        Assert.Equal((TipoDePassoDaAtualizacao.CorrigirConflito, false), (recusa.Passo, recusa.Mudou));
        Assert.Contains("não cobre a atualização da PR", recusa.Motivo);
        Assert.Empty(drivers.Created);
        Assert.Equal(conflito, File.ReadAllText(Path.Combine(c.Worktree.Caminho, "codigo.txt")));
        Assert.Equal(false, c.Passos().Last(p => p.Fase == FaseDaAtualizacao.RodadaConcluida).Iniciada);
        Assert.Equal(1, cotas.Leituras);
    }

    // O mesmo na revisão: a autorização vence durante a última leitura do revisor, a sessão de leitura não abre, não há veredito
    // e nada é concluído nem publicado.
    [Fact]
    public async Task AutorizacaoQueVenceDuranteAUltimaLeituraNaoAbreARevisao()
    {
        var c = await CenarioAsync();
        c.CommitNaPrincipal("codigo.txt", "da principal\n");
        var cotas = new CotaQueEspera();
        var (worker, drivers, _) = WorkerDaAtualizacao(c, Versao(AgentKind.Codex, escreve: true), Versao(AgentKind.Codex, escreve: false),
            Contas(cotas));
        RevisaoDaAtualizacaoDto? resultado = null;
        c.Revisor = async pedido =>
        {
            var revisao = worker.RevisarAsync(pedido);
            await cotas.Lendo.Task.WaitAsync(TimeSpan.FromSeconds(30));
            c.VencerNaProximaLeitura = true;
            cotas.Liberar.SetResult();
            return resultado = await revisao.WaitAsync(TimeSpan.FromSeconds(60));
        };
        foreach (var esperado in new[] { TipoDePassoDaAtualizacao.Integrar, TipoDePassoDaAtualizacao.CorrigirConflito,
                     TipoDePassoDaAtualizacao.Validar, TipoDePassoDaAtualizacao.Revisar })
            Assert.Equal(esperado, (await c.AvancarAsync()).Passo);

        Assert.False(c.VencerNaProximaLeitura);
        Assert.NotNull(resultado);
        Assert.False(resultado.Aprovada);
        Assert.Contains("não cobre a atualização da PR", resultado.Falha);
        Assert.Empty(drivers.Created);
        Assert.Equal(1, cotas.Leituras);
        Assert.DoesNotContain(c.Passos(), p => p.Fase == FaseDaAtualizacao.Revisada && p.Aprovada == true);
        Assert.Equal(c.Head, Git(c, "rev-parse", "HEAD"));
        Assert.Equal(c.Head, c.Remoto);
    }

    private static ControleDeContas Contas(IUsageQuotaReader cotas) =>
        new(new Dictionary<AgentKind, OpcoesDaConta> { [AgentKind.Codex] = new(2), [AgentKind.Claude] = new(2) }, cotas);

    // A leitura da cota fica presa na primeira vez até o teste liberar (o ponto em que o Worker espera a conta); depois, disponível.
    private sealed class CotaQueEspera : IUsageQuotaReader
    {
        private int leituras;
        public int Leituras => Volatile.Read(ref leituras);
        public TaskCompletionSource Lendo { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Liberar { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<UsageReport> ReadAsync(AgentKind agent, CancellationToken cancellationToken = default)
        {
            if (Interlocked.Increment(ref leituras) == 1)
            {
                Lendo.SetResult();
                await Liberar.Task.WaitAsync(cancellationToken);
            }
            var agora = DateTimeOffset.UtcNow;
            return new UsageReport(agent, agora, QuotaMetric.Of(new QuotaWindow(10, agora.AddHours(2), TimeSpan.FromHours(5))),
                QuotaMetric.Of(new QuotaWindow(5, agora.AddDays(3), TimeSpan.FromDays(7))), []);
        }
    }

    private static VersaoDoAgenteDto Versao(AgentKind driver, bool escreve) => new()
    {
        Id = Guid.NewGuid(), Numero = 1, HashDaConfiguracao = new string('e', 64),
        Configuracao = escreve
            ? new ConfiguracaoDoAgente(driver, AgentPermissionProfile.Auto, AgentPermissionProfile.Auto, true,
                capacidades: [CapacidadeDoAgente.Implementar], repositorios: ["*"])
            : new ConfiguracaoDoAgente(driver, AgentPermissionProfile.Plan, AgentPermissionProfile.Plan, false,
                capacidades: [CapacidadeDoAgente.Revisar], repositorios: ["*"])
    };

    // O Worker com o roteiro congelado da execução (dev implementa, rev revisa), sessões de driver simulado e o confinamento
    // padrão do host (só o sandbox da própria CLI do Codex). Versoes: os papéis cuja versão foi aberta.
    private (AgentesDaAtualizacaoDaPrNoRoteiro Worker, FakeSessionDriverFactory Drivers, List<string> Versoes)
        WorkerDaAtualizacao(Cenario c, VersaoDoAgenteDto implementador, VersaoDoAgenteDto revisor, ControleDeContas? contas = null)
    {
        var hash = new string('e', 64);
        var roteiro = new RoteiroDaExecucaoDto
        {
            IdExecucao = c.Issue.IdExecucao, Codigo = "E7", Canal = Canal, IdDoUsuarioNoCanal = Dono, NomeDoGrupo = "eng",
            NumeroDaVersaoDoGrupo = 1,
            Passos = [new PassoDoRoteiro(TipoDePassoDoRoteiro.Implementar, "dev"), new PassoDoRoteiro(TipoDePassoDoRoteiro.Revisar, "rev")],
            Participantes = [new ParticipanteDaExecucaoDto("dev", "claude-dev", implementador.Id, 1, hash, true, null),
                new ParticipanteDaExecucaoDto("rev", "codex-rev", revisor.Id, 1, hash, false, null)]
        };
        var versoes = new List<string>();
        var roteiros = Falso<IRoteirosAppService>.Criar((m, argumentos) => m.Name switch
        {
            nameof(IRoteirosAppService.ObterAsync) => Task.FromResult<RoteiroDaExecucaoDto?>(roteiro),
            nameof(IRoteirosAppService.ConferirIntegridadeAsync) => Task.FromResult<string?>(null),
            nameof(IRoteirosAppService.ObterVersaoDoParticipanteAsync) => Task.FromResult(Registrar((string)argumentos[1]!)),
            _ => throw new NotSupportedException(m.Name)
        });
        VersaoDoAgenteDto Registrar(string papel)
        {
            lock (versoes) versoes.Add(papel);
            return papel == "dev" ? implementador : revisor;
        }
        var catalogo = Falso<ICadastroDeAgentesAppService>.Criar((m, _) =>
            m.Name == nameof(ICadastroDeAgentesAppService.ConferirVersaoNoCatalogoAsync) ? Task.CompletedTask : throw new NotSupportedException(m.Name));
        var provider = new ServiceCollection()
            .AddSingleton(Falso<IIssueDaEsteiraRepository>.Criar((m, _) => m.Name == nameof(IIssueDaEsteiraRepository.ObterDaExecucaoAsync)
                ? Task.FromResult<IssueDaEsteira?>(c.Issue) : throw new NotSupportedException(m.Name)).Servico)
            .AddSingleton(Falso<IAutorizacaoPreviaRepository>.Criar((m, _) => m.Name == nameof(IAutorizacaoPreviaRepository.LerAtualAsync)
                ? Task.FromResult<AutorizacaoPrevia?>(c.LerAutorizacaoNoWorker()) : throw new NotSupportedException(m.Name)).Servico)
            .AddSingleton(Falso<IFilaDeTrabalho>.Criar((m, _) => m.Name == "get_Agora" ? c.Agora : throw new NotSupportedException(m.Name)).Servico)
            .AddSingleton(roteiros.Servico).AddSingleton(catalogo.Servico).BuildServiceProvider();
        var drivers = new FakeSessionDriverFactory();
        var sessoes = new SessionRegistry(drivers, NullLogger<SessionRegistry>.Instance, toolServers: new FerramentasDaRevisao());
        descartaveis.Add(sessoes);
        descartaveis.Add(provider);
        return (new AgentesDaAtualizacaoDaPrNoRoteiro(provider.GetRequiredService<IServiceScopeFactory>(), () => sessoes,
            NullLogger<AgentesDaAtualizacaoDaPrNoRoteiro>.Instance, contas: contas), drivers, versoes);
    }

    private static async Task<T> EsperarAsync<T>(Func<T?> condicao) where T : class
    {
        for (var i = 0; i < 600; i++)
        {
            if (condicao() is { } valor) return valor;
            await Task.Delay(50);
        }
        throw new TimeoutException("a condição não aconteceu");
    }

    // O servidor de ferramentas do Worker, só no que importa aqui: o destino do veredito fixado no escopo da sessão de revisão.
    private sealed class FerramentasDaRevisao : IAgentToolServers
    {
        public DestinoDoVereditoDaAtualizacao? Destino { get; private set; }

        public Task<IReadOnlyList<AgentToolServer>> ForAsync(long ownerUserId, AgentKind agent, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<AgentToolServer>>([]);

        public Task<IReadOnlyList<AgentToolServer>> ForSessionAsync(string sessionId, SessionStartRequest request,
            CancellationToken cancellationToken = default)
        {
            Destino = request.RegisteredAgent?.EscopoDaRevisao?.Destino;
            return Task.FromResult<IReadOnlyList<AgentToolServer>>([]);
        }
    }

    // ---- cenário ----

    // A entrega publicada da PR: arquivos (caminho, conteúdo) aos pares.
    private async Task<Cenario> CenarioAsync(string arquivo = "codigo.txt", string conteudo = "da PR\n", params string[] mais)
    {
        var repo = temp.Criar("dante");
        var gerenciador = new GerenciadorDeWorktreesGit(new OpcoesDeWorktrees { Raiz = temp.RaizDasWorktrees }, new CatalogoFixo(repo));
        var w = await gerenciador.PlanejarAsync(repo, 7, "dev");
        await gerenciador.CriarOuAdotarAsync(w);
        string[] arquivos = [arquivo, conteudo, .. mais];
        for (var i = 0; i < arquivos.Length; i += 2)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(w.Caminho, arquivos[i]))!);
            File.WriteAllText(Path.Combine(w.Caminho, arquivos[i]), arquivos[i + 1]);
        }
        var hash = (await gerenciador.ResumirAlteracoesAsync(w, 0)).Hash;
        var head = Assert.IsType<DesfechoDoCommitDto.Commitado>(await gerenciador.CommitarAsync(w,
            new CommitDoArtefatoDto(w.ShaBase, hash, Autor, "entrega"))).Sha;
        return new Cenario(repo, w, gerenciador, head);
    }

    private static string Git(Cenario c, params string[] argumentos) => RepositorioGitDeTeste.Git(c.Worktree.Caminho, argumentos);

    private sealed class Cenario
    {
        private static readonly DateTimeOffset Inicio = AutorizacaoPreviaDominioTests.Quando.AddHours(1);
        private readonly RepositorioCadastrado repo;
        private readonly GerenciadorDeWorktreesGit gerenciador;
        private readonly AutorizacaoPrevia autorizacao;
        private readonly AutorizacaoPrevia semAtualizacao;
        private readonly AutorizacaoPrevia revogada;
        private readonly Execucao execucao;
        private readonly IssueDaEsteira issue;
        private readonly ReservaDeWorktree reserva;
        private readonly List<EventoDeOrquestracao> eventos = [];
        private DateTimeOffset agora = Inicio;

        public Cenario(RepositorioCadastrado repo, WorktreePlanejada worktree, GerenciadorDeWorktreesGit gerenciador, string head)
        {
            (this.repo, Worktree, this.gerenciador, Head, Remoto, HeadDaPr) = (repo, worktree, gerenciador, head, head, head);
            autorizacao = Autorizacao(AutorizacaoPrevia.AcoesAutorizaveis);
            semAtualizacao = Autorizacao(AutorizacaoPrevia.AcoesAutorizaveis.Where(a => a != CatalogoDeAcoes.AtualizarBranch.Nome));
            revogada = Autorizacao(AutorizacaoPrevia.AcoesAutorizaveis);
            revogada.Revogar(Canal, Dono, "o dono revogou", Inicio);
            execucao = new Execucao(7, TipoDeExecucao.Tarefa, Canal, Dono, "{}", "x", Inicio, Guid.NewGuid());
            var etapa = new EtapaDaExecucao(execucao, 1, TipoDeEtapa.TurnoDeAgente, true, PoliticaDeRetomada.ComConfirmacao, Inicio);
            reserva = new ReservaDeWorktree(execucao, etapa, worktree.Alias, true, worktree.CaminhoDoRepositorio, worktree.Caminho,
                worktree.Branch, worktree.ShaBase, "host", Inicio);
            reserva.MarcarPronta(Inicio);
            reserva.Liberar(Inicio);
            issue = new IssueDaEsteira(autorizacao, execucao, 7, Inicio);
            issue.RegistrarPullRequest(Pr, Inicio);
            issue.Entregar(Inicio);
            Ledger.Add(Executada(CatalogoDeAcoes.PublicarBranch, new()
            {
                ["arquivos"] = "1", ["base"] = worktree.ShaBase, ["base_branch"] = "main", ["branch"] = worktree.Branch,
                ["commit"] = head, ["commits"] = "1", ["issue"] = "7", ["repositorio_id"] = "42"
            }));
            Ledger.Add(Executada(CatalogoDeAcoes.AbrirPullRequest, new()
            {
                ["base_branch"] = "main", ["branch"] = worktree.Branch, ["commit"] = head, ["corpo"] = "Closes #7", ["issue"] = "7",
                ["issue_id"] = "7007", ["repositorio_id"] = "42", ["titulo"] = "Tarefa 7"
            }, ProvaDaAbertura.Criada(Pr, worktree.Branch, "main")));
        }

        public WorktreePlanejada Worktree { get; }
        public string Head { get; }
        public string Remoto { get; set; }
        public string HeadDaPr { get; set; }
        public List<AprovacaoDeAcao> Ledger { get; } = [];
        public List<string> Validacoes { get; } = [];
        public List<PedidoDeResolucaoDeConflitoDto> Rodadas { get; } = [];
        public List<PedidoDeRevisaoDaAtualizacaoDto> Revisoes { get; } = [];
        public bool AprovarRevisao { get; set; } = true;
        public bool CairNaRodada { get; set; }
        // O dono revogou a autorização no banco; a entidade já lida antes da trava continua ativa.
        public bool Revogada { get; set; }
        public string? RodadaFalha { get; set; }
        public string? RodadaNaoInicia { get; set; }
        public string? RevisaoSemVeredito { get; set; }
        public TaskCompletionSource? Escrevendo { get; set; }
        public TaskCompletionSource EscritaComecou { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Action? DuranteAValidacao { get; set; }
        // Antes de a próxima chamada tentar a trava da PR (uma vez): o ponto em que uma chamada fica suspensa enquanto outra anda.
        public Func<Task>? AntesDaTrava { get; set; }
        // A próxima atualização da branch executada fica Incerta, embora o push tenha acontecido (o remoto a mostra).
        public bool PublicacaoIncerta { get; set; }
        // O que o implementador escreve além dos conflitos (caminho relativo à worktree; conteúdo nulo remove).
        public List<(string Caminho, string? Conteudo)> AlemDosConflitos { get; } = [];
        // A revisão por outro condutor (o Worker de verdade, com sessões); nula, o revisor simulado aprova ou recusa.
        public Func<PedidoDeRevisaoDaAtualizacaoDto, Task<RevisaoDaAtualizacaoDto>>? Revisor { get; set; }
        // A rodada por outro condutor (o Worker de verdade, com sessões); nula, o implementador simulado resolve.
        public Func<PedidoDeResolucaoDeConflitoDto, Task<ResultadoDaRodadaDto>>? Implementador { get; set; }
        // A condução inteira de outro (o Worker de verdade): impedimento, rodada e revisão dele.
        public AgentesDaAtualizacaoDaPr? Conducao { get; set; }
        public IssueDaEsteira Issue => issue;
        public AutorizacaoPrevia AutorizacaoDaIssue => autorizacao;
        // A autorização como o banco a mostra agora: revogada depois que o teste marca Revogada.
        public AutorizacaoPrevia AutorizacaoAtual => Revogada ? revogada : autorizacao;
        public DateTimeOffset Agora => agora;
        // A próxima leitura da autorização pelo Worker devolve a autorização ainda Ativa, mas o relógio chega ao seu ValidaAte
        // enquanto o banco responde (uma vez).
        public bool VencerNaProximaLeitura { get; set; }

        public AutorizacaoPrevia LerAutorizacaoNoWorker()
        {
            var atual = AutorizacaoAtual;
            if (VencerNaProximaLeitura)
            {
                VencerNaProximaLeitura = false;
                Assert.True(atual.Cobre(CatalogoDeAcoes.AtualizarBranch.Nome, atual.Alias, agora));
                agora = atual.ValidaAte!.Value;
            }
            return atual;
        }
        public List<IReadOnlyDictionary<string, string>> Arvores { get; } = [];
        public string Repositorio => repo.Caminho;
        public SituacaoDaValidacao Situacao { get; set; } = SituacaoDaValidacao.Aprovada;
        public string? Falta { get; set; }
        public string UltimoMotivo { get; private set; } = "";

        // Arquivos (caminho, conteúdo) aos pares.
        public string CommitNaPrincipal(params string[] arquivos)
        {
            for (var i = 0; i < arquivos.Length; i += 2)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(repo.Caminho, arquivos[i]))!);
                File.WriteAllText(Path.Combine(repo.Caminho, arquivos[i]), arquivos[i + 1]);
            }
            RepositorioGitDeTeste.Git(repo.Caminho, "add", "-A");
            RepositorioGitDeTeste.Git(repo.Caminho, "-c", "user.name=pessoa", "-c", "user.email=p@example.com", "commit", "-q",
                "-m", "merge de outra PR");
            return RepositorioGitDeTeste.Git(repo.Caminho, "rev-parse", "HEAD");
        }

        public IReadOnlyList<PassoRegistradoDaAtualizacao> Passos() => RegistroDaAtualizacaoDaPr.Ler(eventos, Pr);

        public IReadOnlyList<EventoDeOrquestracao> Eventos() => eventos.ToArray();

        // A Issue entregue como a consulta das autorizações do dono a mostra, lida dos mesmos eventos.
        public async Task<string?> PendenciaNaEsteiraAsync()
        {
            T Nao<T>() where T : class => Falso<T>.Criar((m, _) => throw new NotSupportedException(m.Name)).Servico;
            // A consulta soma às recentes as em vigor do dono (#497, AD-163).
            var autorizacoes = Falso<IAutorizacaoPreviaRepository>.Criar((m, _) => m.Name is nameof(IAutorizacaoPreviaRepository.ListarDoDonoAsync)
                    or nameof(IAutorizacaoPreviaRepository.ListarEmVigorDoDonoAsync)
                ? Task.FromResult<IReadOnlyList<AutorizacaoPrevia>>([autorizacao]) : throw new NotSupportedException(m.Name));
            var issues = Falso<IIssueDaEsteiraRepository>.Criar((m, _) => m.Name == nameof(IIssueDaEsteiraRepository.ListarDaAutorizacaoAsync)
                ? Task.FromResult<IReadOnlyList<IssueDaEsteira>>([issue]) : throw new NotSupportedException(m.Name));
            var execucoes = Falso<IExecucaoRepository>.Criar((m, _) => m.Name == nameof(IExecucaoRepository.ObterPorIdAsync)
                ? Task.FromResult<Execucao?>(execucao) : throw new NotSupportedException(m.Name));
            var lidos = Falso<IEventoDeOrquestracaoRepository>.Criar((m, argumentos) =>
                m.Name == nameof(IEventoDeOrquestracaoRepository.ConsultarDoTipoAsync)
                    ? Task.FromResult<IReadOnlyList<EventoDeOrquestracao>>(eventos.Where(e =>
                        e.IdExecucao is { } id && ((IReadOnlyCollection<Guid>)argumentos[0]!).Contains(id) && e.Tipo == (TipoDeEventoDeOrquestracao)argumentos[1]!)
                        .ToArray())
                    : throw new NotSupportedException(m.Name));
            var servico = new AutorizacoesPreviasAppService(autorizacoes.Servico, issues.Servico, execucoes.Servico, Nao<IPoliticasDaEsteira>(),
                Nao<Dante.Application.Grupos.ICadastroDeGruposAppService>(), Nao<IRoteiroDaExecucaoRepository>(), Nao<IAprovacaoDeAcaoRepository>(),
                Nao<IEventoDaAutorizacaoRepository>(), Nao<IFilaDeTrabalho>(), Nao<IUnitOfWorkDaOrquestracao>(), eventosDaExecucao: lidos.Servico);
            var lista = await servico.ListarAsync(new ProprietarioDaExecucao(Canal, Dono));
            return Assert.Single(Assert.Single(lista).IssuesAssumidas).PendenciaDaPr;
        }

        // Passos até a esteira não mudar mais nada (no máximo 20).
        public async Task<List<TipoDePassoDaAtualizacao>> AteParar()
        {
            var passos = new List<TipoDePassoDaAtualizacao>();
            for (var i = 0; i < 20; i++)
            {
                var avanco = await AvancarAsync();
                if (!avanco.Mudou) return passos;
                passos.Add(avanco.Passo);
                if (avanco.Passo == TipoDePassoDaAtualizacao.ChamarPessoa) return passos;
            }
            throw new InvalidOperationException("a atualização não parou");
        }

        // Um serviço novo a cada passo: nada passa de uma chamada para a outra fora do que foi gravado.
        public async Task<AvancoDaAtualizacaoDto> AvancarAsync()
        {
            agora = agora.AddMinutes(1);
            var servico = Servico();
            // Sem condução: "agentes" passa nulo; "agentes-indisponiveis" é o host sem sessões, pela sobrecarga sem agentes.
            var avanco = Falta == "agentes-indisponiveis" ? await servico.AvancarAsync(issue.Id)
                : await servico.AvancarAsync(issue.Id, Falta == "agentes" ? null : Conducao ?? Agentes());
            UltimoMotivo = avanco.Motivo;
            return avanco;
        }

        private AtualizacaoDaPrAppService Servico()
        {
            var principal = RepositorioGitDeTeste.Git(repo.Caminho, "rev-parse", "main");
            var repositorio = new RepositorioDeCodigo("@dante", "dono/dante", 42, MutacoesDeCodigoGitHubTests.Conexao);
            var issues = Falso<IIssueDaEsteiraRepository>.Criar((m, _) => m.Name == nameof(IIssueDaEsteiraRepository.ObterPorIdAsync)
                ? Task.FromResult<IssueDaEsteira?>(issue) : throw new NotSupportedException(m.Name));
            // ObterPorIdAsync é a entidade rastreada, lida antes da trava (não muda com a revogação); LerAtualAsync é o banco agora.
            var autorizacoes = Falso<IAutorizacaoPreviaRepository>.Criar((m, _) => m.Name switch
            {
                nameof(IAutorizacaoPreviaRepository.ObterPorIdAsync) =>
                    Task.FromResult<AutorizacaoPrevia?>(Falta == "autorizacao" ? semAtualizacao : autorizacao),
                nameof(IAutorizacaoPreviaRepository.LerAtualAsync) =>
                    Task.FromResult<AutorizacaoPrevia?>(Falta == "autorizacao" ? semAtualizacao : Revogada ? revogada : autorizacao),
                _ => throw new NotSupportedException(m.Name)
            });
            var execucoes = Falso<IExecucaoRepository>.Criar((m, _) => m.Name == nameof(IExecucaoRepository.ObterPorIdAsync)
                ? Task.FromResult<Execucao?>(execucao) : throw new NotSupportedException(m.Name));
            var aprovacoes = Falso<IAprovacaoDeAcaoRepository>.Criar((m, argumentos) => m.Name switch
            {
                nameof(IAprovacaoDeAcaoRepository.ListarDaExecucaoAsync) => Task.FromResult<IReadOnlyList<AprovacaoDeAcao>>(Ledger.ToArray()),
                nameof(IAprovacaoDeAcaoRepository.ObterPorIdAsync) => Task.FromResult(Ledger.FirstOrDefault(a => a.Id == (Guid)argumentos[0]!)),
                _ => throw new NotSupportedException(m.Name)
            });
            var reservas = Falso<IReservaDeWorktreeRepository>.Criar((m, _) => m.Name == nameof(IReservaDeWorktreeRepository.ListarDaExecucaoAsync)
                ? Task.FromResult<IReadOnlyList<ReservaDeWorktree>>(Falta == "worktree" ? [] : [reserva]) : throw new NotSupportedException(m.Name));
            var repositorioDeEventos = Falso<IEventoDeOrquestracaoRepository>.Criar((m, argumentos) =>
            {
                switch (m.Name)
                {
                    case nameof(IEventoDeOrquestracaoRepository.ListarDaExecucaoAsync):
                        return Task.FromResult<IReadOnlyList<EventoDeOrquestracao>>(eventos.ToArray());
                    case nameof(IEventoDeOrquestracaoRepository.AdicionarAsync):
                        eventos.Add((EventoDeOrquestracao)argumentos[0]!);
                        return Task.CompletedTask;
                    default:
                        throw new NotSupportedException(m.Name);
                }
            });
            var fila = Falso<IFilaDeTrabalho>.Criar((m, _) => m.Name == "get_Agora" ? agora : throw new NotSupportedException(m.Name));
            var unidade = Falso<IUnitOfWorkDaOrquestracao>.Criar((m, _) => m.Name == nameof(IUnitOfWorkDaOrquestracao.SalvarAlteracoesAsync)
                ? Task.CompletedTask : throw new NotSupportedException(m.Name));
            var repositorios = Falso<IRepositoriosDeCodigo>.Criar((m, _) => m.Name == nameof(IRepositoriosDeCodigo.Resolver)
                ? new RepositorioDeCodigo("@dante", "dono/dante", null, MutacoesDeCodigoGitHubTests.Conexao) : throw new NotSupportedException(m.Name));
            var provedor = Falso<IProvedorDeCodigo>.Criar((m, _) => m.Name switch
            {
                nameof(IProvedorDeCodigo.ObterRepositorioAsync) =>
                    Task.FromResult(new RepositorioNoProvedorDto(repositorio, "main", principal, agora)),
                nameof(IProvedorDeCodigo.ObterPullRequestAsync) => Task.FromResult(new PullRequestDeCodigoDto(repositorio, Pr, 5000,
                    EstadoDoPullRequestDeCodigo.Aberto, false, HeadDaPr, Worktree.Branch, false, principal, "main", "Tarefa 7", [], null,
                    agora, new Uri($"https://github.com/dono/dante/pull/{Pr}"))),
                nameof(IProvedorDeCodigo.ObterShaDaBranchAsync) => Task.FromResult<string?>(Remoto),
                _ => throw new NotSupportedException(m.Name)
            });
            var mutacoes = Falso<IMutacoesDeCodigoAppService>.Criar((m, argumentos) =>
            {
                switch (m.Name)
                {
                    case nameof(IMutacoesDeCodigoAppService.SolicitarAtualizacaoAsync):
                        Ledger.Add(Pedida(CatalogoDeAcoes.AtualizarBranch, new()
                        {
                            ["arquivos"] = "1", ["base"] = Worktree.ShaBase, ["base_branch"] = "main", ["branch"] = Worktree.Branch,
                            ["commit"] = RepositorioGitDeTeste.Git(Worktree.Caminho, "rev-parse", "HEAD"), ["commits"] = "1",
                            ["head"] = Remoto, ["issue"] = "7", ["pull_request"] = "500", ["pull_request_id"] = "5000",
                            ["repositorio_id"] = "42"
                        }));
                        return Task.FromResult<PedidoDeAcaoDto>(null!);
                    case nameof(IMutacoesDeCodigoAppService.EfeitoConfirmadoAsync):
                        // O provedor confirma o efeito quando a branch remota está no commit do avanço.
                        return Task.FromResult<bool?>(PayloadDaAcao.Parametro(((AprovacaoDeAcao)argumentos[0]!).Payload, "commit") == Remoto);
                    default:
                        throw new NotSupportedException(m.Name);
                }
            });
            var gateway = Falso<IAprovacoesDeAcaoAppService>.Criar((m, argumentos) =>
            {
                if (m.Name != nameof(IAprovacoesDeAcaoAppService.AprovarPorAutorizacaoPreviaAsync)) throw new NotSupportedException(m.Name);
                var aprovacao = Ledger.Single(a => a.Id == (Guid)argumentos[0]!);
                aprovacao.Aprovar(Canal, Dono, aprovacao.Hash, agora);
                return Task.FromResult(new DecisaoDeAcaoDto(DesfechoDaDecisaoDeAcao.Aprovada, null));
            });
            // A execução da atualização aprovada: o push que a branch e a PR passam a mostrar.
            var consumidor = Falso<IConsumidorDeAcoesAprovadas>.Criar((m, argumentos) =>
            {
                if (m.Name != nameof(IConsumidorDeAcoesAprovadas.ExecutarAsync)) throw new NotSupportedException(m.Name);
                var aprovacao = Ledger.Single(a => a.Id == (Guid)argumentos[1]!);
                var payload = PayloadDaAcao.Montar(CatalogoDeAcoes.AtualizarBranch, execucao.Id, null, "@dante",
                    MutacoesDeCodigoAppService.Capacidades(CatalogoDeAcoes.AtualizarBranch), SolicitanteDaAcao.Dono(Canal, Dono),
                    JsonDocument.Parse(aprovacao.Payload).RootElement.GetProperty("parametros").GetRawText());
                aprovacao.IniciarExecucao(payload, agora);
                Remoto = HeadDaPr = PayloadDaAcao.Parametro(aprovacao.Payload, "commit")!;
                if (PublicacaoIncerta)
                {
                    // O push aconteceu, mas a resposta se perdeu: o registro fica Incerto.
                    PublicacaoIncerta = false;
                    aprovacao.MarcarIncerta("sem resposta do push", null, agora);
                    return Task.FromResult<ExecucaoDeAcaoDto?>(new ExecucaoDeAcaoDto(ResultadoDaExecucaoDeAcao.Incerta, null));
                }
                aprovacao.Concluir("avançada", agora);
                return Task.FromResult<ExecucaoDeAcaoDto?>(new ExecucaoDeAcaoDto(ResultadoDaExecucaoDeAcao.Executada, null));
            });
            // A validação da AD-98 recebe a árvore exata e o hash lidos juntos: o que ela "compila" é o conteúdo dessa árvore,
            // lido do repositório (nunca a worktree por cima da base original).
            var validacao = Falso<IValidacaoDoArtefato>.Criar((m, argumentos) =>
            {
                if (m.Name == nameof(IValidacaoDoArtefato.Configurada)) return true;
                if (m.Name != nameof(IValidacaoDoArtefato.ValidarArvoreAsync)) throw new NotSupportedException(m.Name);
                var (head, arvore, hash) = ((string)argumentos[1]!, (string)argumentos[2]!, (string)argumentos[3]!);
                Validacoes.Add(hash);
                Arvores.Add(Conteudo(arvore));
                Assert.Equal(Remoto, head);
                if (DuranteAValidacao is { } acao) acao();
                return Task.FromResult(new ResultadoDaValidacaoDto(Situacao, hash));
            });
            var baseDoRepositorio = Falso<IBaseDoRepositorio>.Criar((m, _) => m.Name == nameof(IBaseDoRepositorio.GarantirAsync)
                ? Task.CompletedTask : throw new NotSupportedException(m.Name));
            return new AtualizacaoDaPrAppService(issues.Servico, autorizacoes.Servico, execucoes.Servico, aprovacoes.Servico,
                reservas.Servico, repositorioDeEventos.Servico, fila.Servico, unidade.Servico, repositorios.Servico, provedor.Servico,
                mutacoes.Servico, gateway.Servico, consumidor.Servico,
                Falta == "integracao" ? null : new IntegracaoComPausa(gerenciador, this),
                Falta == "base" ? null : baseDoRepositorio.Servico,
                Falta == "validacao" ? null : validacao.Servico,
                Falta == "identidade" ? null : new OpcoesDaEntrega(Autor),
                new IdentidadeDoProcessador("host", 1, Guid.NewGuid()));
        }

        // A entrada/saída das sessões, como o Worker entrega ao conduzir o passo.
        private AgentesDaAtualizacaoDaPr Agentes() => new(
            (_, _, _) => Task.FromResult(Falta == "agentes-impedidos" ? "a versão do implementador mudou no catálogo" : null),
            (pedido, _) =>
            {
                if (RodadaNaoInicia is { } semVaga) return Task.FromResult(ResultadoDaRodadaDto.NaoIniciada(semVaga));
                Rodadas.Add(pedido);
                return Implementador is { } implementador ? implementador(pedido) : RodadaAsync(pedido);
            },
            (revisao, _) =>
            {
                Revisoes.Add(revisao);
                if (Revisor is { } revisor) return revisor(revisao);
                return Task.FromResult(RevisaoSemVeredito is { } semVeredito ? RevisaoDaAtualizacaoDto.SemVeredito(revisao.Hash, semVeredito)
                    : new RevisaoDaAtualizacaoDto(revisao.Hash, AprovarRevisao));
            });

        // A sessão do implementador: espera, se o teste segurar a escrita; cai (o host parando) ou falha; senão, resolve os conflitos.
        private async Task<ResultadoDaRodadaDto> RodadaAsync(PedidoDeResolucaoDeConflitoDto pedido)
        {
            if (Escrevendo is { } escrevendo)
            {
                EscritaComecou.TrySetResult();
                await escrevendo.Task;
            }
            if (CairNaRodada) throw new OperationCanceledException("o host parou no meio da rodada");
            if (RodadaFalha is { } falha) return ResultadoDaRodadaDto.Falhou(falha);
            foreach (var arquivo in pedido.Arquivos)
                File.WriteAllText(Path.Combine(pedido.Worktree.Caminho, arquivo), "da PR e da principal\n");
            foreach (var (caminho, conteudo) in AlemDosConflitos)
            {
                var completo = Path.Combine(pedido.Worktree.Caminho, caminho);
                if (conteudo is null) File.Delete(completo);
                else
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(completo)!);
                    File.WriteAllText(completo, conteudo);
                }
            }
            return ResultadoDaRodadaDto.Concluida;
        }

        // Caminho → conteúdo da árvore, lido do repositório.
        private IReadOnlyDictionary<string, string> Conteudo(string arvore) =>
            RepositorioGitDeTeste.Git(repo.Caminho, "ls-tree", "-r", "-z", "--name-only", arvore)
                .Split('\0', StringSplitOptions.RemoveEmptyEntries)
                .ToDictionary(c => c, c => RepositorioGitDeTeste.Git(repo.Caminho, "cat-file", "blob", $"{arvore}:{c}"));

        private AprovacaoDeAcao Pedida(DefinicaoDeAcao acao, Dictionary<string, string> parametros)
        {
            var capacidades = MutacoesDeCodigoAppService.Capacidades(acao);
            var payload = PayloadDaAcao.Montar(acao, execucao.Id, null, "@dante", capacidades, SolicitanteDaAcao.Dono(Canal, Dono),
                JsonSerializer.Serialize(parametros));
            return AprovacaoDeAcao.Solicitar(payload, execucao, execucao, null, agora);
        }

        private AprovacaoDeAcao Executada(DefinicaoDeAcao acao, Dictionary<string, string> parametros, string resultado = "ok")
        {
            var aprovacao = Pedida(acao, parametros);
            aprovacao.Aprovar(Canal, Dono, aprovacao.Hash, Inicio);
            aprovacao.IniciarExecucao(PayloadDaAcao.Montar(acao, execucao.Id, null, "@dante", MutacoesDeCodigoAppService.Capacidades(acao),
                SolicitanteDaAcao.Dono(Canal, Dono), JsonSerializer.Serialize(parametros)), Inicio);
            aprovacao.Concluir(resultado, Inicio);
            return aprovacao;
        }

        private static AutorizacaoPrevia Autorizacao(IEnumerable<string> acoes)
        {
            var autorizacao = AutorizacaoPreviaDominioTests.Nova("@dante", Canal, Dono, acoes);
            autorizacao.Confirmar(Canal, Dono, autorizacao.Hash, AutorizacaoPreviaDominioTests.Quando);
            return autorizacao;
        }

        // A integração real, com um ponto de suspensão antes da trava (uma vez), para intercalar duas chamadas.
        private sealed class IntegracaoComPausa(GerenciadorDeWorktreesGit real, Cenario cenario) : IIntegracaoDaBranchPrincipal
        {
            public Task<AvaliacaoDaIntegracaoDto> AvaliarAsync(WorktreePlanejada worktree, string headPublicado, string principal,
                CancellationToken cancellationToken = default) => real.AvaliarAsync(worktree, headPublicado, principal, cancellationToken);

            public Task<DesfechoDaIntegracaoDto> IntegrarAsync(WorktreePlanejada worktree, PedidoDeIntegracaoDto pedido,
                CancellationToken cancellationToken = default) => real.IntegrarAsync(worktree, pedido, cancellationToken);

            public Task<ResolucaoLidaDto> LerResolucaoAsync(WorktreePlanejada worktree, ReferenciaDoMergeDto merge,
                CancellationToken cancellationToken = default) => real.LerResolucaoAsync(worktree, merge, cancellationToken);

            public Task<DesfechoDaIntegracaoDto> ConcluirAsync(WorktreePlanejada worktree, ConclusaoDaIntegracaoDto conclusao,
                CancellationToken cancellationToken = default) => real.ConcluirAsync(worktree, conclusao, cancellationToken);

            public Task<MergeGravadoDto> LerMergeAsync(WorktreePlanejada worktree, string headPublicado,
                CancellationToken cancellationToken = default) => real.LerMergeAsync(worktree, headPublicado, cancellationToken);

            public Task<DiferencasDaResolucaoDto> DiferencasAsync(WorktreePlanejada worktree, ReferenciaDoMergeDto merge,
                string arvoreDaResolucao, int limite, CancellationToken cancellationToken = default) =>
                real.DiferencasAsync(worktree, merge, arvoreDaResolucao, limite, cancellationToken);

            public async Task<IAsyncDisposable?> TravarAtualizacaoAsync(WorktreePlanejada worktree,
                CancellationToken cancellationToken = default)
            {
                if (cenario.AntesDaTrava is { } pausa)
                {
                    cenario.AntesDaTrava = null;
                    await pausa();
                }
                return await real.TravarAtualizacaoAsync(worktree, cancellationToken);
            }
        }
    }
}
