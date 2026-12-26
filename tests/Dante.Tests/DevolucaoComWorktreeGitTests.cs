using System.Text.Json;
using Dante.Application.Contextos;
using Dante.Application.Execucoes;
using Dante.Domain.Execucoes;
using Dante.Infrastructure.Contextos;

namespace Dante.Tests;

// #240 (AD-165) com Git e filesystem reais: cada correção de uma PR devolvida monta a mesma branch da PR, e o Git não monta a mesma
// branch em duas worktrees. A worktree da vez anterior sai do disco antes, só com a prova de que nada nela se perde (execução encerrada,
// worktree limpa e no commit publicado na PR); a que está nesse commit com trabalho não publicado (a tentativa interrompida) é adotada
// pela correção seguinte, que continua nela; o resto fica como está, com o motivo, e nada é sobrescrito.
public sealed class DevolucaoComWorktreeGitTests : IDisposable
{
    private const string Maquina = "host-1";
    private static readonly DateTimeOffset Agora = new(2026, 12, 21, 12, 0, 0, TimeSpan.Zero);
    private readonly RepositorioGitDeTeste temp = new();
    private readonly List<ReservaDeWorktree> reservas = [];
    private readonly List<Execucao> execucoes = [];
    private readonly Dictionary<Guid, List<AprovacaoDeAcao>> ledgers = [];

    public void Dispose() => temp.Dispose();

    // A primeira devolução chega antes da limpeza (a reserva da vez que abriu a PR ainda está ativa) e a segunda depois de uma
    // correção publicada: as duas recriam a worktree da mesma branch no commit publicado, sem perder nada.
    [Fact]
    public async Task DuasDevolucoesSeguidasRecriamAWorktreeDaMesmaBranchNoCommitPublicado()
    {
        var repo = temp.Criar("app");
        var gerenciador = Gerenciador(repo);
        var servico = Servico(gerenciador);

        // A vez que abriu a PR: worktree E1 na branch dela, publicada em H1, execução concluída e reserva ainda ativa.
        var (exec1, e1) = await VezAsync(gerenciador, repo, 1, null, null);
        var branch = e1.Branch;
        var h1 = Commitar(e1.Caminho, "primeira entrega");
        exec1.Concluir(Agora);

        // Sem liberar, a worktree da correção não nasce: a branch já está montada em E1 (é o que o Git recusa).
        var semLiberar = (await gerenciador.PlanejarAsync(repo, 2, "dev", shaBase: h1)) with { Branch = branch };
        await Assert.ThrowsAsync<WorktreeInvalidaException>(() => gerenciador.CriarOuAdotarAsync(semLiberar));

        // Primeira devolução: E1 está limpa e no commit publicado; sai do disco, e E2 nasce na branch da PR em H1.
        Assert.Equal(new BranchDaPrPreparada(null), await servico.PrepararBranchDaPrAsync([exec1.Id], repo.Alias, branch, h1, Maquina));
        Assert.False(Directory.Exists(e1.Caminho));
        Assert.Equal(EstadoDaReservaDeWorktree.Removida, reservas.Single(r => r.IdExecucao == exec1.Id).Estado);
        var (exec2, e2) = await VezAsync(gerenciador, repo, 2, h1, branch);
        Assert.Equal(h1, RepositorioGitDeTeste.Git(e2.Caminho, "rev-parse", "HEAD"));
        var h2 = Commitar(e2.Caminho, "correção 1");
        exec2.Concluir(Agora);
        reservas.Single(r => r.IdExecucao == exec2.Id).Liberar(Agora);

        // Segunda devolução, depois da correção publicada em H2: E2 sai, e E3 nasce em H2 com o histórico intacto.
        Assert.Equal(new BranchDaPrPreparada(null),
            await servico.PrepararBranchDaPrAsync([exec1.Id, exec2.Id], repo.Alias, branch, h2, Maquina));
        Assert.False(Directory.Exists(e2.Caminho));
        var (_, e3) = await VezAsync(gerenciador, repo, 3, h2, branch);
        Assert.Equal(h2, RepositorioGitDeTeste.Git(e3.Caminho, "rev-parse", "HEAD"));
        Assert.Equal(h1, RepositorioGitDeTeste.Git(e3.Caminho, "rev-parse", "HEAD~1"));
        Assert.Equal("correção 1\n", File.ReadAllText(Path.Combine(e3.Caminho, "codigo.txt")));
    }

