using Dante.Application.Comum;
using Dante.Application.Grupos;
using Dante.Application.IntegracaoDeCodigo;
using Dante.Application.SegurancaDoBrain;
using Dante.Domain.Execucoes;

namespace Dante.Application.Execucoes;

public sealed class AutorizacoesPreviasAppService(
    IAutorizacaoPreviaRepository autorizacoes,
    IIssueDaEsteiraRepository issues,
    IExecucaoRepository execucoes,
    IPoliticasDaEsteira politicas,
    ICadastroDeGruposAppService grupos,
    IRoteiroDaExecucaoRepository roteiros,
    IAprovacaoDeAcaoRepository aprovacoes,
    IEventoDaAutorizacaoRepository eventos,
    IFilaDeTrabalho fila,
    IUnitOfWorkDaOrquestracao unidade,
    TimeProvider? relogio = null,
    IEventoDeOrquestracaoRepository? eventosDaExecucao = null) : IAutorizacoesPreviasAppService
{
    private const int LimiteDaLista = 20;
    // Uma operação permanente acumula Issues sem fim; a consulta mostra as em curso e estas últimas encerradas.
    private const int EncerradasNaConsulta = 50;
    private readonly TimeProvider relogio = relogio ?? TimeProvider.System;

    public async Task<AutorizacaoPreviaDto> ProporAsync(ProprietarioDaExecucao dono, NovaAutorizacaoPreviaDto nova,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(dono);
        ArgumentNullException.ThrowIfNull(nova);
        var (alias, politica, autorizados) = await ConfiguracaoAtualAsync(nova.Alias, nova.Grupos, cancellationToken);
        var agora = relogio.GetUtcNow();
        var refazer = nova.Refazer ?? [];
        if (nova.Substitui is { } substituida)
            refazer = refazer.Union(await RefazerPendenteAsync(dono, substituida, nova.Issues ?? [], cancellationToken)).Order().ToArray();
        var proposta = new AutorizacaoPrevia(alias, dono.Canal, dono.IdDoUsuario, politica.Hash, autorizados, nova.Acoes ?? [],
            nova.Issues ?? [], nova.Paralelismo, nova.MaximoDeIssues, agora, agora + nova.Validade, nova.Substitui, refazer);
        if (nova.Substitui is { } idAnterior)
        {
            if (await autorizacoes.ObterPorIdAsync(idAnterior, cancellationToken) is not { } anterior ||
                !dono.EDono(anterior.CanalDoDono, anterior.IdDoDono))
                throw new InvalidOperationException("A autorização a substituir não existe.");
            // O que já faltaria aparece antes de o dono decidir; a confirmação confere tudo de novo, com as linhas travadas.
            await OQueSegueAsync(proposta, anterior, cancellationToken);
        }
        return await GravarPropostaAsync(dono, proposta, cancellationToken);
    }

    public async Task<AutorizacaoPreviaDto> ProporOperacaoAsync(ProprietarioDaExecucao dono, NovaOperacaoDto nova,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(dono);
        ArgumentNullException.ThrowIfNull(nova);
        var (alias, politica, autorizados) = await ConfiguracaoAtualAsync(nova.Alias, nova.Grupos, cancellationToken);
        var emVigor = await autorizacoes.ObterEmVigorAsync(alias, cancellationToken);
        if (emVigor is not null && !dono.EDono(emVigor.CanalDoDono, emVigor.IdDoDono))
            throw new InvalidOperationException($"{alias} já tem outra autorização em vigor, de outro dono.");
        // O dono gravado é o de quem conduz o que está em curso, mesmo que a decisão venha de outra interface ligada: da autorização em
        // vigor ou, depois de uma revogação, da última que deixou Issue parada.
        var dela = emVigor ?? (await OrfasAsync(alias, dono.EDono, cancellationToken)).OrderByDescending(o => o.Autorizacao.CriadaEm)
            .Select(o => o.Autorizacao).FirstOrDefault();
        var proposta = AutorizacaoPrevia.Permanente(alias, dela?.CanalDoDono ?? dono.Canal, dela?.IdDoDono ?? dono.IdDoUsuario,
            politica.Hash, autorizados, nova.Acoes ?? [], nova.Demandas, nova.Sessoes, relogio.GetUtcNow(), emVigor?.Id);
        return await GravarPropostaAsync(dono, proposta, cancellationToken);
    }

    public Task<AutorizacaoPreviaDto?> AlterarCapacidadeAsync(ProprietarioDaExecucao dono, Guid id, int demandas, int sessoes,
        CancellationToken cancellationToken = default)
    {
        var antes = "";
        return MudarAsync(dono, id, a =>
        {
            antes = Capacidade(a);
            a.AlterarCapacidade(a.CanalDoDono, a.IdDoDono, demandas, sessoes);
        }, TipoDeEventoDaAutorizacao.CapacidadeAlterada, cancellationToken, detalhe: a => $"{antes} → {Capacidade(a)}");
    }

    private static string Capacidade(AutorizacaoPrevia a) => $"{a.Paralelismo} demanda(s), {a.Sessoes} sessão(ões)";

    // Política e grupos não são argumento: valem os de agora, presos pelo hash.
    private async Task<(string Alias, PoliticaDaEsteira Politica, IReadOnlyList<GrupoAutorizado> Grupos)> ConfiguracaoAtualAsync(string? projeto,
        IReadOnlyList<string>? nomes, CancellationToken cancellationToken)
    {
        var alias = CodigoValidator.ExigirAlias(projeto?.Trim().ToLowerInvariant());
        PoliticaDaEsteira politica;
        try
        {
            politica = politicas.Obter(alias);
        }
        catch (FalhaNoProvedorDeCodigoException falha)
        {
            throw new InvalidOperationException(falha.Message);
        }
        var autorizados = new List<GrupoAutorizado>();
        foreach (var nome in nomes ?? [])
        {
            var resolucao = await grupos.ResolverParaExecucaoAsync(nome, cancellationToken);
            if (!resolucao.Resolvido || resolucao.Versao is not { } versao)
                throw new InvalidOperationException(resolucao.Erro ?? $"O grupo {nome} não está disponível.");
            var permitidos = versao.Configuracao?.Politica.RepositoriosPermitidos ?? [];
            if (permitidos.Count > 0 && !permitidos.Contains(alias))
                throw new InvalidOperationException($"O grupo {resolucao.Nome} não trabalha em {alias}.");
            autorizados.Add(new GrupoAutorizado(resolucao.Nome, versao.HashDaConfiguracao));
        }
        return (alias, politica, autorizados);
    }

    private async Task<AutorizacaoPreviaDto> GravarPropostaAsync(ProprietarioDaExecucao dono, AutorizacaoPrevia proposta,
        CancellationToken cancellationToken)
    {
        await autorizacoes.AdicionarAsync(proposta, cancellationToken);
        await RegistrarAsync(dono, proposta, TipoDeEventoDaAutorizacao.Proposta, null, cancellationToken);
        await unidade.SalvarAlteracoesAsync(cancellationToken);
        return await DtoAsync(proposta, cancellationToken);
    }

    private Task RegistrarAsync(ProprietarioDaExecucao dono, AutorizacaoPrevia autorizacao, TipoDeEventoDaAutorizacao tipo, string? detalhe,
        CancellationToken cancellationToken) =>
        eventos.AdicionarAsync(new EventoDaAutorizacao(autorizacao, tipo, dono.Autor, relogio.GetUtcNow(), detalhe), cancellationToken);

    public Task<AutorizacaoPreviaDto?> ConfirmarAsync(ProprietarioDaExecucao dono, Guid id, string? hash,
        CancellationToken cancellationToken = default) =>
        MudarAsync(dono, id, a => a.Confirmar(a.CanalDoDono, a.IdDoDono, hash, relogio.GetUtcNow()), TipoDeEventoDaAutorizacao.Confirmada,
            cancellationToken, (a, token) => a.Substitui is null && !a.EhPermanente ? null : TrocarAsync(dono, a, hash, token));

    public Task<AutorizacaoPreviaDto?> PausarAsync(ProprietarioDaExecucao dono, Guid id, string? motivo,
        CancellationToken cancellationToken = default) =>
        MudarAsync(dono, id, a => a.Pausar(a.CanalDoDono, a.IdDoDono, ProtecaoDeSegredos.Redigir(motivo)),
            TipoDeEventoDaAutorizacao.Pausada, cancellationToken, detalhe: a => a.Motivo);

    public Task<AutorizacaoPreviaDto?> RetomarAsync(ProprietarioDaExecucao dono, Guid id,
        CancellationToken cancellationToken = default) =>
        MudarAsync(dono, id, a => a.Retomar(a.CanalDoDono, a.IdDoDono, relogio.GetUtcNow()), TipoDeEventoDaAutorizacao.Retomada, cancellationToken);

    public Task<AutorizacaoPreviaDto?> RevogarAsync(ProprietarioDaExecucao dono, Guid id, string? motivo,
        CancellationToken cancellationToken = default) =>
        MudarAsync(dono, id, a => a.Revogar(a.CanalDoDono, a.IdDoDono, ProtecaoDeSegredos.Redigir(motivo), relogio.GetUtcNow()),
            TipoDeEventoDaAutorizacao.Revogada, cancellationToken, detalhe: a => a.Motivo);

    public async Task<IReadOnlyList<AutorizacaoPreviaDto>> ListarAsync(ProprietarioDaExecucao dono,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(dono);
        var dtos = new List<AutorizacaoPreviaDto>();
        foreach (var autorizacao in await autorizacoes.ListarDoDonoAsync(dono.Identidades, LimiteDaLista, cancellationToken))
            dtos.Add(await DtoAsync(autorizacao, cancellationToken));
        return dtos;
    }

    private async Task<AutorizacaoPreviaDto?> MudarAsync(ProprietarioDaExecucao dono, Guid id, Action<AutorizacaoPrevia> mudanca,
        TipoDeEventoDaAutorizacao tipo, CancellationToken cancellationToken, Func<AutorizacaoPrevia, CancellationToken, Task?>? emVez = null,
        Func<AutorizacaoPrevia, string?>? detalhe = null)
    {
        ArgumentNullException.ThrowIfNull(dono);
        if (await autorizacoes.ObterPorIdAsync(id, cancellationToken) is not { } autorizacao ||
            !dono.EDono(autorizacao.CanalDoDono, autorizacao.IdDoDono)) return null;
        // Identidade ligada (#402): quem decide é o dono gravado na autorização, conferido acima entre as identidades
        // ligadas a ele; o domínio continua exigindo esse dono.
        try
        {
            if (emVez?.Invoke(autorizacao, cancellationToken) is { } outra) await outra;
            else
            {
                mudanca(autorizacao);
                await RegistrarAsync(dono, autorizacao, tipo, detalhe?.Invoke(autorizacao), cancellationToken);
                await unidade.SalvarAlteracoesAsync(cancellationToken);
            }
        }
        catch (ConflitoDeConcorrenciaException)
        {
            // Outra decisão gravou antes, ou o projeto já tem uma autorização em vigor (índice único).
            throw new InvalidOperationException(
                $"Nada mudou: {autorizacao.Alias} já tem outra autorização em vigor, ou esta acabou de mudar. Consulte e tente de novo.");
        }
        return await DtoAsync(autorizacao, cancellationToken);
    }

    // Troca numa transação (#452, AD-143): a anterior encerra, esta entra em vigor e o que estava em curso passa para ela. A trava na
    // anterior é a mesma que uma Issue nova e a aprovação de uma ação pedem no banco: ou terminaram antes daqui, ou já veem a troca.
    private Task TrocarAsync(ProprietarioDaExecucao dono, AutorizacaoPrevia nova, string? hash, CancellationToken cancellationToken) =>
        fila.ExecutarEmTransacaoAsync(async token =>
        {
            var anterior = nova.Substitui is not { } substituida ? null : await autorizacoes.ObterParaAtualizarAsync(substituida, token) ??
                throw new InvalidOperationException("A autorização a substituir não existe.");
            var agora = relogio.GetUtcNow();
            var seguem = anterior is null ? [] : (await OQueSegueAsync(nova, anterior, token)).ToList();
            // A operação assume também o que ficou parado sob autorizações já encerradas do projeto (AD-154): nenhuma delas volta a valer.
            var orfas = nova.EhPermanente
                ? await OrfasAsync(nova.Alias, (canal, id) => canal == nova.CanalDoDono && id == nova.IdDoDono, token) : [];
            foreach (var issue in seguem.Concat(orfas.Select(o => o.Issue)))
                foreach (var acao in (await aprovacoes.ListarDaExecucaoAsync(issue.IdExecucao, token)).Where(a =>
                             a.IdAutorizacaoPrevia == issue.IdAutorizacao && a.Estado is EstadoDaAprovacaoDeAcao.Aprovada or EstadoDaAprovacaoDeAcao.EmExecucao))
                {
                    // Aprovada por quem não está em vigor, ela não executaria nunca: é cancelada, e a operação nova decide outro pedido. Em
                    // execução, ou aprovada por quem ainda vale, trocar agora arriscaria um efeito dobrado ou gastaria uma tentativa à toa.
                    if (acao.Estado == EstadoDaAprovacaoDeAcao.EmExecucao || !nova.EhPermanente ||
                        (issue.IdAutorizacao == anterior?.Id && anterior.Vigente(agora)))
                        throw new InvalidOperationException($"Nada mudou: {acao.Acao} da Issue #{issue.Issue} está em execução. Repita em instantes.");
                    acao.Cancelar("A autorização que a aprovou não está mais em vigor; nada foi executado.", agora);
                }
            // Refazer, em qualquer estado da Issue: a execução abandonada acabou mesmo, e nenhuma ação dela, aprovada por quem for, ainda roda.
            foreach (var issue in anterior is null ? [] : (await issues.ListarDaCadeiaAsync(anterior.Id, token)).Where(i => nova.Refazer.Contains(i.Issue)))
            {
                var execucao = await execucoes.ObterParaAtualizarAsync(issue.IdExecucao, token) ??
                    throw new InvalidOperationException("Execução não registrada.");
                if (execucao.Estado is not (EstadoDaExecucao.Cancelada or EstadoDaExecucao.Falhou))
                    throw new InvalidOperationException($"Nada mudou: cancele {execucao.Codigo} antes de refazer a Issue #{issue.Issue}.");
                foreach (var acao in await aprovacoes.ListarDaExecucaoAsync(execucao.Id, token))
                {
                    if (acao.Estado == EstadoDaAprovacaoDeAcao.EmExecucao)
                        throw new InvalidOperationException($"Nada mudou: {acao.Acao} da Issue #{issue.Issue} está em execução. Repita em instantes.");
                    if (acao.Estado is EstadoDaAprovacaoDeAcao.Aprovada or EstadoDaAprovacaoDeAcao.Pendente)
                        acao.Cancelar("A Issue será refeita sob outra autorização; nada foi executado.", agora);
                }
                if (EmCurso(issue)) issue.EncerrarSemEntrega("será refeita sob a autorização que substituiu esta", agora);
            }
            // Uma gravação por passo: o banco admite uma autorização em vigor por projeto e confere cada transferência contra as duas.
            if (anterior is not null)
            {
                anterior.Revogar(anterior.CanalDoDono, anterior.IdDoDono, $"substituída por {nova.Hash[..AprovacaoDeAcaoDto.TamanhoDoHashCurto]}", agora);
                await RegistrarAsync(dono, anterior, TipoDeEventoDaAutorizacao.Revogada, anterior.Motivo, token);
            }
            await unidade.SalvarAlteracoesAsync(token);
            nova.Confirmar(nova.CanalDoDono, nova.IdDoDono, hash, agora);
            await RegistrarAsync(dono, nova, TipoDeEventoDaAutorizacao.Confirmada, orfas.Count == 0 ? null : "assumiu de autorizações encerradas: " +
                string.Join(", ", orfas.Select(o => $"#{o.Issue.Issue} de {o.Autorizacao.Hash[..AprovacaoDeAcaoDto.TamanhoDoHashCurto]}")), token);
            await unidade.SalvarAlteracoesAsync(token);
            foreach (var issue in seguem.Concat(orfas.Select(o => o.Issue))) issue.Transferir(nova, agora);
            await unidade.SalvarAlteracoesAsync(token);
            // A falta de autorização acabou com esta confirmação. Quem parou por outro motivo continua esperando a resposta dele.
            if (!nova.EhPermanente) return;
            foreach (var issue in seguem.Concat(orfas.Select(o => o.Issue)))
                if (issue is { Estado: EstadoDaIssueDaEsteira.AguardandoPessoa, Motivo: IssueDaEsteira.SemAutorizacao }) issue.Retomar(agora);
            await unidade.SalvarAlteracoesAsync(token);
        }, cancellationToken);

    // Em curso sob autorizações já encerradas do projeto, do mesmo dono.
    private async Task<IReadOnlyList<(IssueDaEsteira Issue, AutorizacaoPrevia Autorizacao)>> OrfasAsync(string alias,
        Func<string, long, bool> doDono, CancellationToken cancellationToken)
    {
        var orfas = new List<(IssueDaEsteira, AutorizacaoPrevia)>();
        foreach (var issue in (await issues.ListarDoProjetoAsync(alias, cancellationToken)).Where(EmCurso))
            if (await autorizacoes.ObterPorIdAsync(issue.IdAutorizacao, cancellationToken) is { Estado: EstadoDaAutorizacaoPrevia.Revogada } encerrada &&
                doDono(encerrada.CanalDoDono, encerrada.IdDoDono))
                orfas.Add((issue, encerrada));
        return orfas;
    }

    // As Issues da anterior que passam para a nova: tudo o que não foi entregue, menos o que será refeito. Cobertura incompleta do que
    // está em curso recusa a troca inteira; a encerrada que a nova não cobre só fica onde está.
    private async Task<IReadOnlyList<IssueDaEsteira>> OQueSegueAsync(AutorizacaoPrevia nova, AutorizacaoPrevia anterior,
        CancellationToken cancellationToken)
    {
        if (anterior.Estado is not (EstadoDaAutorizacaoPrevia.Ativa or EstadoDaAutorizacaoPrevia.Pausada))
            throw new InvalidOperationException("A autorização a substituir não está mais em vigor; proponha outra.");
        if (anterior.Alias != nova.Alias || anterior.CanalDoDono != nova.CanalDoDono || anterior.IdDoDono != nova.IdDoDono)
            throw new InvalidOperationException("A autorização a substituir é de outro projeto ou de outra identidade.");
        var assumidas = await issues.ListarDaAutorizacaoAsync(anterior.Id, cancellationToken);
        var cadeia = nova.Refazer.Count == 0 ? [] : await issues.ListarDaCadeiaAsync(anterior.Id, cancellationToken);
        foreach (var numero in nova.Refazer)
            if (cadeia.Where(i => i.Issue == numero).ToArray() is not { Length: > 0 } dela ||
                dela.Any(i => i.PullRequest is not null || i.Estado == EstadoDaIssueDaEsteira.Entregue))
                throw new InvalidOperationException($"A Issue #{numero} não ficou sem entrega nas autorizações substituídas; não há o que refazer.");
        var seguem = new List<IssueDaEsteira>();
        var faltas = new List<string>();
        foreach (var issue in assumidas.Where(i => i.Estado != EstadoDaIssueDaEsteira.Entregue && !nova.Refazer.Contains(i.Issue)))
        {
            var roteiro = await roteiros.ObterDaExecucaoAsync(issue.IdExecucao, cancellationToken) ??
                throw new InvalidOperationException("Roteiro não registrado.");
            if (nova.FaltaParaReceber(issue, anterior, new GrupoAutorizado(roteiro.NomeDoGrupo, roteiro.HashDaVersaoDoGrupo)) is not { } falta)
                seguem.Add(issue);
            else if (EmCurso(issue)) faltas.Add(falta);
        }
        if (faltas.Count > 0)
            throw new InvalidOperationException($"A autorização nova não cobre o que está em curso: {string.Join("; ", faltas)}.");
        // Na operação permanente, o que está em curso além da capacidade segue, e nada novo começa até caber.
        if (nova.EhPermanente) return seguem;
        if (seguem.Count > nova.MaximoDeIssues)
            throw new InvalidOperationException($"{seguem.Count} Issues seguiriam sob a autorização nova, que admite {nova.MaximoDeIssues}.");
        if (seguem.Count(i => i.Estado == EstadoDaIssueDaEsteira.EmAndamento) is var andando && andando > nova.Paralelismo)
            throw new InvalidOperationException($"{andando} Issues estão em andamento, e a autorização nova admite {nova.Paralelismo} ao mesmo tempo.");
        return seguem;
    }

    // Ordem de refazer dada numa autorização da cadeia e ainda não cumprida: nenhuma execução nasceu para a Issue desde então (#470, AD-149).
    // Entra na proposta, e com ela no hash que o dono confirma; a confirmação confere a Issue como qualquer outra a refazer.
    private async Task<IReadOnlyList<int>> RefazerPendenteAsync(ProprietarioDaExecucao dono, Guid substituida, IReadOnlyCollection<int> listadas,
        CancellationToken cancellationToken)
    {
        var pendentes = new SortedSet<int>();
        var assumidas = new HashSet<int>();
        var vistas = new HashSet<Guid>();
        for (Guid? id = substituida; id is { } atual && vistas.Add(atual);)
        {
            if (await autorizacoes.ObterPorIdAsync(atual, cancellationToken) is not { } autorizacao ||
                !dono.EDono(autorizacao.CanalDoDono, autorizacao.IdDoDono)) break;
            assumidas.UnionWith((await issues.ListarDaAutorizacaoAsync(atual, cancellationToken)).Select(i => i.Issue));
            pendentes.UnionWith(autorizacao.Refazer.Where(n => !assumidas.Contains(n) && (listadas.Count == 0 || listadas.Contains(n))));
            id = autorizacao.Substitui;
        }
        return pendentes.ToArray();
    }

    private static bool EmCurso(IssueDaEsteira issue) => issue.Estado is EstadoDaIssueDaEsteira.EmAndamento or EstadoDaIssueDaEsteira.AguardandoPessoa;

    // A atualização da PR entregue que parou à espera do dono (#423, AD-134). A Issue entregue não muda de estado (o banco não deixa),
    // então o aviso é o evento da parada, durável: fica na consulta da esteira até um ciclo novo começar, depois de quantas chamadas
    // e reinícios forem, e a parada nunca é registrada duas vezes para a mesma situação. Lidas de uma vez, para todas as Issues
    // entregues da autorização: a pendência é estado ativo, não histórico, e nunca some pelo corte das encerradas.
    private async Task<IReadOnlyDictionary<Guid, string>> PendenciasDasPrsAsync(IEnumerable<IssueDaEsteira> todas,
        CancellationToken cancellationToken)
    {
        var entregues = todas.Where(i => i is { Estado: EstadoDaIssueDaEsteira.Entregue, PullRequest: not null }).ToArray();
        if (eventosDaExecucao is null || entregues.Length == 0) return new Dictionary<Guid, string>();
        var lidos = (await eventosDaExecucao.ConsultarDoTipoAsync(entregues.Select(i => i.IdExecucao).Distinct().ToArray(),
            TipoDeEventoDeOrquestracao.AtualizacaoDaPr, cancellationToken)).ToLookup(e => e.IdExecucao);
        var pendencias = new Dictionary<Guid, string>();
        foreach (var issue in entregues)
            if (Esteira.RegistroDaAtualizacaoDaPr.Pendencia(Esteira.RegistroDaAtualizacaoDaPr.Ler(lidos[issue.IdExecucao],
                    issue.PullRequest!.Value)) is { } pendencia)
                pendencias[issue.Id] = pendencia;
        return pendencias;
    }

    private async Task<AutorizacaoPreviaDto> DtoAsync(AutorizacaoPrevia a, CancellationToken cancellationToken)
    {
        var assumidas = new List<IssueDaEsteiraDto>();
        var todas = await issues.ListarDaAutorizacaoAsync(a.Id, cancellationToken);
        var pendencias = await PendenciasDasPrsAsync(todas, cancellationToken);
        if (a.EhPermanente)
        {
            // As em curso, as encerradas mais recentes e toda entregue cuja PR espera o dono, por mais antiga que seja.
            var encerradas = todas.Where(i => !EmCurso(i)).OrderByDescending(i => i.AtualizadaEm).Take(EncerradasNaConsulta).ToHashSet();
            todas = todas.Where(i => EmCurso(i) || encerradas.Contains(i) || pendencias.ContainsKey(i.Id)).ToArray();
        }
        foreach (var issue in todas) assumidas.Add(await ResumoAsync(issue));
        var recebe = new List<IssueDaEsteiraDto>();
        if (a is { EhPermanente: true, Estado: EstadoDaAutorizacaoPrevia.Proposta })
        {
            if (a.Substitui is { } anterior)
                foreach (var issue in (await issues.ListarDaAutorizacaoAsync(anterior, cancellationToken)).Where(EmCurso)) recebe.Add(await ResumoAsync(issue));
            foreach (var orfa in await OrfasAsync(a.Alias, (canal, id) => canal == a.CanalDoDono && id == a.IdDoDono, cancellationToken))
                if (orfa.Autorizacao.Id != a.Substitui) recebe.Add(await ResumoAsync(orfa.Issue));
        }
        return new AutorizacaoPreviaDto(a.Id, a.Alias, a.Estado, a.Vigente(relogio.GetUtcNow()), a.Grupos, a.Acoes, a.Issues,
            a.Paralelismo, a.MaximoDeIssues, a.HashDaPolitica, a.CriadaEm, a.ValidaAte, a.Hash, a.Motivo, assumidas)
        {
            Sessoes = a.Sessoes, Substitui = a.Substitui, Refazer = a.Refazer, Recebe = recebe
        };

        async Task<IssueDaEsteiraDto> ResumoAsync(IssueDaEsteira issue)
        {
            var execucao = await execucoes.ObterPorIdAsync(issue.IdExecucao, cancellationToken);
            return new(issue.Issue, execucao?.Codigo, execucao?.Estado, issue.Estado, issue.Motivo, issue.PullRequest, issue.AtualizadaEm)
            {
                PendenciaDaPr = pendencias.GetValueOrDefault(issue.Id)
            };
        }
    }
}
