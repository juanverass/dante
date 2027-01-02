using Dante.Application.Execucoes;
using Dante.Domain.Execucoes;
using Dante.Worker.Execucoes;
using Dante.Worker.Sessions;
using static Dante.Tests.FilaDuravelPostgreSqlTests;

namespace Dante.Tests;

// #240 (AD-165) de ponta a ponta: a PR entregue volta da revisão humana com alterações pedidas, a esteira retoma a Issue
// (status:review → status:in-progress), o Claude corrige na mesma branch, a validação local e a revisão do Codex olham o mesmo
// artefato, e só então a branch da PR avança e a Issue volta a status:review, com o CI inacessível e a vaga livre.
public sealed partial class RoteiroPelaFilaEndToEndTests
{
    [PostgreSqlFact]
    public async Task RevisaoHumanaDevolveAPrEACorrecaoSoEhPublicadaComValidacaoERevisao()
    {
        await using var banco = await FilaAsync();
        await using var e = await EsteiraDeTeste.CriarAsync(banco);
        e.Politica(labelPorIssue: false);
        e.GitHub.HeadSegueABranch = true;
        Pronta(e, 7);
        var operacao = await OperarAsync(e);
        await EntregarUmaAsync(e);
        await e.AteAsync(async () => (await e.IssuesAsync(operacao.Id)).Single().Estado == EstadoDaIssueDaEsteira.Entregue);
        var pr = Assert.Single(e.GitHub.Prs);
        var publicado = e.GitHub.HeadDa(pr);
        var primeira = (await e.IssuesAsync(operacao.Id)).Single().Execucao;
        // Daqui em diante o CI não responde: nem o diagnóstico antes da correção nem a leitura do sinal para o painel (AD-163). A
        // correção é publicada e volta à revisão do mesmo jeito: nada nela espera ou consulta o CI.
        e.Ci.Inacessivel = true;

        // 1. Build e testes reprovados em todas as rodadas: a correção é revisada, mas nada é publicado; a Issue volta à revisão e a PR
        // fica como estava.
        e.Validacao.Situacao = SituacaoDaValidacao.Reprovada;
        e.GitHub.Revisar(pr.Numero, "CHANGES_REQUESTED", "Troque o conteúdo de a.txt por corrigido.");
        await e.AteAsync(() => e.Implementando().Length == 1);
        Assert.Equal(["status:in-progress"], e.GitHub.Issues[7].Labels.Where(l => l.StartsWith("status:")));
        var claude = e.Implementando().Single();
        Assert.Same(AgentDriverCapabilities.Claude, claude.Capabilities);
        Assert.Contains("Troque o conteúdo de a.txt por corrigido.", claude.Calls.Single(c => c.StartsWith("turn:")));
        // A correção parte do head publicado, na branch da PR.
        Assert.Equal(publicado, RepositorioGitDeTeste.Git(claude.StartOptions!.WorkingDirectory, "rev-parse", "HEAD"));
        Assert.Equal(pr.Branch, RepositorioGitDeTeste.Git(claude.StartOptions.WorkingDirectory, "rev-parse", "--abbrev-ref", "HEAD"));
        await ImplementarAsync(e, claude);
        for (var i = 0; i < ExecutorDeRoteirosDaFila.CorrecoesPelaValidacao; i++)
            await e.EscreverAsync("turn:O build e os testes", $"tentativa {i}\n");
        await e.RevisarAsync("aprovado", "ok");
        await e.AteAsync(async () => (await e.IssuesAsync(operacao.Id)).Count(i => i.Issue == 7) == 2 &&
            (await e.IssuesAsync(operacao.Id)).Single(i => i.Issue == 7 && i.Execucao != primeira).Estado == EstadoDaIssueDaEsteira.Encerrada);
        var reprovada = (await e.IssuesAsync(operacao.Id)).Single(i => i.Issue == 7 && i.Execucao != primeira);
        Assert.Contains("sem esta correção", reprovada.Motivo);
        Assert.Equal(publicado, e.GitHub.HeadDa(pr));
        Assert.Equal(["status:review"], e.GitHub.Issues[7].Labels.Where(l => l.StartsWith("status:")));

        // 2. Uma revisão nova devolve de novo, sem cancelar nada à mão. Validação aprovada e revisão do Codex no mesmo artefato: a branch
        // da PR avança, a Issue volta a status:review e a vaga fica livre, com o CI inacessível.
        e.Validacao.Situacao = SituacaoDaValidacao.Aprovada;
        var validacoes = e.Validacao.Chamadas;
        e.GitHub.Revisar(pr.Numero, "CHANGES_REQUESTED", "Troque o conteúdo de a.txt por corrigido.");
        await e.AteAsync(() => e.Implementando().Length == 1);
        claude = e.Implementando().Single();
        Assert.Equal(publicado, RepositorioGitDeTeste.Git(claude.StartOptions!.WorkingDirectory, "rev-parse", "HEAD"));
        File.WriteAllText(Path.Combine(claude.StartOptions.WorkingDirectory, "a.txt"), "corrigido\n");
        Concluir(claude, "Feito.");
        await e.AteAsync(() => claude.Disposed);
        await e.AteAsync(() => e.Revisando().Length == 1);
        var codex = e.Revisando().Single();
        Assert.Same(AgentDriverCapabilities.Codex, codex.Capabilities);
        Assert.Contains("ambiente isolado: aprovado", codex.Calls.Single(c => c.StartsWith("turn:")));
        // Antes do veredito do revisor, nada foi publicado.
        Assert.Equal(publicado, e.GitHub.HeadDa(pr));
        await EntregarAsync(codex, "aprovado", "ok", []);
        Concluir(codex, "ok");
        await e.AteAsync(async () => (await e.IssuesAsync(operacao.Id)).Count(i => i.Issue == 7) == 3 &&
            (await e.IssuesAsync(operacao.Id)).Where(i => i.Issue == 7).All(i => i.Estado != EstadoDaIssueDaEsteira.EmAndamento) &&
            (await e.IssuesAsync(operacao.Id)).Any(i => i.Issue == 7 && i.Execucao != primeira && i.Estado == EstadoDaIssueDaEsteira.Entregue));
        Assert.True(e.Validacao.Chamadas > validacoes);
        var corrigido = e.GitHub.HeadDa(pr);
        Assert.NotEqual(publicado, corrigido);
        Assert.Equal("corrigido", RepositorioGitDeTeste.Git(e.GitHub.RemotoGit!, "--git-dir", e.GitHub.RemotoGit!, "show", $"{corrigido}:a.txt"));
        Assert.Equal(publicado, RepositorioGitDeTeste.Git(e.GitHub.RemotoGit!, "--git-dir", e.GitHub.RemotoGit!, "rev-parse", $"{corrigido}~1"));
        Assert.Single(e.GitHub.Prs);
        Assert.Equal(["status:review"], e.GitHub.Issues[7].Labels.Where(l => l.StartsWith("status:")));
        Assert.DoesNotContain(e.GitHub.Escritas, w => w.Caminho.Contains("merge"));

        // A vaga é da próxima Issue elegível.
        Pronta(e, 8);
        await e.AteAsync(() => e.Implementando().Length == 1);
        Assert.Contains("#8", e.Implementando().Single().Calls.Single(c => c.StartsWith("turn:")));
    }