    // O que não tem a prova fica: execução ainda em curso ou commit que não é o publicado. Nada é apagado e a recusa diz por quê.
    [Fact]
    public async Task WorktreeAnteriorSemAProvaNaoEhRemovidaNemSobrescrita()
    {
        var repo = temp.Criar("app");
        var gerenciador = Gerenciador(repo);
        var servico = Servico(gerenciador);
        var (exec1, e1) = await VezAsync(gerenciador, repo, 1, null, null);
        var h1 = Commitar(e1.Caminho, "primeira entrega");

        // Em curso, mesmo com alterações no commit publicado: nem removida nem adotada.
        File.WriteAllText(Path.Combine(e1.Caminho, "codigo.txt"), "trabalho em curso\n");
        Assert.Contains("ainda está em uso", (await servico.PrepararBranchDaPrAsync([exec1.Id], repo.Alias, e1.Branch, h1, Maquina)).Recusa);
        Assert.Equal("trabalho em curso\n", File.ReadAllText(Path.Combine(e1.Caminho, "codigo.txt")));

        // Encerrada, mas num commit que não é o publicado na PR.
        exec1.Concluir(Agora);
        var local = Commitar(e1.Caminho, "trabalho não publicado");
        var recusa = (await servico.PrepararBranchDaPrAsync([exec1.Id], repo.Alias, e1.Branch, h1, Maquina)).Recusa;
        Assert.Contains("não está no commit publicado", recusa);
        Assert.Contains("nada foi sobrescrito", recusa);
        Assert.Equal(local, RepositorioGitDeTeste.Git(e1.Caminho, "rev-parse", "HEAD"));
        Assert.NotEqual(EstadoDaReservaDeWorktree.Removida, reservas.Single().Estado);
    }

    // A tentativa de correção esgotada (ou interrompida) deixa o trabalho reprovado na worktree, sem commit, no commit publicado, e a
    // esteira cancela a execução. A revisão nova devolve de novo sem nenhum cancelamento a mais: a correção seguinte adota essa worktree,
    // com o trabalho intacto, na mesma branch e no mesmo commit. A limpeza periódica e uma nova preparação da mesma correção nunca a
    // removem enquanto a reserva da correção está ativa, mesmo que ela fique limpa.
    [Fact]
    public async Task ATentativaInterrompidaComTrabalhoNaoPublicadoEhContinuadaNaMesmaWorktree()
    {
        var repo = temp.Criar("app");
        var gerenciador = Gerenciador(repo);
        var servico = Servico(gerenciador);
        var (exec1, e1) = await VezAsync(gerenciador, repo, 1, null, null);
        var branch = e1.Branch;
        var h1 = Commitar(e1.Caminho, "primeira entrega");
        exec1.Concluir(Agora);
        Assert.Null((await servico.PrepararBranchDaPrAsync([exec1.Id], repo.Alias, branch, h1, Maquina)).Recusa);

        // A primeira correção trabalha, a validação reprova sem rodada, e a esteira cancela a execução: a reserva é liberada.
        var (exec2, e2) = await VezAsync(gerenciador, repo, 2, h1, branch);
        File.WriteAllText(Path.Combine(e2.Caminho, "codigo.txt"), "trabalho reprovado\n");
        File.WriteAllText(Path.Combine(e2.Caminho, "novo.txt"), "arquivo novo\n");
        exec2.Cancelar("Cancelada pelo dono: correção interrompida: build ou testes reprovados e sem rodada de correção", Agora);
        reservas.Single(r => r.IdExecucao == exec2.Id).Liberar(Agora);
        // A limpeza preserva a worktree com o trabalho.
        await servico.LimparAsync(Maquina);
        Assert.Equal(EstadoDaReservaDeWorktree.Preservada, reservas.Single(r => r.IdExecucao == exec2.Id).Estado);

        // A revisão nova: a correção seguinte adota a worktree de E2, sem remover nada.
        var preparada = await servico.PrepararBranchDaPrAsync([exec1.Id, exec2.Id], repo.Alias, branch, h1, Maquina);
        Assert.Equal(new BranchDaPrPreparada(null, e2.Caminho), preparada);
        var (_, e3) = await VezAsync(gerenciador, repo, 3, h1, branch, preparada.Adotada);
        Assert.Equal(e2.Caminho, e3.Caminho);
        Assert.Equal(h1, RepositorioGitDeTeste.Git(e3.Caminho, "rev-parse", "HEAD"));
        Assert.Equal("trabalho reprovado\n", File.ReadAllText(Path.Combine(e3.Caminho, "codigo.txt")));
        Assert.Equal("arquivo novo\n", File.ReadAllText(Path.Combine(e3.Caminho, "novo.txt")));

        // Limpa e no commit publicado, a worktree em uso continua: nem a limpeza nem outra preparação da mesma correção a removem.
        RepositorioGitDeTeste.Git(e3.Caminho, "checkout", "--", "codigo.txt");
        File.Delete(Path.Combine(e3.Caminho, "novo.txt"));
        await servico.LimparAsync(Maquina);
        Assert.True(Directory.Exists(e3.Caminho));
        Assert.Equal(new BranchDaPrPreparada(null, e2.Caminho),
            await servico.PrepararBranchDaPrAsync([exec1.Id, exec2.Id], repo.Alias, branch, h1, Maquina));
        Assert.True(Directory.Exists(e3.Caminho));
        Assert.Equal(h1, RepositorioGitDeTeste.Git(e3.Caminho, "rev-parse", "HEAD"));
    }

