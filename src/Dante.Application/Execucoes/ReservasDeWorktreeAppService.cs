using Dante.Application.Comum;
using Dante.Domain.Execucoes;

namespace Dante.Application.Execucoes;

public sealed class ReservasDeWorktreeAppService(
    IFilaDeTrabalho fila,
    IExecucaoRepository execucoes,
    IEtapaDaExecucaoRepository etapas,
    IReservaDeWorktreeRepository reservas,
    IEventoDeOrquestracaoRepository eventos,
    IUnitOfWorkDaOrquestracao unidade,
    IGerenciadorDeWorktrees gerenciador,
    OpcoesDeWorktrees? opcoesDoHost = null,
    IAprovacaoDeAcaoRepository? aprovacoes = null) : IReservasDeWorktreeAppService
{
    // Sem opções do host, os limites operacionais (global e por repositório = 1).
    private readonly OpcoesDeWorktrees opcoes = opcoesDoHost ?? new OpcoesDeWorktrees();

    public async Task<IReadOnlyList<WorktreeDaExecucaoDto>> ReservarAsync(PosseDoTrabalho posse, Guid idEtapa,
        IReadOnlyList<WorktreePlanejada> planejadas, string maquina, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(planejadas);
        ArgumentException.ThrowIfNullOrWhiteSpace(maquina);
        if (planejadas.Count == 0) throw new ArgumentException("Nenhuma worktree a reservar.", nameof(planejadas));
        if (planejadas.Select(p => p.Alias).Distinct(StringComparer.OrdinalIgnoreCase).Count() != planejadas.Count ||
            planejadas.Select(p => p.Caminho).Distinct(StringComparer.OrdinalIgnoreCase).Count() != planejadas.Count)
            throw new WorktreeInvalidaException("Repositórios repetidos na mesma execução.");
        IReadOnlyList<WorktreeDaExecucaoDto> resultado = [];
        await fila.GravarComPosseAsync(posse, async token =>
        {
            var etapa = await etapas.ObterPorIdAsync(idEtapa, token) ??
                throw new InvalidOperationException("Etapa não registrada no ledger.");
            var execucao = await execucoes.ObterPorIdAsync(etapa.IdExecucao, token) ??
                throw new InvalidOperationException("Execução não registrada no ledger.");
            if (!etapa.Escrita || !execucao.Nova || execucao.Terminal || etapa.Terminal)
                throw new InvalidOperationException("Só etapa de escrita de execução nova em andamento reserva worktree.");
            // Até o commit: nenhum outro processo conta ou insere reservas entre a contagem e a inserção.
            await reservas.TravarCapacidadeAsync(token);
            var existentes = await reservas.ListarDaExecucaoAsync(execucao.Id, token);
            var ativas = existentes.Where(r => r.Ativa).ToArray();
            await ConferirCapacidadeAsync(execucao.Id, maquina, planejadas.Select(p => p.CaminhoDoRepositorio), token);
            if (ativas.Length > 0)
            {
                // Outra tentativa da mesma execução (inclusive de outra geração depois de um lease vencido): as mesmas
                // reservas, nunca uma segunda worktree. O planejamento novo precisa coincidir exatamente.
                if (!Coincidem(ativas, planejadas))
                    throw new WorktreeInvalidaException("As worktrees já reservadas para esta execução diferem das planejadas.");
                resultado = ativas.Select(WorktreeDaExecucaoDto.De).ToArray();
                return;
            }
            // Caminho de reserva encerrada (falhou, preservada…) nunca é reutilizado.
            if (existentes.Any(r => planejadas.Any(p => string.Equals(p.Caminho, r.Caminho, StringComparison.OrdinalIgnoreCase))))
                throw new WorktreeInvalidaException("Uma worktree anterior desta execução ocupa o caminho; confira-a antes de tentar de novo.");
            var agora = fila.Agora;
            var novas = planejadas.Select((p, indice) => new ReservaDeWorktree(execucao, etapa, p.Alias, indice == 0,
                p.CaminhoDoRepositorio, p.Caminho, p.Branch, p.ShaBase, maquina, agora)).ToArray();
            foreach (var reserva in novas)
            {
                await reservas.AdicionarAsync(reserva, token);
                await eventos.AdicionarAsync(LiberacaoDeWorktrees.Evento(execucao, reserva,
                    TipoDeEventoDeOrquestracao.WorktreeReservada, agora), token);
            }
            await unidade.SalvarAlteracoesAsync(token);
            resultado = novas.Select(WorktreeDaExecucaoDto.De).ToArray();
        }, null, cancellationToken: cancellationToken);
        return resultado;
    }

    public async Task<IReadOnlyList<WorktreeDaExecucaoDto>> ReadquirirAsync(PosseDoTrabalho posse, Guid idEtapa,
        string maquina, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(maquina);
        IReadOnlyList<WorktreeDaExecucaoDto> resultado = [];
        await fila.GravarComPosseAsync(posse, async token =>
        {
            var etapa = await etapas.ObterPorIdAsync(idEtapa, token) ??
                throw new InvalidOperationException("Etapa não registrada no ledger.");
            var execucao = await execucoes.ObterPorIdAsync(etapa.IdExecucao, token) ??
                throw new InvalidOperationException("Execução não registrada no ledger.");
            if (!etapa.Escrita || !execucao.Nova || execucao.Terminal || etapa.Terminal)
                throw new InvalidOperationException("Só etapa de escrita de execução nova em andamento readquire worktree.");
            await reservas.TravarCapacidadeAsync(token);
            var ativas = (await reservas.ListarDaExecucaoAsync(execucao.Id, token)).Where(r => r.Ativa).ToArray();
            if (ativas.Length == 0 || ativas.Count(r => r.Principal) != 1)
                throw new WorktreeInvalidaException("A execução não tem a worktree reservada para continuar.");
            if (ativas.Any(r => !string.Equals(r.MaquinaDoWorker, maquina, StringComparison.Ordinal)))
                throw new WorktreeInvalidaException("A worktree da execução foi reservada em outro host.");
            await ConferirCapacidadeAsync(execucao.Id, maquina, ativas.Select(r => r.CaminhoDoRepositorio), token);
            // Dentro da trava: a reserva volta a ocupar capacidade antes de qualquer outra contagem.
            var agora = fila.Agora;
            foreach (var reserva in ativas.Where(r => r.Estado == EstadoDaReservaDeWorktree.AguardandoDecisao))
            {
                reserva.Readquirir();
                await eventos.AdicionarAsync(LiberacaoDeWorktrees.Evento(execucao, reserva,
                    TipoDeEventoDeOrquestracao.WorktreeReadquirida, agora), token);
            }
            await unidade.SalvarAlteracoesAsync(token);
            resultado = ativas.OrderByDescending(r => r.Principal).ThenBy(r => r.Alias, StringComparer.Ordinal)
                .Select(WorktreeDaExecucaoDto.De).ToArray();
        }, null, cancellationToken: cancellationToken);
        return resultado;
    }

    public async Task<IReadOnlyList<WorktreeDaExecucaoDto>> MarcarProntasAsync(PosseDoTrabalho posse, Guid idExecucao,
        CancellationToken cancellationToken = default)
    {
        IReadOnlyList<WorktreeDaExecucaoDto> resultado = [];
        await fila.GravarComPosseAsync(posse, async token =>
        {
            var execucao = await ExecucaoAsync(idExecucao, token);
            var ativas = (await reservas.ListarDaExecucaoAsync(idExecucao, token)).Where(r => r.Ativa).ToArray();
            if (ativas.Length == 0) throw new EscritaSemWorktreeException("nenhuma reserva ativa da execução");
            var agora = fila.Agora;
            foreach (var reserva in ativas.Where(r => r.Estado == EstadoDaReservaDeWorktree.Reservada))
            {
                reserva.MarcarPronta(agora);
                await eventos.AdicionarAsync(LiberacaoDeWorktrees.Evento(execucao, reserva,
                    TipoDeEventoDeOrquestracao.WorktreeCriada, agora), token);
            }
            await unidade.SalvarAlteracoesAsync(token);
            resultado = ativas.Select(WorktreeDaExecucaoDto.De).ToArray();
        }, null, cancellationToken: cancellationToken);
        return resultado;
    }

    public Task FalharAsync(PosseDoTrabalho posse, Guid idExecucao, string alias, string motivo,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(motivo);
        return fila.GravarComPosseAsync(posse, async token =>
        {
            var execucao = await ExecucaoAsync(idExecucao, token);
            var agora = fila.Agora;
            foreach (var reserva in (await reservas.ListarDaExecucaoAsync(idExecucao, token)).Where(r => r.Ativa))
            {
                if (string.Equals(reserva.Alias, alias, StringComparison.OrdinalIgnoreCase))
                {
                    reserva.Falhar(motivo, agora);
                    await eventos.AdicionarAsync(LiberacaoDeWorktrees.Evento(execucao, reserva,
                        TipoDeEventoDeOrquestracao.WorktreeFalhou, agora), token);
                }
                else
                {
                    reserva.Liberar(agora);
                    await eventos.AdicionarAsync(LiberacaoDeWorktrees.Evento(execucao, reserva,
                        TipoDeEventoDeOrquestracao.WorktreeLiberada, agora), token);
                }
            }
            await unidade.SalvarAlteracoesAsync(token);
        }, null, cancellationToken: cancellationToken);
    }

    public async Task<IReadOnlyList<WorktreeDaExecucaoDto>> ListarDaExecucaoAsync(Guid idExecucao,
        CancellationToken cancellationToken = default) =>
        (await reservas.ListarDaExecucaoAsync(idExecucao, cancellationToken)).Select(WorktreeDaExecucaoDto.De).ToArray();

    public async Task<RelatorioDeWorktreesDto> LimparAsync(string maquina, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(maquina);
        var liberadas = 0;
        // Coerência: reserva ativa de execução encerrada (a transição terminal normalmente já a liberou).
        foreach (var reserva in await reservas.ListarDoHostAsync(maquina,
                     [EstadoDaReservaDeWorktree.Reservada, EstadoDaReservaDeWorktree.Pronta,
                         EstadoDaReservaDeWorktree.AguardandoDecisao], cancellationToken))
        {
            var execucao = await execucoes.ObterPorIdAsync(reserva.IdExecucao, cancellationToken);
            if (execucao is not { Terminal: true }) continue;
            if (await GravarAsync(() =>
                {
                    reserva.Liberar(fila.Agora);
                    return eventos.AdicionarAsync(LiberacaoDeWorktrees.Evento(execucao, reserva,
                        TipoDeEventoDeOrquestracao.WorktreeLiberada, fila.Agora), cancellationToken);
                }, cancellationToken)) liberadas++;
        }
        var (removidas, preservadas, falhas) = (0, 0, 0);
        // O diretório que uma reserva ativa usa não sai do disco por outra reserva dele: a correção de uma PR devolvida adota a worktree que
        // a tentativa anterior deixou com trabalho não publicado (#240, AD-165).
        var emUso = (await reservas.ListarDoHostAsync(maquina, [EstadoDaReservaDeWorktree.Reservada, EstadoDaReservaDeWorktree.Pronta,
            EstadoDaReservaDeWorktree.AguardandoDecisao], cancellationToken)).Select(r => r.Caminho).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var reserva in await reservas.ListarDoHostAsync(maquina, [EstadoDaReservaDeWorktree.Liberada],
                     cancellationToken))
        {
            if (emUso.Contains(reserva.Caminho)) continue;
            var execucao = await ExecucaoAsync(reserva.IdExecucao, cancellationToken);
            DesfechoDaLimpeza desfecho;
            try
            {
                desfecho = await CommitEntregueAsync(reserva, cancellationToken) is { } commit
                    ? await gerenciador.RemoverEntregueAsync(Planejada(reserva), commit, cancellationToken)
                    // A escrita que terminou duas vezes sem alterar nada (#496, AD-162) deixa a worktree vazia para a retomada da
                    // escrita: removida, a mesma execução não teria onde continuar.
                    : reserva.Principal && execucao.Estado == EstadoDaExecucao.Falhou &&
                      RoteirosAppService.EscritaSemAlteracao(execucao.Erro)
                        ? new DesfechoDaLimpeza(false, PreservadaSemAlteracao)
                        : await gerenciador.RemoverSePossivelAsync(Planejada(reserva), cancellationToken);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                // Remoção que falhou (git indisponível, prazo): continua liberada e a próxima passada tenta de novo.
                falhas++;
                continue;
            }
            var gravada = await GravarAsync(() =>
            {
                var agora = fila.Agora;
                if (desfecho.Removida) reserva.MarcarRemovida(agora);
                else reserva.Preservar(desfecho.MotivoDaPreservacao ?? "Worktree preservada.", agora);
                return eventos.AdicionarAsync(LiberacaoDeWorktrees.Evento(execucao, reserva, desfecho.Removida
                    ? TipoDeEventoDeOrquestracao.WorktreeRemovida : TipoDeEventoDeOrquestracao.WorktreePreservada, agora),
                    cancellationToken);
            }, cancellationToken);
            if (!gravada) falhas++;
            else if (desfecho.Removida) removidas++;
            else preservadas++;
        }
        // As que já tinham sido preservadas antes de a PR abrir (#469, AD-148).
        foreach (var reserva in await reservas.ListarDoHostAsync(maquina, [EstadoDaReservaDeWorktree.Preservada], cancellationToken))
        {
            if (emUso.Contains(reserva.Caminho) || await CommitEntregueAsync(reserva, cancellationToken) is not { } commit) continue;
            DesfechoDaLimpeza desfecho;
            try
            {
                desfecho = await gerenciador.RemoverEntregueAsync(Planejada(reserva), commit, cancellationToken);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                falhas++;
                continue;
            }
            // Com algo fora do commit publicado, continua preservada com o motivo que já tinha.
            if (!desfecho.Removida) continue;
            if (await RemoverEntregueAsync(reserva, await ExecucaoAsync(reserva.IdExecucao, cancellationToken), cancellationToken)) removidas++;
            else falhas++;
        }
        var desconhecidos = gerenciador.ListarDiretoriosDesconhecidos(
            await reservas.ListarCaminhosDoHostAsync(maquina, cancellationToken));
        return new RelatorioDeWorktreesDto(liberadas, removidas, preservadas, falhas, desconhecidos);
    }

    internal const string PreservadaSemAlteracao =
        "Worktree preservada sem alterações: o implementador terminou duas vezes sem alterar nada, e a escrita pode ser retomada.";

    public async Task<BranchDaPrPreparada> PrepararBranchDaPrAsync(IReadOnlyList<Guid> execucoesAnteriores, string alias, string branch,
        string commitPublicado, string maquina, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(execucoesAnteriores);
        ArgumentException.ThrowIfNullOrWhiteSpace(branch);
        ArgumentException.ThrowIfNullOrWhiteSpace(commitPublicado);
        ArgumentException.ThrowIfNullOrWhiteSpace(maquina);
        string? adotada = null;
        string? preservado = null;
        var ativas = await reservas.ListarDoHostAsync(maquina, [EstadoDaReservaDeWorktree.Reservada, EstadoDaReservaDeWorktree.Pronta,
            EstadoDaReservaDeWorktree.AguardandoDecisao], cancellationToken);
        var execucoesDaBranch = execucoesAnteriores.Distinct().ToArray();
        var candidatas = new List<ReservaDeWorktree>();
        foreach (var idExecucao in execucoesDaBranch)
            candidatas.AddRange((await reservas.ListarDaExecucaoAsync(idExecucao, cancellationToken)).Where(r =>
                r.Branch == branch && string.Equals(r.Alias, alias, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(r.MaquinaDoWorker, maquina, StringComparison.Ordinal) &&
                r.Estado is not (EstadoDaReservaDeWorktree.Removida or EstadoDaReservaDeWorktree.Falhou)));
        // Primeiro as reservas ainda ativas das vezes anteriores: em curso, nada é tocado; encerradas, são liberadas antes de qualquer
        // decisão sobre o diretório, para que uma delas nunca pareça a worktree da própria correção.
        var liberadas = new HashSet<Guid>();
        foreach (var reserva in candidatas.Where(r => r.Ativa))
        {
            var execucao = await ExecucaoAsync(reserva.IdExecucao, cancellationToken);
            if (!execucao.Terminal)
                return new($"a worktree {reserva.Caminho} da execução {execucao.Codigo} ainda está em uso na branch {branch}");
            await GravarAsync(() =>
            {
                reserva.Liberar(fila.Agora);
                return eventos.AdicionarAsync(LiberacaoDeWorktrees.Evento(execucao, reserva, TipoDeEventoDeOrquestracao.WorktreeLiberada,
                    fila.Agora), cancellationToken);
            }, cancellationToken);
            liberadas.Add(reserva.Id);
        }
        // O diretório que uma reserva ativa de fora dessas vezes já usa (a própria correção, numa nova tentativa de preparar a worktree que
        // ela adotou) nunca sai do disco aqui.
        var emUso = ativas.Where(r => !liberadas.Contains(r.Id)).Select(r => r.Caminho).ToHashSet(StringComparer.OrdinalIgnoreCase);
        // Cada diretório é decidido uma vez, com todas as reservas que passaram por ele: uma correção que adotou a worktree de outra vez
        // tem reserva própria no mesmo caminho, e a prova do que está nele pode estar no ledger de qualquer uma delas.
        foreach (var diretorio in candidatas.GroupBy(r => r.Caminho, StringComparer.OrdinalIgnoreCase))
        {
            var doDiretorio = diretorio.ToArray();
            var reserva = doDiretorio[^1];
            if (emUso.Contains(diretorio.Key))
            {
                adotada ??= reserva.Caminho;
                continue;
            }
            var execucao = await ExecucaoAsync(reserva.IdExecucao, cancellationToken);
            var desfecho = await gerenciador.RemoverEntregueAsync(Planejada(reserva), commitPublicado, cancellationToken);
            if (desfecho.Removida)
            {
                // A remoção física já aconteceu: um conflito aqui é outra passada que gravou o mesmo desfecho.
                foreach (var removida in doDiretorio)
                    await RemoverEntregueAsync(removida, await ExecucaoAsync(removida.IdExecucao, cancellationToken), cancellationToken);
                continue;
            }
            // Exatamente no commit publicado, com o trabalho que a tentativa anterior não publicou: a correção continua nele, na mesma
            // worktree, sem remover nem descartar nada. O Git só monta a branch numa worktree, então nunca há duas a adotar.
            var head = adotada is null ? await gerenciador.LerHeadAsync(Planejada(reserva), cancellationToken) : null;
            if (head is not null && string.Equals(head, commitPublicado, StringComparison.OrdinalIgnoreCase))
            {
                adotada = reserva.Caminho;
                continue;
            }
            // Num commit que a entrega de uma das vezes que usaram este diretório gravou sobre o publicado e que nenhum avanço da branch levou
            // (nem pode levar) à PR, como depois da recusa do avanço: o ledger prova que ele é do D.A.N.T.E. e não está na PR. Ele fica
            // guardado numa ref própria, a branch volta ao commit publicado (o conteúdo entregue continua na worktree, como alteração) e a
            // correção continua nela. Nada é publicado nem apagado; qualquer outro commit continua recusando.
            var motivo = desfecho.MotivoDaPreservacao;
            if (head is not null && await EntregaNaoPublicadaAsync(doDiretorio, execucoesDaBranch, head, commitPublicado, cancellationToken))
            {
                var recuo = await gerenciador.RecuarAoPublicadoAsync(Planejada(reserva), head, commitPublicado, cancellationToken);
                if (recuo.Recusa is null)
                {
                    adotada = reserva.Caminho;
                    preservado = recuo.Preservado;
                    continue;
                }
                motivo = $"o commit entregue {head[..12]} não publicado não pôde ser guardado: {recuo.Recusa}";
            }
            return new($"a worktree {reserva.Caminho} da execução {execucao.Codigo} tem a branch {branch} e não foi removida " +
                $"({motivo}); nada foi sobrescrito");
        }
        return new(null, adotada) { Preservado = preservado };
    }

    // O commit em que a worktree está foi gravado pela entrega executada de uma das reservas deste diretório, como filho do commit publicado,
    // e nenhuma publicação ou avanço da branch dele foi executado, está em curso, pendente ou ficou incerto em nenhuma das vezes da Issue:
    // só existe nesta worktree.
    private async Task<bool> EntregaNaoPublicadaAsync(IReadOnlyList<ReservaDeWorktree> doDiretorio, IReadOnlyList<Guid> execucoesDaBranch,
        string head, string commitPublicado, CancellationToken cancellationToken)
    {
        if (aprovacoes is null) return false;
        static bool Igual(string? a, string? b) => a is not null && string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
        var provada = false;
        foreach (var reserva in doDiretorio.Where(r => r.Principal))
        {
            var entrega = (await aprovacoes.ListarDaExecucaoAsync(reserva.IdExecucao, cancellationToken)).LastOrDefault(a =>
                a.Alvo == reserva.Alias && Igual(EntregaDoArtefatoAppService.CommitEntregue(a), head) &&
                PayloadDaAcao.Parametro(a.Payload, "branch") == reserva.Branch);
            if (entrega is not null && Igual(PayloadDaAcao.Parametro(entrega.Payload, "base"), commitPublicado)) provada = true;
        }
        if (!provada) return false;
        foreach (var idExecucao in execucoesDaBranch.Union(doDiretorio.Select(r => r.IdExecucao)))
            if ((await aprovacoes.ListarDaExecucaoAsync(idExecucao, cancellationToken)).Any(a =>
                    (a.Acao == CatalogoDeAcoes.AtualizarBranch.Nome || a.Acao == CatalogoDeAcoes.PublicarBranch.Nome) &&
                    Igual(PayloadDaAcao.Parametro(a.Payload, "commit"), head) && a.Estado is not (EstadoDaAprovacaoDeAcao.Recusada or
                        EstadoDaAprovacaoDeAcao.Expirada or EstadoDaAprovacaoDeAcao.Cancelada or EstadoDaAprovacaoDeAcao.Falhou)))
                return false;
        return true;
    }

    private static WorktreePlanejada Planejada(ReservaDeWorktree r) => new(r.Alias, r.CaminhoDoRepositorio, r.Caminho, r.Branch, r.ShaBase);

    private Task<bool> RemoverEntregueAsync(ReservaDeWorktree reserva, Execucao execucao, CancellationToken cancellationToken) =>
        GravarAsync(() =>
        {
            var agora = fila.Agora;
            reserva.RemoverEntregue(agora);
            return eventos.AdicionarAsync(LiberacaoDeWorktrees.Evento(execucao, reserva, TipoDeEventoDeOrquestracao.WorktreeRemovida, agora),
                cancellationToken);
        }, cancellationToken);

    // O commit em que a PR da execução foi aberta, depois de o CI passar e a Issue ser encaminhada; antes disso, a worktree ainda pode
    // ser necessária. Nulo também com ação por terminar.
    private async Task<string?> CommitEntregueAsync(ReservaDeWorktree reserva, CancellationToken cancellationToken)
    {
        if (aprovacoes is null || !reserva.Principal) return null;
        var acoes = await aprovacoes.ListarDaExecucaoAsync(reserva.IdExecucao, cancellationToken);
        if (acoes.Any(a => a.Estado is EstadoDaAprovacaoDeAcao.Aprovada or EstadoDaAprovacaoDeAcao.EmExecucao)) return null;
        // A correção de uma PR devolvida (#240, AD-165) não abre PR nem encaminha: o que ela entregou é o commit do avanço executado da
        // branch da PR, e é nele que a worktree tem de estar para sair do disco.
        if (!acoes.Any(a => a.Acao == CatalogoDeAcoes.AbrirPullRequest.Nome) &&
            acoes.LastOrDefault(a => a.Acao == CatalogoDeAcoes.AtualizarBranch.Nome && a.Estado == EstadoDaAprovacaoDeAcao.Executada &&
                a.Alvo == reserva.Alias && PayloadDaAcao.Parametro(a.Payload, "branch") == reserva.Branch) is { } avanco)
            return PayloadDaAcao.Parametro(avanco.Payload, "commit");
        if (!acoes.Any(a => a.Acao == CatalogoDeAcoes.EncaminharParaRevisao.Nome && a.Estado == EstadoDaAprovacaoDeAcao.Executada)) return null;
        return acoes.LastOrDefault(a => a.Acao == CatalogoDeAcoes.AbrirPullRequest.Nome && a.Estado == EstadoDaAprovacaoDeAcao.Executada &&
            a.Alvo == reserva.Alias) is { } abertura ? PayloadDaAcao.Parametro(abertura.Payload, "commit") : null;
    }

    private async Task ConferirCapacidadeAsync(Guid idExecucao, string maquina, IEnumerable<string> repositorios,
        CancellationToken cancellationToken)
    {
        if (await reservas.ContarExecucoesEscrevendoAsync(maquina, idExecucao, cancellationToken) >= opcoes.LimiteGlobal)
            throw new CapacidadeDeWorktreesIndisponivelException(
                $"Limite global de execuções de escrita atingido ({opcoes.LimiteGlobal}).");
        foreach (var repositorio in repositorios.Distinct(StringComparer.OrdinalIgnoreCase))
            if (await reservas.ContarExecucoesEscrevendoNoRepositorioAsync(repositorio, idExecucao, cancellationToken) >=
                opcoes.LimitePorRepositorio)
                throw new CapacidadeDeWorktreesIndisponivelException(
                    $"Limite de execuções de escrita por repositório atingido ({opcoes.LimitePorRepositorio}).");
    }

    private static bool Coincidem(IReadOnlyCollection<ReservaDeWorktree> ativas, IReadOnlyList<WorktreePlanejada> planejadas) =>
        ativas.Count == planejadas.Count && planejadas.Select((p, indice) => (p, indice)).All(par => ativas.Any(r =>
            string.Equals(r.Alias, par.p.Alias, StringComparison.OrdinalIgnoreCase) && r.Principal == (par.indice == 0) &&
            r.Caminho == par.p.Caminho && r.CaminhoDoRepositorio == par.p.CaminhoDoRepositorio && r.Branch == par.p.Branch));

    private async Task<Execucao> ExecucaoAsync(Guid idExecucao, CancellationToken cancellationToken) =>
        await execucoes.ObterPorIdAsync(idExecucao, cancellationToken) ??
        throw new InvalidOperationException("Execução não registrada no ledger.");

    // Fora de posse (execução já encerrada): xmin decide; conflito significa que outra passada já gravou.
    private async Task<bool> GravarAsync(Func<Task> alteracao, CancellationToken cancellationToken)
    {
        try
        {
            await alteracao();
            await unidade.SalvarAlteracoesAsync(cancellationToken);
            return true;
        }
        catch (ConflitoDeConcorrenciaException)
        {
            return false;
        }
    }
}