    // A PR muda entre as sessões de escrita da correção (mesclada, ou com commit de uma pessoa, enquanto build e testes rodam): ela é relida
    // antes da sessão seguinte, nenhuma sessão começa sobre o head antigo, nada é publicado, e a vez termina com o motivo visível.
    [PostgreSqlTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task APrQueMudaEntreAsSessoesDaCorrecaoNaoRecebeOutraEscrita(bool mesclada)
    {
        await using var banco = await FilaAsync();
        await using var e = await EsteiraDeTeste.CriarAsync(banco);
        e.Politica(labelPorIssue: false);
        e.GitHub.HeadSegueABranch = true;
        Pronta(e, 7);
        var operacao = await OperarAsync(e);
        await EntregarUmaAsync(e);
        await e.AteAsync(async () => (await e.IssuesAsync(operacao.Id)).Single().Estado == EstadoDaIssueDaEsteira.Entregue);
        var pr = Assert.Single(e.GitHub.Prs);
        var publicado = e.GitHub.HeadDa(pr);
        var primeira = (await e.IssuesAsync(operacao.Id)).Single().Execucao;
        var alheio = new string('f', 40);
        e.Validacao.Situacao = SituacaoDaValidacao.Reprovada;
        var validacoes = e.Validacao.Chamadas;
        e.Validacao.AoValidar = () =>
        {
            e.Validacao.AoValidar = null;
            e.GitHub.HeadSegueABranch = false;
            e.GitHub.Prs[0] = e.GitHub.Prs[0] with { Estado = mesclada ? "merged" : "open", Head = mesclada ? publicado : alheio };
        };
        e.GitHub.Revisar(pr.Numero, "CHANGES_REQUESTED", "Troque o conteúdo de a.txt por corrigido.");
        await e.AteAsync(() => e.Implementando().Length == 1);
        var claude = e.Implementando().Single();
        await ImplementarAsync(e, claude);
        await e.AteAsync(async () => (await e.IssuesAsync(operacao.Id)).Count(i => i.Issue == 7) == 2 &&
            (await e.IssuesAsync(operacao.Id)).Single(i => i.Issue == 7 && i.Execucao != primeira).Estado == EstadoDaIssueDaEsteira.Encerrada);
        var vez = (await e.IssuesAsync(operacao.Id)).Single(i => i.Issue == 7 && i.Execucao != primeira);
        Assert.Contains(mesclada ? $"a PR #{pr.Numero} já foi mesclada" : $"a PR #{pr.Numero} tem commit que não é do D.A.N.T.E.", vez.Motivo);
        Assert.Contains("nenhuma sessão de escrita começa", vez.Motivo);
        Assert.Equal(validacoes + 1, e.Validacao.Chamadas);
        // Uma sessão só de escrita, a primeira: a correção pela validação reprovada não começou, e o revisor não foi chamado.
        Assert.DoesNotContain(e.A.Drivers.Created, d => d.Calls.Any(c => c.StartsWith("turn:O build e os testes", StringComparison.Ordinal)));
        Assert.Empty(e.Revisando());
        // Nada foi enviado à branch da PR.
        Assert.Equal(publicado, RepositorioGitDeTeste.Git(e.GitHub.RemotoGit!, "--git-dir", e.GitHub.RemotoGit!, "rev-parse", pr.Branch));
        Assert.Single(e.GitHub.Prs);
    }

    // #240 com #496 (AD-165, AD-162): a sessão que pede o trabalho não alterado também escreve, e a PR é relida antes dela. Mesclada enquanto
    // o implementador terminava sem alterar nada, a segunda sessão não começa.
    [PostgreSqlFact]
    public async Task APrMescladaNaoRecebeASessaoQuePedeOTrabalhoNaoAlterado()
    {
        await using var banco = await FilaAsync();
        await using var e = await EsteiraDeTeste.CriarAsync(banco);
        e.Politica(labelPorIssue: false);
        e.GitHub.HeadSegueABranch = true;
        Pronta(e, 7);
        var operacao = await OperarAsync(e);
        await EntregarUmaAsync(e);
        await e.AteAsync(async () => (await e.IssuesAsync(operacao.Id)).Single().Estado == EstadoDaIssueDaEsteira.Entregue);
        var pr = Assert.Single(e.GitHub.Prs);
        var primeira = (await e.IssuesAsync(operacao.Id)).Single().Execucao;
        e.GitHub.Revisar(pr.Numero, "CHANGES_REQUESTED", "Troque o conteúdo de a.txt por corrigido.");
        await e.AteAsync(() => e.Implementando().Length == 1);
        var claude = e.Implementando().Single();
        var publicado = e.GitHub.HeadDa(pr);
        e.GitHub.HeadSegueABranch = false;
        e.GitHub.Prs[0] = e.GitHub.Prs[0] with { Estado = "merged", Head = publicado };
        Concluir(claude, "Nada a fazer.");
        await e.AteAsync(async () => (await e.IssuesAsync(operacao.Id)).Count(i => i.Issue == 7) == 2 &&
            (await e.IssuesAsync(operacao.Id)).Single(i => i.Issue == 7 && i.Execucao != primeira).Estado == EstadoDaIssueDaEsteira.Encerrada);
        var vez = (await e.IssuesAsync(operacao.Id)).Single(i => i.Issue == 7 && i.Execucao != primeira);
        Assert.Contains($"a PR #{pr.Numero} já foi mesclada", vez.Motivo);
        Assert.Contains("nenhuma sessão de escrita começa", vez.Motivo);
        Assert.DoesNotContain(e.A.Drivers.Created, d => d.Calls.Any(c => c.StartsWith(SemAlteracaoNaImplementacao, StringComparison.Ordinal)));
    }
}