    // A correção aprovada gravou H2 sobre H1 na worktree, mas o avanço da branch da PR foi recusado: a PR segue em H1. Uma revisão nova
    // devolve de novo, e a correção seguinte começa na mesma branch a partir de H1: H2 fica guardado numa ref própria (nada é publicado nem
    // apagado), o conteúdo entregue continua na worktree como alteração e a limpeza não remove nada. Uma nova preparação é idempotente.
    [Fact]
    public async Task OCommitEntregueSemAvancoFicaGuardadoEANovaCorrecaoComecaDoHeadDaPr()
    {
        var repo = temp.Criar("app");
        var gerenciador = Gerenciador(repo);
        var servico = Servico(gerenciador);
        var (exec1, e1) = await VezAsync(gerenciador, repo, 1, null, null);
        var branch = e1.Branch;
        var h1 = Commitar(e1.Caminho, "primeira entrega");
        exec1.Concluir(Agora);
        Assert.Null((await servico.PrepararBranchDaPrAsync([exec1.Id], repo.Alias, branch, h1, Maquina)).Recusa);

        // A correção entrega H2 (a entrega executada no ledger dela) e o pedido de avanço é recusado: nada mais no ledger.
        var (exec2, e2) = await VezAsync(gerenciador, repo, 2, h1, branch);
        File.WriteAllText(Path.Combine(e2.Caminho, "novo.txt"), "arquivo da correção\n");
        var h2 = Commitar(e2.Caminho, "correção não publicada");
        Ledger(exec2).Add(Entrega(exec2, e2, h1, h2));
        exec2.Concluir(Agora);
        reservas.Single(r => r.IdExecucao == exec2.Id).Liberar(Agora);
        await servico.LimparAsync(Maquina);
        Assert.Equal(EstadoDaReservaDeWorktree.Preservada, reservas.Single(r => r.IdExecucao == exec2.Id).Estado);

        var preparada = await servico.PrepararBranchDaPrAsync([exec1.Id, exec2.Id], repo.Alias, branch, h1, Maquina);
        var referencia = $"refs/dante/preservados/{branch}/{h2}";
        Assert.Equal(new BranchDaPrPreparada(null, e2.Caminho) { Preservado = referencia }, preparada);
        Assert.Equal(h2, RepositorioGitDeTeste.Git(repo.Caminho, "rev-parse", referencia));
        Assert.Equal(h1, RepositorioGitDeTeste.Git(repo.Caminho, "rev-parse", $"refs/heads/{branch}"));
        var (_, e3) = await VezAsync(gerenciador, repo, 3, h1, branch, preparada.Adotada);
        Assert.Equal(e2.Caminho, e3.Caminho);
        Assert.Equal(h1, RepositorioGitDeTeste.Git(e3.Caminho, "rev-parse", "HEAD"));
        // O conteúdo entregue continua na worktree, como alteração sobre H1.
        Assert.Equal("correção não publicada\n", File.ReadAllText(Path.Combine(e3.Caminho, "codigo.txt")));
        Assert.Equal("arquivo da correção\n", File.ReadAllText(Path.Combine(e3.Caminho, "novo.txt")));
        var status = RepositorioGitDeTeste.Git(e3.Caminho, "status", "--porcelain", "--untracked-files=all");
        Assert.Contains("M codigo.txt", status);
        Assert.Contains("?? novo.txt", status);
        // A limpeza não remove a worktree em uso, e outra preparação da mesma correção a adota de novo, sem mexer em nada.
        await servico.LimparAsync(Maquina);
        Assert.True(Directory.Exists(e3.Caminho));
        Assert.Equal(new BranchDaPrPreparada(null, e2.Caminho),
            await servico.PrepararBranchDaPrAsync([exec1.Id, exec2.Id], repo.Alias, branch, h1, Maquina));
        Assert.Equal(h1, RepositorioGitDeTeste.Git(e3.Caminho, "rev-parse", "HEAD"));
        Assert.Equal(h2, RepositorioGitDeTeste.Git(repo.Caminho, "rev-parse", referencia));
    }

