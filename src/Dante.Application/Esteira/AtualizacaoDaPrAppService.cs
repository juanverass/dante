using Dante.Application.Execucoes;
using Dante.Application.IntegracaoDeCodigo;
using Dante.Application.SegurancaDoBrain;
using Dante.Domain.Execucoes;

namespace Dante.Application.Esteira;

public sealed record AvancoDaAtualizacaoDto(TipoDePassoDaAtualizacao Passo, string Motivo, bool Mudou, TimeSpan? RepetirApos = null);

// A atualização das PRs entregues que ficaram atrás da branch principal (#423, AD-134). Neutro de host: quem marca o ritmo só
// chama AvancarAsync; nenhum host chama ainda.
public interface IAtualizacaoDaPrAppService
{
    // Um passo da PR de uma Issue entregue: lê o ledger, os eventos da atualização, o provedor e o Git, decide
    // (DecisaoDaAtualizacaoDaPr) e executa no máximo um efeito. Um reinício decide o mesmo.
    Task<AvancoDaAtualizacaoDto> AvancarAsync(Guid idIssueDaEsteira, CancellationToken cancellationToken = default);

    // O mesmo passo, conduzido por um host que tem sessões de agente: a rodada do implementador e a revisão usam a entrada/saída
    // entregue para esta chamada. Sem ela (a sobrecarga acima), esses dois passos recusam sem gravar nada.
    Task<AvancoDaAtualizacaoDto> AvancarAsync(Guid idIssueDaEsteira, AgentesDaAtualizacaoDaPr? agentes,
        CancellationToken cancellationToken = default);
}

