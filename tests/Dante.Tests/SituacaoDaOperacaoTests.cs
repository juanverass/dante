using System.Text.Json;
using Dante.Application.Esteira;
using Dante.Application.Execucoes;
using Dante.Application.IntegracaoDeCodigo;
using Dante.Application.Supervisao;
using Dante.Cli.Painel;
using Dante.Domain.Execucoes;
using Dante.Worker.Execucoes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Dante.Tests;

// #487: o que a operação permanente mostra é o que ela está fazendo.
public sealed class SituacaoDaOperacaoTests
{
    private static readonly DateTimeOffset Agora = new(2026, 12, 19, 21, 30, 0, TimeSpan.Zero);

    private static AutorizacaoPrevia Operacao()
    {
        var operacao = AutorizacaoPrevia.Permanente("@first", "telegram", 1, new string('a', 64), [new GrupoAutorizado("eng", new string('b', 64))],
            AutorizacaoPrevia.AcoesAutorizaveis, 4, 3, Agora);
        operacao.Confirmar("telegram", 1, operacao.Hash, Agora);
        return operacao;
    }

    private static IssueDaEsteira Assumida(AutorizacaoPrevia operacao, int issue, int tentativa, int minuto) => new(operacao,
        new Execucao(minuto + 1, TipoDeExecucao.Avulsa, "telegram", 1, "{}", null, Agora), issue, Agora.AddMinutes(minuto), tentativa);

    [Fact]
    public void AExplicacaoCitaSoAUltimaVezDeCadaIssue()
    {
        var operacao = Operacao();
        var antiga = Assumida(operacao, 408, 1, 0);
        antiga.EncerrarSemEntrega("execução cancelada", Agora);
        var parada = Assumida(operacao, 403, 1, 1);
        parada.AguardarPessoa("limite", Agora);
        var lida = new SelecaoDeCandidatasDto { Alias = "@first", Situacao = SituacaoDaSelecao.Concluida, ObtidaEm = Agora, Excluidas = [] };

        Assert.Equal("nenhuma Issue elegível; paradas à espera de uma pessoa: #403; encerradas sem entrega: #408",
            ExplicacaoDaSelecao.SemCandidata(operacao, [antiga, parada], new HashSet<int>(), lida));
        Assert.Equal("nenhuma Issue elegível; paradas à espera de uma pessoa: #403",
            ExplicacaoDaSelecao.SemCandidata(operacao, [antiga, parada, Assumida(operacao, 408, 2, 2)], new HashSet<int>(), lida));
    }

    // A volta lista a autorização e, antes de escolher, o dono a troca: o motivo da que saiu não vira a situação do projeto.
    [Fact]
    public async Task AutorizacaoTrocadaDuranteAVoltaNaoMudaASituacaoDoProjeto()
    {
        var operacao = Operacao();
        var escolha = new EscolhaDaEsteiraDto("nenhuma Issue elegível");
        var autorizacoes = Falso<IAutorizacaoPreviaRepository>.Criar((_, _) => Task.FromResult<IReadOnlyList<AutorizacaoPrevia>>([operacao]));
        var issues = Falso<IIssueDaEsteiraRepository>.Criar((_, _) => Task.FromResult<IReadOnlyList<IssueDaEsteira>>([]));
        var servico = Falso<IEsteiraAppService>.Criar((metodo, _) =>
            metodo.Name == nameof(IEsteiraAppService.EscolherAsync) ? Task.FromResult(escolha) : Task.CompletedTask);
        await using var provedor = new ServiceCollection().AddSingleton(autorizacoes.Servico).AddSingleton(issues.Servico)
            .AddSingleton(servico.Servico).BuildServiceProvider();
        var relogio = new FilaDuravelPostgreSqlTests.RelogioManual(Agora);
        using var esteira = new EsteiraContinua(provedor.GetRequiredService<IServiceScopeFactory>(), null!, null!, null!,
            new OpcoesDaEsteira(true, 1, 1), NullLogger<EsteiraContinua>.Instance, relogio);

        escolha = new("autorização fora de vigor") { ForaDeVigor = true };
        await esteira.VoltaAsync(CancellationToken.None);
        Assert.Empty(esteira.Selecoes);

        escolha = new("nenhuma Issue elegível");
        await esteira.VoltaAsync(CancellationToken.None);
        Assert.Equal("nenhuma Issue elegível", esteira.Selecoes.Single().Motivo);
    }