    // Sem a prova do ledger, nada é guardado nem movido: um avanço desse commit em aberto ou incerto (ele pode estar na PR), um commit que a
    // entrega não gravou, ou um que não é filho do publicado.
    [Theory]
    [InlineData("incerto")]
    [InlineData("pendente")]
    [InlineData("sem entrega")]
    [InlineData("outra base")]
    public async Task OCommitLocalSemAProvaDoLedgerNaoEhRecuado(string caso)
    {
        var repo = temp.Criar("app");
        var gerenciador = Gerenciador(repo);
        var servico = Servico(gerenciador);
        var (exec1, e1) = await VezAsync(gerenciador, repo, 1, null, null);
        var branch = e1.Branch;
        var h1 = Commitar(e1.Caminho, "primeira entrega");
        exec1.Concluir(Agora);
        Assert.Null((await servico.PrepararBranchDaPrAsync([exec1.Id], repo.Alias, branch, h1, Maquina)).Recusa);
        var (exec2, e2) = await VezAsync(gerenciador, repo, 2, h1, branch);
        var intermediario = caso == "outra base" ? Commitar(e2.Caminho, "intermediário") : h1;
        var h2 = Commitar(e2.Caminho, "correção");
        if (caso != "sem entrega") Ledger(exec2).Add(Entrega(exec2, e2, intermediario, h2));
        if (caso is "incerto" or "pendente") Ledger(exec2).Add(Avanco(exec2, e2, h1, h2, incerto: caso == "incerto"));
        exec2.Concluir(Agora);
        reservas.Single(r => r.IdExecucao == exec2.Id).Liberar(Agora);

        var recusa = (await servico.PrepararBranchDaPrAsync([exec1.Id, exec2.Id], repo.Alias, branch, h1, Maquina)).Recusa;
        Assert.Contains("nada foi sobrescrito", recusa);
        Assert.Equal(h2, RepositorioGitDeTeste.Git(e2.Caminho, "rev-parse", "HEAD"));
        Assert.Equal("", RepositorioGitDeTeste.Git(repo.Caminho, "for-each-ref", "refs/dante/"));
    }