// Sem conflito: o merge na worktree, a validação da AD-98 sobre o commit gravado e a atualização da branch da PR (AD-131) pelo
// gateway, sob a autorização prévia. Com conflito: uma rodada do implementador, validação e revisão no mesmo hash, e só então o
// merge resolvido. O limite por PR, a rodada única e a parada são contados pelos eventos AtualizacaoDaPr da execução: nada fica
// só em memória. Falta de uma dependência (Git fechado, worktree no host, base, validação, agentes, identidade Git) recusa no passo
// que precisa dela, sem efeito e sem alternativa; o mesmo passo volta quando ela existir.
public sealed class AtualizacaoDaPrAppService(
    IIssueDaEsteiraRepository issues,
    IAutorizacaoPreviaRepository autorizacoes,
    IExecucaoRepository execucoes,
    IAprovacaoDeAcaoRepository aprovacoes,
    IReservaDeWorktreeRepository reservas,
    IEventoDeOrquestracaoRepository eventos,
    IFilaDeTrabalho fila,
    IUnitOfWorkDaOrquestracao unidade,
    IRepositoriosDeCodigo repositorios,
    IProvedorDeCodigo provedor,
    IMutacoesDeCodigoAppService mutacoes,
    IAprovacoesDeAcaoAppService gateway,
    IConsumidorDeAcoesAprovadas consumidor,
    IIntegracaoDaBranchPrincipal? integracao = null,
    IBaseDoRepositorio? baseDoRepositorio = null,
    IValidacaoDoArtefato? validacao = null,
    OpcoesDaEntrega? entrega = null,
    IdentidadeDoProcessador? identidade = null) : IAtualizacaoDaPrAppService
{
    private static readonly TimeSpan Reconsulta = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan JanelaDeConferencia = TimeSpan.FromMinutes(10);
    // Cada diferença entregue ao revisor (os dois lados e a resolução) vai até aqui; a da resolução precisa caber inteira.
    internal const int LimiteDoDiffNaRevisao = 120_000;

    public Task<AvancoDaAtualizacaoDto> AvancarAsync(Guid idIssueDaEsteira, CancellationToken cancellationToken = default) =>
        AvancarAsync(idIssueDaEsteira, null, cancellationToken);

    public async Task<AvancoDaAtualizacaoDto> AvancarAsync(Guid idIssueDaEsteira, AgentesDaAtualizacaoDaPr? agentes,
        CancellationToken cancellationToken = default)
    {
        if (await issues.ObterPorIdAsync(idIssueDaEsteira, cancellationToken) is not
            { Estado: EstadoDaIssueDaEsteira.Entregue, PullRequest: { } pr } issue)
            return Nada("nenhuma PR entregue a atualizar");
        if (await autorizacoes.ObterPorIdAsync(issue.IdAutorizacao, cancellationToken) is not { } autorizacao ||
            !autorizacao.Cobre(CatalogoDeAcoes.AtualizarBranch.Nome, issue.Alias, fila.Agora))
            return Recusa(SemAutorizacao);
        var execucao = await execucoes.ObterPorIdAsync(issue.IdExecucao, cancellationToken) ??
            throw new InvalidOperationException("Execução não registrada.");
        if (integracao is null) return Recusa("a integração da branch principal não está disponível neste host");
        var reserva = (await reservas.ListarDaExecucaoAsync(execucao.Id, cancellationToken))
            .SingleOrDefault(r => r.Principal && r.Alias == issue.Alias);
        if (reserva is not { Estado: EstadoDaReservaDeWorktree.Liberada or EstadoDaReservaDeWorktree.Preservada } ||
            reserva.MaquinaDoWorker != (identidade?.Host ?? Environment.MachineName))
            return Recusa("a worktree da execução não está disponível neste host");
        var worktree = WorktreeDaExecucaoDto.De(reserva).Planejada;
        var branch = reserva.Branch;

        // Um passo de cada vez por PR, entre processos do host: quem chega com outro em curso (a rodada do implementador escrevendo,
        // uma validação, uma revisão, uma publicação) espera, sem ler nem gravar nada. A trava cobre ler (o ledger e os eventos),
        // decidir, gravar e executar: nada lido antes dela decide o passo, então um head publicado por quem segurava a trava, ou
        // um pedido que ele acabou de gravar, é sempre visto. Uma rodada começada e sem término registrado, vista por quem obteve a
        // trava, não está mais escrevendo.
        IAsyncDisposable? trava;
        try
        {
            trava = await integracao.TravarAtualizacaoAsync(worktree, cancellationToken);
        }
        catch (Exception falha) when (falha is WorktreeInvalidaException or IOException or UnauthorizedAccessException)
        {
            return Recusa("a worktree da execução não pôde ser conferida neste host");
        }
        if (trava is null)
            return new(TipoDePassoDaAtualizacao.Aguardar, "outro passo da atualização desta PR está em curso", false, Reconsulta);
        await using (trava)
            return await AvancarTravadoAsync(execucao, issue, pr, branch, worktree, agentes, cancellationToken);
    }

    // A vigência lida agora do banco, nunca da entidade lida antes da trava: o dono pode ter pausado ou revogado a autorização
    // enquanto esta chamada esperava. Nula, nada é escrito: nem na worktree, nem na branch, nem nos eventos.
    private async Task<AutorizacaoPrevia?> VigenteAsync(IssueDaEsteira issue, CancellationToken cancellationToken) =>
        await autorizacoes.LerAtualAsync(issue.IdAutorizacao, cancellationToken) is { } atual &&
        atual.Cobre(CatalogoDeAcoes.AtualizarBranch.Nome, issue.Alias, fila.Agora) ? atual : null;

    private const string SemAutorizacao = "a autorização prévia em vigor não cobre a atualização da branch da PR";

    private async Task<AvancoDaAtualizacaoDto> AvancarTravadoAsync(Execucao execucao,
        IssueDaEsteira issue, int pr, string branch, WorktreePlanejada worktree, AgentesDaAtualizacaoDaPr? agentes,
        CancellationToken cancellationToken)
    {
        if (await VigenteAsync(issue, cancellationToken) is not { } autorizacao) return Recusa(SemAutorizacao);
        var dono = new ProprietarioDaExecucao(autorizacao.CanalDoDono, autorizacao.IdDoDono);
        var ledger = (await aprovacoes.ListarDaExecucaoAsync(execucao.Id, cancellationToken)).Where(a => a.Alvo == issue.Alias).ToArray();
        if (!ledger.Any(a => ProvaDaAbertura.Comprova(a, pr, branch)))
            return Nada("a PR não foi aberta pelo D.A.N.T.E. nesta execução; nada é atualizado");
        var passos = RegistroDaAtualizacaoDaPr.Ler(await eventos.ListarDaExecucaoAsync(execucao.Id, cancellationToken), pr);

        // Parada sem head conhecido (o ledger não sustentou a leitura): só o dono destrava.
        if (passos.LastOrDefault() is { Fase: FaseDaAtualizacao.Parada, Head: null } semHead)
            return Nada($"aguardando o dono: {semHead.Motivo ?? "pendência"}");
        FatosLidos lidos;
        try
        {
            lidos = await LerAsync(issue, pr, branch, worktree, ledger, passos, cancellationToken);
        }
        catch (DependenciaIndisponivelException falta)
        {
            return Recusa(falta.Message);
        }
        catch (FalhaNoProvedorDeCodigoException falha)
        {
            return new(TipoDePassoDaAtualizacao.Aguardar, falha.Message, false, falha.RepetirApos ?? Reconsulta);
        }
        catch (InvalidOperationException recusa)
        {
            return await PararAsync(execucao, pr, null, null, recusa.Message, cancellationToken);
        }
        var passo = DecisaoDaAtualizacaoDaPr.Decidir(lidos.Fatos);
        // A leitura pode ter esperado o provedor: a vigência é conferida de novo, logo antes do passo que escreve.
        if (passo.Tipo is not (TipoDePassoDaAtualizacao.Nada or TipoDePassoDaAtualizacao.Aguardar) &&
            await VigenteAsync(issue, cancellationToken) is null)
            return Recusa(SemAutorizacao);
        try
        {
            return passo.Tipo switch
            {
                TipoDePassoDaAtualizacao.Nada => Nada(passo.Motivo),
                TipoDePassoDaAtualizacao.Aguardar => new(passo.Tipo, passo.Motivo, false, Reconsulta),
                TipoDePassoDaAtualizacao.ChamarPessoa =>
                    await PararAsync(execucao, pr, lidos.Head, lidos.PrincipalAgora, passo.Motivo, cancellationToken),
                TipoDePassoDaAtualizacao.Integrar => await IntegrarAsync(execucao, issue, pr, worktree, lidos, cancellationToken),
                TipoDePassoDaAtualizacao.CorrigirConflito =>
                    await CorrigirAsync(execucao, pr, worktree, lidos.Ciclo!, agentes, cancellationToken),
                TipoDePassoDaAtualizacao.Validar => await ValidarAsync(execucao, issue, pr, worktree, lidos, cancellationToken),
                TipoDePassoDaAtualizacao.Revisar => await RevisarAsync(execucao, pr, worktree, lidos, agentes, cancellationToken),
                TipoDePassoDaAtualizacao.Concluir => await ConcluirAsync(execucao, issue, pr, worktree, lidos, cancellationToken),
                TipoDePassoDaAtualizacao.Publicar => await PublicarAsync(dono, execucao, issue, pr, branch, passo, cancellationToken),
                _ => Nada(passo.Motivo)
            };
        }
        catch (FalhaNoProvedorDeCodigoException falha) when (falha.RepetirApos is not null ||
            falha.Motivo is MotivoDaFalhaDeCodigo.Indisponivel or MotivoDaFalhaDeCodigo.LimiteDeTaxa)
        {
            return new(passo.Tipo, falha.Message, false, falha.RepetirApos ?? Reconsulta);
        }
        catch (Exception recusa) when (recusa is InvalidOperationException or ArgumentException or FalhaNoProvedorDeCodigoException)
        {
            // Recusa de um caso de uso com o motivo (a PR mudou, commit de outra pessoa, artefato alterado): do dono.
            return await PararAsync(execucao, pr, lidos.Head, lidos.PrincipalAgora, recusa.Message, cancellationToken);
        }
    }

    // ---- fatos ----

    private sealed record FatosLidos(FatosDaAtualizacaoDaPr Fatos, string Head, string PrincipalAgora, string BranchPadrao,
        CicloDaAtualizacao? Ciclo, ArtefatoLido? Artefato = null);

    // O artefato a validar, revisar e publicar, lido de uma vez pelo Git fechado: o hash contra o head publicado e a árvore exata
    // que a validação recebe. SemDiferenca: a árvore é a da principal.
    private sealed record ArtefatoLido(string Hash, string Arvore, bool SemDiferenca);

    private async Task<FatosLidos> LerAsync(IssueDaEsteira issue, int pr, string branch, WorktreePlanejada worktree,
        IReadOnlyList<AprovacaoDeAcao> ledger, IReadOnlyList<PassoRegistradoDaAtualizacao> passos,
        CancellationToken cancellationToken)
    {
        var cadastrado = repositorios.Resolver(issue.Alias);
        var lido = await provedor.ObterRepositorioAsync(cadastrado, cancellationToken);
        var repositorio = lido.Repositorio;
        var pull = await provedor.ObterPullRequestAsync(repositorio, pr, cancellationToken);
        var remoto = await provedor.ObterShaDaBranchAsync(repositorio, branch, cancellationToken);
        // Um avanço sem resposta cujo commit a branch mostra agora aconteceu (AD-144).
        var confirmadas = CadeiaDePublicacao.Incertas(ledger, branch)
            .Where(a => PayloadDaAcao.Parametro(a.Payload, "commit") == remoto).Select(a => a.Id).ToHashSet();
        var cadeia = CadeiaDePublicacao.De(ledger, branch, confirmadas) ??
            throw new InvalidOperationException($"A branch {branch} não foi publicada pelo D.A.N.T.E.; nada é atualizado.");
        var head = cadeia.Head;
        var aberta = pull.Estado == EstadoDoPullRequestDeCodigo.Aberto && !pull.DeFork && pull.BranchDoHead == branch &&
            pull.BranchDaBase == lido.BranchPadrao;
        var alheio = pull.ShaDoHead != head || remoto != head;

        // Publicado é o que a cadeia comprovada do ledger contém além da publicação original: avanços executados e incertos que o
        // remoto mostrou ou que um avanço seguinte pressupõe. Um avanço incerto comprovado continua contado depois que a branch andou.
        var avancados = cadeia.Commits.Skip(1).ToHashSet(StringComparer.Ordinal);
        bool Publicado(string? commit) => commit is not null && avancados.Contains(commit);
        var publicadas = CicloDaAtualizacao.Todos(passos).Select(c => c.Commit).Where(Publicado).Distinct().Count();
        var ciclo = CicloDaAtualizacao.Ultimo(passos);
        if (ciclo is not null && (ciclo.Parado || Publicado(ciclo.Commit))) ciclo = null;
        var (etapa, motivo) = ciclo?.Etapa() ?? (EtapaDaAtualizacao.Nenhuma, null);
        var principalAgora = lido.ShaDaBranchPadrao;
        var aguardando = passos.LastOrDefault() is { Fase: FaseDaAtualizacao.Parada } parada &&
                         parada.Principal == principalAgora && parada.Head == head ? parada.Motivo ?? "pendência" : null;

        var fatos = new FatosDaAtualizacaoDaPr
        {
            PrDoDante = true,
            PrAberta = aberta,
            Situacao = SituacaoFrenteAPrincipal.Desconhecida,
            CommitAlheio = alheio,
            AtualizacoesPublicadas = publicadas,
            AguardandoDono = aguardando,
            Etapa = etapa,
            Motivo = motivo,
            Migrations = ciclo?.Inicio.Migrations ?? [],
            MigrationsNaoListadas = ciclo is null ? 0 : Math.Max(0, ciclo.TotalDeMigrations - ciclo.Inicio.Migrations.Count)
        };
        if (!aberta || aguardando is not null || alheio) return new(fatos, head, principalAgora, lido.BranchPadrao, ciclo);

        if (ciclo is null)
        {
            // A detecção depois de um merge na principal: o commit dela vem do provedor e é trazido ao repositório cadastrado.
            if (baseDoRepositorio is null)
                throw new DependenciaIndisponivelException("o commit da branch principal não pode ser trazido neste host");
            try
            {
                await baseDoRepositorio.GarantirAsync(issue.Alias, principalAgora, cancellationToken);
            }
            catch (InvalidOperationException falha)
            {
                throw new DependenciaIndisponivelException(falha.Message);
            }
            var avaliacao = await integracao!.AvaliarAsync(worktree, head, principalAgora, cancellationToken);
            return new(fatos with { Situacao = avaliacao.Situacao }, head, principalAgora, lido.BranchPadrao, null);
        }

        var validada = ciclo.UltimaValidacao;
        var revisada = ciclo.UltimaRevisao;
        // O ciclo partiu de outro head: o artefato não é mais o desta PR.
        var artefato = ciclo.Head != head ? null : await ArtefatoAsync(worktree, ciclo, etapa, cancellationToken);
        fatos = fatos with
        {
            RodadaDoImplementadorFeita = ciclo.RodadaFeita,
            FalhaDaRodada = ciclo.FalhaDaRodada,
            HashValidado = validada?.Hash,
            ArvoreValidada = validada?.Arvore,
            Validacao = validada?.Situacao,
            HashRevisado = revisada?.Hash,
            ArvoreRevisada = revisada?.Arvore,
            RevisaoAprovada = revisada?.Aprovada,
            FalhaDaRevisao = revisada is { Aprovada: null } ? revisada.Motivo ?? "sem veredito" : null,
            HashAtual = artefato?.Hash,
            ArvoreAtual = artefato?.Arvore,
            SemDiferenca = artefato?.SemDiferenca ?? false
        };
        if (etapa is EtapaDaAtualizacao.Integrada or EtapaDaAtualizacao.Concluida && ciclo.Commit is { } commit)
            fatos = fatos with { Publicacao = await PublicacaoAsync(ledger, commit, cancellationToken) };
        return new(fatos, head, principalAgora, lido.BranchPadrao, ciclo, artefato);
    }

    // A resolução na worktree, ou o commit de merge gravado: este só vale se é o registrado, com o head e a principal do ciclo
    // como pais, e a worktree está limpa nele. A árvore e o hash vêm da mesma leitura: o que a validação recebe é o que tem o hash.
    private async Task<ArtefatoLido?> ArtefatoAsync(WorktreePlanejada worktree, CicloDaAtualizacao ciclo, EtapaDaAtualizacao etapa,
        CancellationToken cancellationToken)
    {
        try
        {
            switch (etapa)
            {
                case EtapaDaAtualizacao.EmConflito when ciclo.RodadaFeita && ciclo.Arvore is { } arvore:
                    var resolucao = await integracao!.LerResolucaoAsync(worktree, new(ciclo.Head, ciclo.Principal, arvore),
                        cancellationToken);
                    return new(resolucao.Hash, resolucao.Arvore, resolucao.SemDiferenca);
                case EtapaDaAtualizacao.Integrada or EtapaDaAtualizacao.Concluida when ciclo.Commit is { } commit:
                    var merge = await integracao!.LerMergeAsync(worktree, ciclo.Head, cancellationToken);
                    return merge.Commit == commit && merge.Limpa && merge.Pais.SequenceEqual([ciclo.Head, ciclo.Principal]) &&
                           merge.Arvore == ciclo.ArvoreDoCommit
                        ? new(merge.Hash, merge.Arvore, merge.SemDiferenca) : null;
                default:
                    return null;
            }
        }
        catch (WorktreeInvalidaException)
        {
            return null;
        }
    }

    private async Task<SituacaoDaAcao?> PublicacaoAsync(IReadOnlyList<AprovacaoDeAcao> ledger, string commit,
        CancellationToken cancellationToken)
    {
        var doCommit = ledger.Where(a => a.Acao == CatalogoDeAcoes.AtualizarBranch.Nome &&
            PayloadDaAcao.Parametro(a.Payload, "commit") == commit).OrderBy(a => a.CriadaEm).ToArray();
        if (doCommit.Length == 0) return null;
        var ultima = doCommit[^1];
        var semEfeito = doCommit.Count(a => a.Estado is EstadoDaAprovacaoDeAcao.Falhou or EstadoDaAprovacaoDeAcao.Cancelada or
            EstadoDaAprovacaoDeAcao.Expirada);
        ConferenciaDoEfeito? conferencia = null;
        if (ultima.Estado == EstadoDaAprovacaoDeAcao.Incerto)
            conferencia = await mutacoes.EfeitoConfirmadoAsync(ultima, cancellationToken) == true ? ConferenciaDoEfeito.Confirmado
                : fila.Agora - (ultima.EncerradaEm ?? ultima.CriadaEm) >= JanelaDeConferencia ? ConferenciaDoEfeito.NaoConfirmado
                : ConferenciaDoEfeito.Pendente;
        return new SituacaoDaAcao(ultima.Id, ultima.Estado, ultima.Motivo, semEfeito) { Conferencia = conferencia };
    }

    // ---- passos ----

    private async Task<AvancoDaAtualizacaoDto> IntegrarAsync(Execucao execucao, IssueDaEsteira issue, int pr,
        WorktreePlanejada worktree, FatosLidos lidos, CancellationToken cancellationToken)
    {
        if (entrega?.Autor is not { } autor) return Recusa(EntregaDoArtefatoAppService.SemIdentidade);
        var (head, principal) = (lidos.Head, lidos.PrincipalAgora);
        var desfecho = await integracao!.IntegrarAsync(worktree, new PedidoDeIntegracaoDto(head, principal, autor,
            Mensagem(issue, lidos.BranchPadrao, worktree.Branch)), cancellationToken);
        var registro = desfecho switch
        {
            DesfechoDaIntegracaoDto.EmDia => null,
            DesfechoDaIntegracaoDto.Integrada i => new PassoRegistradoDaAtualizacao(FaseDaAtualizacao.Integrada, pr)
            {
                Commit = i.Commit, Arvore = i.Arvore
            },
            DesfechoDaIntegracaoDto.EmConflito c => new PassoRegistradoDaAtualizacao(FaseDaAtualizacao.EmConflito, pr)
            {
                Arvore = c.ArvoreDoMerge, Conflitos = c.Arquivos
            },
            DesfechoDaIntegracaoDto.ConflitoEmMigration m => new PassoRegistradoDaAtualizacao(FaseDaAtualizacao.ConflitoEmMigration, pr)
            {
                Conflitos = m.Arquivos, Migrations = m.Migrations
            },
            DesfechoDaIntegracaoDto.Recusada r => new PassoRegistradoDaAtualizacao(FaseDaAtualizacao.Recusada, pr) { Motivo = r.Motivo },
            DesfechoDaIntegracaoDto.Incerta i => new PassoRegistradoDaAtualizacao(FaseDaAtualizacao.Incerta, pr) { Motivo = i.Motivo },
            _ => new PassoRegistradoDaAtualizacao(FaseDaAtualizacao.Incerta, pr) { Motivo = "desfecho desconhecido da integração" }
        };
        if (registro is null) return Nada("a PR já está em dia com a branch principal");
        await RegistrarAsync(execucao, registro with { Head = head, Principal = principal }, cancellationToken);
        return new(TipoDePassoDaAtualizacao.Integrar, $"integração: {registro.Fase}", true);
    }

    // A rodada começa registrada: se o processo cair no meio, ela conta como feita, e nunca há uma segunda. Só começa depois de as
    // dependências dela estarem de pé (falta de host não gasta a rodada) e com a lista inteira dos conflitos, recalculada do Git
    // quando o evento guardou só parte dela. O término fica registrado com a falha, se houve; o cancelamento (o host parando)
    // deixa a rodada sem término, e quem obtiver a trava depois a lê como interrompida.
    private async Task<AvancoDaAtualizacaoDto> CorrigirAsync(Execucao execucao, int pr, WorktreePlanejada worktree,
        CicloDaAtualizacao ciclo, AgentesDaAtualizacaoDaPr? agentes, CancellationToken cancellationToken)
    {
        if (agentes is null) return Recusa("a rodada do implementador para o conflito não está disponível neste host");
        if (await agentes.ImpedimentoAsync(execucao.Id, PapelNaAtualizacao.Implementador, cancellationToken) is { } impedimento)
            return Recusa(impedimento);
        var arquivos = await ConflitosAsync(worktree, ciclo, cancellationToken);
        await RegistrarAsync(execucao, Do(ciclo, FaseDaAtualizacao.RodadaIniciada, pr) with { Origem = identidade?.Origem },
            cancellationToken);
        ResultadoDaRodadaDto rodada;
        try
        {
            rodada = await agentes.ResolverConflitoAsync(new PedidoDeResolucaoDeConflitoDto(execucao.Id, worktree, pr, ciclo.Head,
                ciclo.Principal, arquivos), cancellationToken);
        }
        catch (Exception erro) when (erro is not OperationCanceledException)
        {
            rodada = ResultadoDaRodadaDto.Falhou($"a sessão do implementador falhou ({erro.GetType().Name})");
        }
        await RegistrarAsync(execucao, Do(ciclo, FaseDaAtualizacao.RodadaConcluida, pr) with
        {
            Iniciada = rodada.Iniciada, Motivo = rodada.Falha
        }, CancellationToken.None);
        // Sem sessão aberta, nada foi escrito: a mesma rodada volta quando a vaga, a cota ou a credencial existirem.
        if (!rodada.Iniciada)
            return new(TipoDePassoDaAtualizacao.CorrigirConflito, $"recusado: {rodada.Falha ?? "a sessão não abriu"}", false, Reconsulta);
        return new(TipoDePassoDaAtualizacao.CorrigirConflito, rodada.Falha ?? "rodada do implementador concluída", true);
    }

    // A lista completa dos conflitos da integração: a do evento, se coube inteira, ou a recalculada do Git, que precisa ser a mesma
    // (mesma árvore do merge, mesmo total e mesmo hash da lista registrados). Qualquer diferença é do dono.
    private async Task<IReadOnlyList<string>> ConflitosAsync(WorktreePlanejada worktree, CicloDaAtualizacao ciclo,
        CancellationToken cancellationToken)
    {
        var total = ciclo.Inicio.TotalDeConflitos ?? ciclo.Conflitos.Count;
        var hash = ciclo.Inicio.HashDosConflitos ?? RegistroDaAtualizacaoDaPr.HashDaLista(ciclo.Conflitos);
        if (ciclo.ConflitosCompletos && RegistroDaAtualizacaoDaPr.HashDaLista(ciclo.Conflitos) == hash) return ciclo.Conflitos;
        var avaliacao = await integracao!.AvaliarAsync(worktree, ciclo.Head, ciclo.Principal, cancellationToken);
        if (avaliacao is not { Situacao: SituacaoFrenteAPrincipal.EmConflito } || avaliacao.Arvore != ciclo.Arvore ||
            avaliacao.Conflitos.Count != total || RegistroDaAtualizacaoDaPr.HashDaLista(avaliacao.Conflitos) != hash)
            throw new InvalidOperationException("A lista de conflitos recalculada não é a da integração registrada" +
                (avaliacao.Motivo is { } motivo ? $" ({motivo})" : "") + "; nada foi entregue ao implementador.");
        return avaliacao.Conflitos;
    }

    // Build e testes no artefato exato: o hash é relido depois, e só é registrado se não mudou durante a validação.
    private async Task<AvancoDaAtualizacaoDto> ValidarAsync(Execucao execucao, IssueDaEsteira issue, int pr, WorktreePlanejada worktree,
        FatosLidos lidos, CancellationToken cancellationToken)
    {
        if (validacao is null) return Recusa("a validação de build e testes não está disponível neste host");
        var ciclo = lidos.Ciclo!;
        if (lidos.Artefato is not { } artefato) return Recusa("o artefato da atualização não pôde ser lido");
        var hash = artefato.Hash;
        // As validações seguidas deste hash que não puderam rodar: a próxima espera, como na revalidação do roteiro (AD-148).
        var indisponiveis = new List<PassoRegistradoDaAtualizacao>();
        foreach (var anterior in ciclo.Passos.Reverse().Where(p => p.Fase == FaseDaAtualizacao.Validada))
        {
            if (anterior.Hash != hash || anterior.Situacao != SituacaoDaValidacao.Indisponivel) break;
            indisponiveis.Add(anterior);
        }
        if (indisponiveis.Count > 0 &&
            indisponiveis[0].Quando + RoteirosAppService.EsperaDaValidacao(indisponiveis.Count) is var proxima && proxima > fila.Agora)
            return new(TipoDePassoDaAtualizacao.Aguardar, "a validação não pôde rodar; o host tenta de novo", false, proxima - fila.Agora);
        // A AD-98 sobre a árvore exata do artefato, com o head publicado como HEAD: nem a base original da worktree, nem os arquivos
        // dela por cima, nem limpeza de ignorados. O que roda é o que tem este hash.
        var resultado = validacao.Configurada(issue.Alias)
            ? await validacao.ValidarArvoreAsync(worktree, ciclo.Head, artefato.Arvore, hash, cancellationToken)
            : new ResultadoDaValidacaoDto(SituacaoDaValidacao.NaoConfigurada, hash);
        var (etapa, _) = ciclo.Etapa();
        if (resultado.HashDoArtefato != hash || await ArtefatoAsync(worktree, ciclo, etapa, cancellationToken) is not { } depois ||
            depois.Hash != hash || depois.Arvore != artefato.Arvore)
            return new(TipoDePassoDaAtualizacao.Validar, "o artefato mudou durante a validação; ela roda de novo", false);
        await RegistrarAsync(execucao, Do(ciclo, FaseDaAtualizacao.Validada, pr) with
        {
            Hash = hash, Arvore = artefato.Arvore, Situacao = resultado.Situacao,
            Commit = etapa == EtapaDaAtualizacao.EmConflito ? null : ciclo.Commit
        }, cancellationToken);
        return new(TipoDePassoDaAtualizacao.Validar, $"validação: {resultado.Situacao}", true);
    }

    // O revisor não lê o Git (a sessão é confinada à worktree): recebe os dois lados do merge e todas as mudanças da resolução sobre
    // o merge automático, calculadas aqui pelo Git fechado. Uma resolução que não cabe inteira no pedido não é revisada pela
    // metade: é do dono. O veredito só é registrado se o artefato (hash e árvore) é o mesmo depois da revisão.
    private async Task<AvancoDaAtualizacaoDto> RevisarAsync(Execucao execucao, int pr, WorktreePlanejada worktree, FatosLidos lidos,
        AgentesDaAtualizacaoDaPr? agentes, CancellationToken cancellationToken)
    {
        if (agentes is null) return Recusa("a revisão da resolução não está disponível neste host");
        if (await agentes.ImpedimentoAsync(execucao.Id, PapelNaAtualizacao.Revisor, cancellationToken) is { } impedimento)
            return Recusa(impedimento);
        var ciclo = lidos.Ciclo!;
        if (lidos.Artefato is not { } artefato) return Recusa("o artefato da atualização não pôde ser lido");
        var hash = artefato.Hash;
        var arquivos = await ConflitosAsync(worktree, ciclo, cancellationToken);
        DiferencasDaResolucaoDto diferencas;
        try
        {
            diferencas = await integracao!.DiferencasAsync(worktree, new ReferenciaDoMergeDto(ciclo.Head, ciclo.Principal, ciclo.Arvore!),
                artefato.Arvore, LimiteDoDiffNaRevisao, cancellationToken);
        }
        catch (WorktreeInvalidaException)
        {
            return Recusa("as diferenças da resolução não puderam ser lidas na worktree");
        }
        if (diferencas.Resolucao.Cortado)
        {
            await RegistrarAsync(execucao, Do(ciclo, FaseDaAtualizacao.Revisada, pr) with
            {
                Hash = hash, Arvore = artefato.Arvore,
                Motivo = $"a resolução muda mais do que cabe na revisão ({diferencas.Resolucao.Arquivos.Count} arquivo(s)); " +
                         "nenhuma revisão parcial"
            }, cancellationToken);
            return new(TipoDePassoDaAtualizacao.Revisar, "revisão sem veredito: a resolução não cabe inteira no pedido", true);
        }
        RevisaoDaAtualizacaoDto revisao;
        try
        {
            revisao = await agentes.RevisarAsync(new PedidoDeRevisaoDaAtualizacaoDto(execucao.Id, worktree, pr, ciclo.Head,
                ciclo.Principal, hash, arquivos) { Arvore = artefato.Arvore, Diferencas = diferencas }, cancellationToken);
        }
        catch (Exception erro) when (erro is not OperationCanceledException)
        {
            revisao = RevisaoDaAtualizacaoDto.SemVeredito(hash, $"a sessão do revisor falhou ({erro.GetType().Name})");
        }
        var (etapa, _) = ciclo.Etapa();
        if (revisao.HashRevisado != hash || await ArtefatoAsync(worktree, ciclo, etapa, cancellationToken) is not { } depois ||
            depois.Hash != hash || depois.Arvore != artefato.Arvore)
            return new(TipoDePassoDaAtualizacao.Revisar, "o artefato mudou durante a revisão; ela roda de novo", false);
        await RegistrarAsync(execucao, Do(ciclo, FaseDaAtualizacao.Revisada, pr) with
        {
            Hash = hash, Arvore = artefato.Arvore, Aprovada = revisao.Falha is null ? revisao.Aprovada : null, Motivo = revisao.Falha
        }, cancellationToken);
        return new(TipoDePassoDaAtualizacao.Revisar, revisao.Falha is { } falha ? $"revisão sem veredito: {falha}"
            : revisao.Aprovada ? "revisão aprovada" : "revisão recusada", true);
    }

    private async Task<AvancoDaAtualizacaoDto> ConcluirAsync(Execucao execucao, IssueDaEsteira issue, int pr, WorktreePlanejada worktree,
        FatosLidos lidos, CancellationToken cancellationToken)
    {
        if (entrega?.Autor is not { } autor) return Recusa(EntregaDoArtefatoAppService.SemIdentidade);
        var ciclo = lidos.Ciclo!;
        var hash = lidos.Fatos.HashAtual!;
        // A decisão só conclui com revisão e validação no hash e na árvore lidos agora: é essa árvore, e nenhuma outra, que se grava.
        var arvore = lidos.Artefato!.Arvore;
        var desfecho = await integracao!.ConcluirAsync(worktree, new ConclusaoDaIntegracaoDto(
            new ReferenciaDoMergeDto(ciclo.Head, ciclo.Principal, ciclo.Arvore!), hash, arvore, autor,
            Mensagem(issue, lidos.BranchPadrao, worktree.Branch)), cancellationToken);
        var registro = desfecho switch
        {
            DesfechoDaIntegracaoDto.Integrada i when i.Arvore == arvore => Do(ciclo, FaseDaAtualizacao.Concluida, pr) with
            {
                Commit = i.Commit, Hash = hash, Arvore = arvore
            },
            DesfechoDaIntegracaoDto.Integrada i => Do(ciclo, FaseDaAtualizacao.ConclusaoIncerta, pr) with
            {
                Motivo = $"o merge {i.Commit[..12]} foi gravado com outra árvore que a revisada"
            },
            DesfechoDaIntegracaoDto.Incerta i => Do(ciclo, FaseDaAtualizacao.ConclusaoIncerta, pr) with { Motivo = i.Motivo },
            DesfechoDaIntegracaoDto.Recusada r => Do(ciclo, FaseDaAtualizacao.ConclusaoRecusada, pr) with { Motivo = r.Motivo },
            DesfechoDaIntegracaoDto.ConflitoEmMigration m => Do(ciclo, FaseDaAtualizacao.ConclusaoRecusada, pr) with
            {
                Motivo = $"conflito em migration ({string.Join(", ", m.Migrations)}); a esteira não gera migration"
            },
            _ => Do(ciclo, FaseDaAtualizacao.ConclusaoRecusada, pr) with { Motivo = "a conclusão não gravou o merge" }
        };
        await RegistrarAsync(execucao, registro, cancellationToken);
        return new(TipoDePassoDaAtualizacao.Concluir, $"conclusão: {registro.Fase}", true);
    }

    // A atualização da branch da PR pelo gateway (AD-131): a remontagem confere de novo, no ledger e nos eventos, que o commit é um
    // merge provado sobre o head publicado e que ninguém mais escreveu na branch.
    private async Task<AvancoDaAtualizacaoDto> PublicarAsync(ProprietarioDaExecucao dono, Execucao execucao, IssueDaEsteira issue,
        int pr, string branch, PassoDaAtualizacao passo, CancellationToken cancellationToken)
    {
        if (passo.Aprovacao is not { } id)
        {
            await mutacoes.SolicitarAtualizacaoAsync(dono, execucao.Id, issue.Alias, issue.Issue, pr, branch, cancellationToken);
            return new(passo.Tipo, "atualização da branch pedida", true);
        }
        if ((await aprovacoes.ObterPorIdAsync(id, cancellationToken))?.Estado == EstadoDaAprovacaoDeAcao.Pendente &&
            (await gateway.AprovarPorAutorizacaoPreviaAsync(id, cancellationToken)).Desfecho is not
                (DesfechoDaDecisaoDeAcao.Aprovada or DesfechoDaDecisaoDeAcao.JaDecidida))
            return new(passo.Tipo, "a atualização da branch não foi aprovada", true);
        var resultado = await consumidor.ExecutarAsync(dono, id, cancellationToken);
        return resultado?.Resultado == ResultadoDaExecucaoDeAcao.Executada
            ? new(passo.Tipo, "atualização da branch publicada", true)
            : new(passo.Tipo, $"atualização da branch: {resultado?.Resultado}", true, Reconsulta);
    }

    // O dono é chamado uma vez por situação: a parada registra o head e a principal, e só uma mudança deles decide de novo.
    private async Task<AvancoDaAtualizacaoDto> PararAsync(Execucao execucao, int pr, string? head, string? principal, string motivo,
        CancellationToken cancellationToken)
    {
        await RegistrarAsync(execucao, new PassoRegistradoDaAtualizacao(FaseDaAtualizacao.Parada, pr)
        {
            Head = head, Principal = principal, Motivo = motivo
        }, cancellationToken);
        return new(TipoDePassoDaAtualizacao.ChamarPessoa, ProtecaoDeSegredos.Redigir(motivo) ?? "pendência", true);
    }

    // ---- apoio ----

    private static PassoRegistradoDaAtualizacao Do(CicloDaAtualizacao ciclo, FaseDaAtualizacao fase, int pr) =>
        new(fase, pr) { Head = ciclo.Head, Principal = ciclo.Principal };

    private async Task RegistrarAsync(Execucao execucao, PassoRegistradoDaAtualizacao passo, CancellationToken cancellationToken)
    {
        await eventos.AdicionarAsync(RegistroDaAtualizacaoDaPr.Evento(execucao, passo, fila.Agora), cancellationToken);
        await unidade.SalvarAlteracoesAsync(cancellationToken);
    }

    private static string Mensagem(IssueDaEsteira issue, string branchPadrao, string branch) =>
        $"Merge da branch {branchPadrao} em {branch} (D.A.N.T.E., Issue #{issue.Issue})";

    private static AvancoDaAtualizacaoDto Nada(string motivo) => new(TipoDePassoDaAtualizacao.Nada, motivo, false);

    private sealed class DependenciaIndisponivelException(string motivo) : Exception(motivo);

    // Falta de algo do host: nada é feito nem registrado, e o mesmo passo volta quando ele existir.
    private static AvancoDaAtualizacaoDto Recusa(string motivo) => new(TipoDePassoDaAtualizacao.Nada, $"recusado: {motivo}", false);
}
