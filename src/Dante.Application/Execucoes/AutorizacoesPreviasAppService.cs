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
    IFilaDeTrabalho fila,
    IUnitOfWorkDaOrquestracao unidade,
    TimeProvider? relogio = null) : IAutorizacoesPreviasAppService
{
    private const int LimiteDaLista = 20;
    private readonly TimeProvider relogio = relogio ?? TimeProvider.System;

    public async Task<AutorizacaoPreviaDto> ProporAsync(ProprietarioDaExecucao dono, NovaAutorizacaoPreviaDto nova,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(dono);
        ArgumentNullException.ThrowIfNull(nova);
        var alias = CodigoValidator.ExigirAlias(nova.Alias?.Trim().ToLowerInvariant());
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
        foreach (var nome in nova.Grupos ?? [])
        {
            var resolucao = await grupos.ResolverParaExecucaoAsync(nome, cancellationToken);
            if (!resolucao.Resolvido || resolucao.Versao is not { } versao)
                throw new InvalidOperationException(resolucao.Erro ?? $"O grupo {nome} não está disponível.");
            var permitidos = versao.Configuracao?.Politica.RepositoriosPermitidos ?? [];
            if (permitidos.Count > 0 && !permitidos.Contains(alias))
                throw new InvalidOperationException($"O grupo {resolucao.Nome} não trabalha em {alias}.");
            autorizados.Add(new GrupoAutorizado(resolucao.Nome, versao.HashDaConfiguracao));
        }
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
        await autorizacoes.AdicionarAsync(proposta, cancellationToken);
        await unidade.SalvarAlteracoesAsync(cancellationToken);
        return await DtoAsync(proposta, cancellationToken);
    }

    public Task<AutorizacaoPreviaDto?> ConfirmarAsync(ProprietarioDaExecucao dono, Guid id, string? hash,
        CancellationToken cancellationToken = default) =>
        MudarAsync(dono, id, a => a.Confirmar(a.CanalDoDono, a.IdDoDono, hash, relogio.GetUtcNow()), cancellationToken,
            (a, token) => a.Substitui is null ? null : TrocarAsync(a, hash, token));

    public Task<AutorizacaoPreviaDto?> PausarAsync(ProprietarioDaExecucao dono, Guid id, string? motivo,
        CancellationToken cancellationToken = default) =>
        MudarAsync(dono, id, a => a.Pausar(a.CanalDoDono, a.IdDoDono, ProtecaoDeSegredos.Redigir(motivo)), cancellationToken);

    public Task<AutorizacaoPreviaDto?> RetomarAsync(ProprietarioDaExecucao dono, Guid id,
        CancellationToken cancellationToken = default) =>
        MudarAsync(dono, id, a => a.Retomar(a.CanalDoDono, a.IdDoDono, relogio.GetUtcNow()), cancellationToken);

    public Task<AutorizacaoPreviaDto?> RevogarAsync(ProprietarioDaExecucao dono, Guid id, string? motivo,
        CancellationToken cancellationToken = default) =>
        MudarAsync(dono, id, a => a.Revogar(a.CanalDoDono, a.IdDoDono, ProtecaoDeSegredos.Redigir(motivo), relogio.GetUtcNow()),
            cancellationToken);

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
        CancellationToken cancellationToken, Func<AutorizacaoPrevia, CancellationToken, Task?>? emVez = null)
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
    private Task TrocarAsync(AutorizacaoPrevia nova, string? hash, CancellationToken cancellationToken) =>
        fila.ExecutarEmTransacaoAsync(async token =>
        {
            var anterior = await autorizacoes.ObterParaAtualizarAsync(nova.Substitui!.Value, token) ??
                throw new InvalidOperationException("A autorização a substituir não existe.");
            var agora = relogio.GetUtcNow();
            var seguem = await OQueSegueAsync(nova, anterior, token);
            foreach (var issue in seguem)
                // Aprovada ou em execução pela anterior: trocar agora a cancelaria, ou gastaria uma tentativa à toa.
                if ((await aprovacoes.ListarDaExecucaoAsync(issue.IdExecucao, token)).FirstOrDefault(a => a.IdAutorizacaoPrevia == anterior.Id &&
                        a.Estado is EstadoDaAprovacaoDeAcao.Aprovada or EstadoDaAprovacaoDeAcao.EmExecucao) is { } emCurso)
                    throw new InvalidOperationException($"Nada mudou: {emCurso.Acao} da Issue #{issue.Issue} está em execução. Repita em instantes.");
            // Refazer, em qualquer estado da Issue: a execução abandonada acabou mesmo, e nenhuma ação dela, aprovada por quem for, ainda roda.
            foreach (var issue in (await issues.ListarDaCadeiaAsync(anterior.Id, token)).Where(i => nova.Refazer.Contains(i.Issue)))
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
            anterior.Revogar(anterior.CanalDoDono, anterior.IdDoDono, $"substituída por {nova.Hash[..AprovacaoDeAcaoDto.TamanhoDoHashCurto]}", agora);
            await unidade.SalvarAlteracoesAsync(token);
            nova.Confirmar(nova.CanalDoDono, nova.IdDoDono, hash, agora);
            await unidade.SalvarAlteracoesAsync(token);
            foreach (var issue in seguem) issue.Transferir(nova, agora);
            await unidade.SalvarAlteracoesAsync(token);
        }, cancellationToken);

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

    private async Task<AutorizacaoPreviaDto> DtoAsync(AutorizacaoPrevia a, CancellationToken cancellationToken)
    {
        var assumidas = new List<IssueDaEsteiraDto>();
        foreach (var issue in await issues.ListarDaAutorizacaoAsync(a.Id, cancellationToken))
        {
            var execucao = await execucoes.ObterPorIdAsync(issue.IdExecucao, cancellationToken);
            assumidas.Add(new IssueDaEsteiraDto(issue.Issue, execucao?.Codigo, execucao?.Estado, issue.Estado, issue.Motivo,
                issue.PullRequest, issue.AtualizadaEm));
        }
        return new AutorizacaoPreviaDto(a.Id, a.Alias, a.Estado, a.Vigente(relogio.GetUtcNow()), a.Grupos, a.Acoes, a.Issues,
            a.Paralelismo, a.MaximoDeIssues, a.HashDaPolitica, a.CriadaEm, a.ValidaAte, a.Hash, a.Motivo, assumidas)
        {
            Substitui = a.Substitui, Refazer = a.Refazer
        };
    }
}