    // A tentativa E2 esgota as rodadas em H1 com trabalho não commitado; E3 adota o mesmo diretório, entrega H2 e o avanço é recusado.
    // Depois da limpeza, as duas reservas do diretório ficam preservadas, e a prova de H2 está só no ledger de E3. A revisão nova chega:
    // a correção E4 encontra a prova pela reserva de E3 no mesmo diretório, guarda H2 e retoma em H1, sem perder nada.
    [Fact]
    public async Task AEntregaDaCorrecaoQueAdotouOutraWorktreeEhProvadaPeloLedgerDela()
    {
        var repo = temp.Criar("app");
        var gerenciador = Gerenciador(repo);
        var servico = Servico(gerenciador);
        var (exec1, e1) = await VezAsync(gerenciador, repo, 1, null, null);
        var branch = e1.Branch;
        var h1 = Commitar(e1.Caminho, "primeira entrega");
        exec1.Concluir(Agora);
        Assert.Null((await servico.PrepararBranchDaPrAsync([exec1.Id], repo.Alias, branch, h1, Maquina)).Recusa);

        var (exec2, e2) = await VezAsync(gerenciador, repo, 2, h1, branch);
        File.WriteAllText(Path.Combine(e2.Caminho, "codigo.txt"), "trabalho esgotado\n");
        exec2.Cancelar("Cancelada pelo dono: correção interrompida: rodadas esgotadas", Agora);
        reservas.Single(r => r.IdExecucao == exec2.Id).Liberar(Agora);
        await servico.LimparAsync(Maquina);

        var adotada = await servico.PrepararBranchDaPrAsync([exec1.Id, exec2.Id], repo.Alias, branch, h1, Maquina);
        Assert.Equal(new BranchDaPrPreparada(null, e2.Caminho), adotada);
        var (exec3, e3) = await VezAsync(gerenciador, repo, 3, h1, branch, adotada.Adotada);
        var h2 = Commitar(e3.Caminho, "correção não publicada");
        Ledger(exec3).Add(Entrega(exec3, e3, h1, h2));
        exec3.Concluir(Agora);
        reservas.Single(r => r.IdExecucao == exec3.Id).Liberar(Agora);
        await servico.LimparAsync(Maquina);
        Assert.All(reservas.Where(r => r.IdExecucao == exec2.Id || r.IdExecucao == exec3.Id),
            r => Assert.Equal(EstadoDaReservaDeWorktree.Preservada, r.Estado));

        var preparada = await servico.PrepararBranchDaPrAsync([exec1.Id, exec2.Id, exec3.Id], repo.Alias, branch, h1, Maquina);
        var referencia = $"refs/dante/preservados/{branch}/{h2}";
        Assert.Equal(new BranchDaPrPreparada(null, e2.Caminho) { Preservado = referencia }, preparada);
        Assert.Equal(h2, RepositorioGitDeTeste.Git(repo.Caminho, "rev-parse", referencia));
        var (_, e4) = await VezAsync(gerenciador, repo, 4, h1, branch, preparada.Adotada);
        Assert.Equal(h1, RepositorioGitDeTeste.Git(e4.Caminho, "rev-parse", "HEAD"));
        Assert.Equal("correção não publicada\n", File.ReadAllText(Path.Combine(e4.Caminho, "codigo.txt")));
        // Outra preparação da mesma correção adota a worktree de novo, sem mexer em nada.
        Assert.Equal(new BranchDaPrPreparada(null, e2.Caminho),
            await servico.PrepararBranchDaPrAsync([exec1.Id, exec2.Id, exec3.Id], repo.Alias, branch, h1, Maquina));
    }

    // Depois da entrega de H2, alguém prepara uma versão com git add e muda o arquivo de novo: o commit, o index e o arquivo têm três
    // conteúdos. A versão preparada só existe no index, então o recuo é recusado antes de mover a branch, com o motivo, e nada muda.
    // Só com alteração no arquivo (index igual ao commit entregue), o recuo acontece e o arquivo fica como estava.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OIndexDivergenteDoCommitEntregueImpedeORecuo(bool preparada)
    {
        var repo = temp.Criar("app");
        var gerenciador = Gerenciador(repo);
        var servico = Servico(gerenciador);
        var (exec1, e1) = await VezAsync(gerenciador, repo, 1, null, null);
        var branch = e1.Branch;
        var h1 = Commitar(e1.Caminho, "primeira entrega");
        exec1.Concluir(Agora);
        Assert.Null((await servico.PrepararBranchDaPrAsync([exec1.Id], repo.Alias, branch, h1, Maquina)).Recusa);
        var (exec2, e2) = await VezAsync(gerenciador, repo, 2, h1, branch);
        var h2 = Commitar(e2.Caminho, "versão do commit");
        Ledger(exec2).Add(Entrega(exec2, e2, h1, h2));
        exec2.Concluir(Agora);
        reservas.Single(r => r.IdExecucao == exec2.Id).Liberar(Agora);
        var arquivo = Path.Combine(e2.Caminho, "codigo.txt");
        if (preparada)
        {
            File.WriteAllText(arquivo, "versão do index\n");
            RepositorioGitDeTeste.Git(e2.Caminho, "add", "codigo.txt");
        }
        File.WriteAllText(arquivo, "versão do arquivo\n");

        var resultado = await servico.PrepararBranchDaPrAsync([exec1.Id, exec2.Id], repo.Alias, branch, h1, Maquina);
        Assert.Equal("versão do arquivo\n", File.ReadAllText(arquivo));
        if (preparada)
        {
            Assert.Contains("index", resultado.Recusa);
            Assert.Contains("nada foi sobrescrito", resultado.Recusa);
            Assert.Equal(h2, RepositorioGitDeTeste.Git(e2.Caminho, "rev-parse", "HEAD"));
            Assert.Equal("versão do index", RepositorioGitDeTeste.Git(e2.Caminho, "show", ":codigo.txt"));
            Assert.Equal("", RepositorioGitDeTeste.Git(repo.Caminho, "for-each-ref", "refs/dante/"));
        }
        else
        {
            Assert.Null(resultado.Recusa);
            Assert.Equal(h1, RepositorioGitDeTeste.Git(e2.Caminho, "rev-parse", "HEAD"));
            Assert.Equal("versão do commit", RepositorioGitDeTeste.Git(repo.Caminho, "show", $"{h2}:codigo.txt"));
        }
    }