    [Theory]
    [InlineData(0, "nenhuma Issue elegível")]
    [InlineData(1, "1 espera você: #403 · nenhuma Issue elegível")]
    [InlineData(2, "2 esperam você: #403, #404 · nenhuma Issue elegível")]
    public async Task UmaIssueParadaNaoEscondeASituacaoDoProjeto(int paradas, string situacao)
    {
        var painel = new DadosDoPainel((comando, _) => Task.FromResult(new RespostaDaSupervisao(0, JsonSerializer.SerializeToElement<object>(comando[0] == "projetos"
            ? new[] { new { alias = "@first" } }
            : new
            {
                habilitada = true,
                projetos = new[] { new { alias = "@first", motivo = "nenhuma Issue elegível" } },
                contas = new[] { new { conta = "Claude", sessoesAtivas = 1, sessoesSimultaneas = 3 } },
                autorizacoes = new[]
                {
                    new
                    {
                        alias = "@first", estado = "Ativa", paralelismo = 4, maximoDeIssues = (int?)null, validaAte = (string?)null,
                        issuesAssumidas = Enumerable.Range(403, paradas).Select(n => new { issue = n, estado = "AguardandoPessoa", motivo = "limite" })
                            .Append(new { issue = 407, estado = "EmAndamento", motivo = "agentes trabalhando" })
                    }
                }
            }))));

        var (linhas, contas) = await painel.LerAsync(SecaoDoPainel.Projetos, CancellationToken.None);

        Assert.Equal("Claude 1/3", contas);
        var linha = Assert.Single(linhas);
        Assert.Equal(["@first", "Ativa", "1/4", "sem limite", "permanente", situacao], linha.Colunas);
        Assert.Equal(paradas > 0, linha.Destaque);
    }

    // #423 (AD-134): a PR entregue cuja atualização parou espera você, no projeto e em Execuções, com o motivo da parada; a
    // entregue sem pendência não aparece.
    [Fact]
    public async Task PrEntregueComAtualizacaoParadaEsperaVoceComOMotivo()
    {
        var painel = new DadosDoPainel((comando, _) => Task.FromResult(new RespostaDaSupervisao(0, JsonSerializer.SerializeToElement<object>(comando[0] switch
        {
            "projetos" => new[] { new { alias = "@first" } },
            "execucoes" => Array.Empty<object>(),
            _ => new
            {
                habilitada = true,
                projetos = new[] { new { alias = "@first", motivo = "nenhuma Issue elegível" } },
                contas = new[] { new { conta = "Claude", sessoesAtivas = 0, sessoesSimultaneas = 3 } },
                autorizacoes = new[]
                {
                    new
                    {
                        alias = "@first", estado = "Ativa", paralelismo = 4, maximoDeIssues = (int?)null, validaAte = (string?)null,
                        issuesAssumidas = new[]
                        {
                            new { issue = 403, estado = "Entregue", motivo = (string?)null, execucao = "E3", estadoDaExecucao = "Concluida",
                                pullRequest = (int?)503, pendenciaDaPr = (string?)"a resolução do conflito exige migration" },
                            new { issue = 404, estado = "Entregue", motivo = (string?)null, execucao = "E4", estadoDaExecucao = "Concluida",
                                pullRequest = (int?)504, pendenciaDaPr = (string?)null }
                        }
                    }
                }
            }
        }))));

        var (projetos, _) = await painel.LerAsync(SecaoDoPainel.Projetos, CancellationToken.None);
        Assert.Equal("1 espera você: #403 · nenhuma Issue elegível", Assert.Single(projetos).Colunas[^1]);
        Assert.True(projetos[0].Destaque);

        var (execucoes, _) = await painel.LerAsync(SecaoDoPainel.Execucoes, CancellationToken.None);
        var linha = Assert.Single(execucoes);
        Assert.Equal(["E3", "Concluida", "@first#403", "", "#503",
            "espera você: atualização da PR: a resolução do conflito exige migration"], linha.Colunas);
        Assert.True(linha.Destaque);
    }

    // #497 (AD-163): a PR em revisão que ficou numa autorização encerrada aparece em Execuções com o sinal do CI, mas não é assumida pela
    // vigente: não conta no limite de Issues dela.
    [Fact]
    public async Task EntregueHerdadaApareceEmExecucoesSemContarNoLimite()
    {
        var painel = new DadosDoPainel((comando, _) => Task.FromResult(new RespostaDaSupervisao(0, JsonSerializer.SerializeToElement<object>(comando[0] switch
        {
            "projetos" => new[] { new { alias = "@first" } },
            "execucoes" => Array.Empty<object>(),
            _ => new
            {
                habilitada = true,
                projetos = new[] { new { alias = "@first", motivo = "nenhuma Issue elegível" } },
                contas = Array.Empty<object>(),
                autorizacoes = new[]
                {
                    new
                    {
                        alias = "@first", estado = "Ativa", paralelismo = 1, maximoDeIssues = (int?)2, validaAte = (string?)"2026-12-28T00:00:00Z",
                        issuesAssumidas = Array.Empty<object>(),
                        emRevisaoHerdadas = new[]
                        {
                            new { issue = 7, execucao = "E1", estadoDaExecucao = "Concluida", estado = "Entregue", motivo = "", pullRequest = 500,
                                ci = new { sinal = "Vermelho", descricao = "CI vermelho" } }
                        }
                    }
                }
            }
        }))));

        var projeto = Assert.Single((await painel.LerAsync(SecaoDoPainel.Projetos, CancellationToken.None)).Linhas);
        Assert.Equal("0/2", projeto.Colunas[3]);
        var execucao = Assert.Single((await painel.LerAsync(SecaoDoPainel.Execucoes, CancellationToken.None)).Linhas);
        Assert.Equal(["E1", "Concluida", "@first#7", "", "#500", "em revisão humana · CI vermelho"], execucao.Colunas);
    }
}
