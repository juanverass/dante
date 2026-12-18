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
        var proposta = new AutorizacaoPrevia(alias, dono.Canal, dono.IdDoUsuario, politica.Hash, autorizados, nova.Acoes ?? [],
            nova.Issues ?? [], nova.Paralelismo, nova.MaximoDeIssues, agora, agora + nova.Validade);
        await autorizacoes.AdicionarAsync(proposta, cancellationToken);
        await unidade.SalvarAlteracoesAsync(cancellationToken);
        return await DtoAsync(proposta, cancellationToken);
    }

    public Task<AutorizacaoPreviaDto?> ConfirmarAsync(ProprietarioDaExecucao dono, Guid id, string? hash,
        CancellationToken cancellationToken = default) =>
        MudarAsync(dono, id, a => a.Confirmar(a.CanalDoDono, a.IdDoDono, hash, relogio.GetUtcNow()), cancellationToken);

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
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(dono);
        if (await autorizacoes.ObterPorIdAsync(id, cancellationToken) is not { } autorizacao ||
            !dono.EDono(autorizacao.CanalDoDono, autorizacao.IdDoDono)) return null;
        // Identidade ligada (#402): quem decide é o dono gravado na autorização, conferido acima entre as identidades
        // ligadas a ele; o domínio continua exigindo esse dono.
        mudanca(autorizacao);
        try
        {
            await unidade.SalvarAlteracoesAsync(cancellationToken);
        }
        catch (ConflitoDeConcorrenciaException)
        {
            // Outra decisão gravou antes, ou o projeto já tem uma autorização em vigor (índice único).
            throw new InvalidOperationException(
                $"Nada mudou: {autorizacao.Alias} já tem outra autorização em vigor, ou esta acabou de mudar. Consulte e tente de novo.");
        }
        return await DtoAsync(autorizacao, cancellationToken);
    }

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
            a.Paralelismo, a.MaximoDeIssues, a.HashDaPolitica, a.CriadaEm, a.ValidaAte, a.Hash, a.Motivo, assumidas);
    }
}