    private List<AprovacaoDeAcao> Ledger(Execucao execucao) =>
        ledgers.TryGetValue(execucao.Id, out var ledger) ? ledger : ledgers[execucao.Id] = [];

    // A entrega executada, com o resultado que ela registra (é dele que sai o commit gravado).
    private static AprovacaoDeAcao Entrega(Execucao execucao, WorktreePlanejada worktree, string baseDoCommit, string commit)
    {
        var aprovacao = Pedido(execucao, worktree, CatalogoDeAcoes.EntregarArtefatoDoRoteiro, EntregaDoArtefatoAppService.Capacidades,
            new() { ["artefato"] = new string('a', 64), ["autor_email"] = "dante@example.com", ["autor_nome"] = "dante", ["base"] = baseDoCommit,
                ["branch"] = worktree.Branch, ["mensagem"] = "correção" });
        aprovacao.Concluir($"Commit {commit} na branch {worktree.Branch} sobre {baseDoCommit[..12]}, sem push.", Agora);
        return aprovacao;
    }

    private static AprovacaoDeAcao Avanco(Execucao execucao, WorktreePlanejada worktree, string head, string commit, bool incerto)
    {
        var acao = CatalogoDeAcoes.AtualizarBranch;
        var parametros = acao.Parametros.ToDictionary(p => p.Nome, p => p.Nome switch
        {
            "branch" => worktree.Branch, "head" => head, "commit" => commit,
            _ => p.Tipo == TipoDeParametroDaAcao.ShaDeCommit ? head : p.Tipo == TipoDeParametroDaAcao.Inteiro ? "1" : "x"
        });
        if (!incerto)
            return AprovacaoDeAcao.Solicitar(Montar(execucao, worktree, acao, Dante.Application.IntegracaoDeCodigo.MutacoesDeCodigoAppService
                .Capacidades(acao), parametros), execucao, execucao, null, Agora);
        var aprovacao = Pedido(execucao, worktree, acao, Dante.Application.IntegracaoDeCodigo.MutacoesDeCodigoAppService.Capacidades(acao),
            parametros);
        aprovacao.MarcarIncerta("Push sem resposta.", null, Agora);
        return aprovacao;
    }

    private static AprovacaoDeAcao Pedido(Execucao execucao, WorktreePlanejada worktree, DefinicaoDeAcao acao,
        IEnumerable<string> capacidades, Dictionary<string, string> parametros)
    {
        var payload = Montar(execucao, worktree, acao, capacidades, parametros);
        var aprovacao = AprovacaoDeAcao.Solicitar(payload, execucao, execucao, null, Agora);
        aprovacao.Aprovar("telegram", 1, aprovacao.Hash, Agora);
        aprovacao.IniciarExecucao(payload, Agora);
        return aprovacao;
    }

    private static PayloadDaAcao Montar(Execucao execucao, WorktreePlanejada worktree, DefinicaoDeAcao acao,
        IEnumerable<string> capacidades, Dictionary<string, string> parametros) =>
        PayloadDaAcao.Montar(acao, execucao.Id, null, worktree.Alias, capacidades, SolicitanteDaAcao.Dono("telegram", 1),
            JsonSerializer.Serialize(parametros));

    // Uma vez da Issue com a worktree criada e reservada neste host. base/branch nulas: a primeira vez, do HEAD do checkout, branch nova.
    private async Task<(Execucao, WorktreePlanejada)> VezAsync(GerenciadorDeWorktreesGit gerenciador, RepositorioCadastrado repo,
        long numero, string? baseDaPr, string? branchDaPr, string? adotada = null)
    {
        var execucao = new Execucao(numero, TipoDeExecucao.Tarefa, "telegram", 1, "{}", "corrigir", Agora, idVersaoDoAgente: Guid.NewGuid());
        execucao.Iniciar(Agora);
        execucoes.Add(execucao);
        var planejada = await gerenciador.PlanejarAsync(repo, numero, "dev", shaBase: baseDaPr);
        if (branchDaPr is not null) planejada = planejada with { Branch = branchDaPr, Caminho = adotada ?? planejada.Caminho };
        await gerenciador.CriarOuAdotarAsync(planejada);
        var etapa = new EtapaDaExecucao(execucao, 1, TipoDeEtapa.TurnoDeAgente, true, PoliticaDeRetomada.ComConfirmacao, Agora);
        var reserva = new ReservaDeWorktree(execucao, etapa, planejada.Alias, true, planejada.CaminhoDoRepositorio, planejada.Caminho,
            planejada.Branch, planejada.ShaBase, Maquina, Agora);
        reserva.MarcarPronta(Agora);
        reservas.Add(reserva);
        return (execucao, planejada);
    }

    private static string Commitar(string worktree, string conteudo)
    {
        File.WriteAllText(Path.Combine(worktree, "codigo.txt"), conteudo + "\n");
        RepositorioGitDeTeste.Git(worktree, "add", "-A");
        RepositorioGitDeTeste.Git(worktree, "-c", "user.name=t", "-c", "user.email=t@t", "commit", "-q", "-m", conteudo);
        return RepositorioGitDeTeste.Git(worktree, "rev-parse", "HEAD");
    }

    private GerenciadorDeWorktreesGit Gerenciador(params RepositorioCadastrado[] repositorios) =>
        new(new OpcoesDeWorktrees { Raiz = temp.RaizDasWorktrees }, new CatalogoFixo(repositorios));

    private ReservasDeWorktreeAppService Servico(IGerenciadorDeWorktrees gerenciador) => new(
        Falso<IFilaDeTrabalho>.Criar((m, _) => m.Name == "get_Agora" ? Agora : throw new NotSupportedException(m.Name)).Servico,
        Falso<IExecucaoRepository>.Criar((m, argumentos) => m.Name == nameof(IExecucaoRepository.ObterPorIdAsync)
            ? Task.FromResult(execucoes.SingleOrDefault(e => e.Id == (Guid)argumentos[0]!)) : throw new NotSupportedException(m.Name)).Servico,
        Falso<IEtapaDaExecucaoRepository>.Criar((m, _) => throw new NotSupportedException(m.Name)).Servico,
        Falso<IReservaDeWorktreeRepository>.Criar((m, argumentos) => m.Name switch
        {
            nameof(IReservaDeWorktreeRepository.ListarDaExecucaoAsync) =>
                Task.FromResult<IReadOnlyList<ReservaDeWorktree>>(reservas.Where(r => r.IdExecucao == (Guid)argumentos[0]!).ToArray()),
            nameof(IReservaDeWorktreeRepository.ListarDoHostAsync) => Task.FromResult<IReadOnlyList<ReservaDeWorktree>>(reservas
                .Where(r => r.MaquinaDoWorker == (string)argumentos[0]! &&
                            ((IReadOnlyCollection<EstadoDaReservaDeWorktree>)argumentos[1]!).Contains(r.Estado)).ToArray()),
            nameof(IReservaDeWorktreeRepository.ListarCaminhosDoHostAsync) =>
                Task.FromResult<IReadOnlyList<string>>(reservas.Select(r => r.Caminho).ToArray()),
            _ => throw new NotSupportedException(m.Name)
        }).Servico,
        Falso<IEventoDeOrquestracaoRepository>.Criar((_, _) => Task.CompletedTask).Servico,
        Falso<IUnitOfWorkDaOrquestracao>.Criar((_, _) => Task.CompletedTask).Servico,
        gerenciador,
        aprovacoes: Falso<IAprovacaoDeAcaoRepository>.Criar((m, argumentos) => m.Name == nameof(IAprovacaoDeAcaoRepository.ListarDaExecucaoAsync)
            ? Task.FromResult<IReadOnlyList<AprovacaoDeAcao>>(ledgers.GetValueOrDefault((Guid)argumentos[0]!)?.ToArray() ?? [])
            : throw new NotSupportedException(m.Name)).Servico);
}
