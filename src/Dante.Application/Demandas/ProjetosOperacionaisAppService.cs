using Dante.Application.Agentes;
using Dante.Application.Execucoes;
using Dante.Application.Grupos;
using Dante.Domain.Agentes;
using Dante.Domain.Demandas;
using Dante.Domain.Grupos;
using static Dante.Application.Demandas.RegrasDeEntrada;

namespace Dante.Application.Demandas;

// Cadastro de projetos operacionais (AD-103) sobre o banco da orquestração (AD-66): cada operação é uma transação.
public sealed class ProjetosOperacionaisAppService(
    IProjetoOperacionalRepository projetos,
    IGrupoDeAgentesRepository grupos,
    IAgenteRepository agentes,
    IUnitOfWorkDaOrquestracao unidade,
    TimeProvider? relogio = null) : IProjetosOperacionaisAppService
{
    private readonly TimeProvider relogio = relogio ?? TimeProvider.System;

    public async Task<ProjetoOperacionalDto> CriarAsync(ProprietarioDaExecucao dono, NovoProjetoOperacionalDto novo,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(dono);
        ArgumentNullException.ThrowIfNull(novo);
        // Uma cópia só das coleções do pedido serve à verificação e à construção (ver DemandasAppService.CriarAsync).
        novo = novo with
        {
            AliasesDeRepositorio = Copia(novo.AliasesDeRepositorio ?? []),
            Grupos = Copia(novo.Grupos ?? []),
            Agentes = Copia(novo.Agentes ?? [])
        };
        SemSegredo("no cadastro do projeto", [novo.Chave, novo.Nome, .. novo.AliasesDeRepositorio, .. novo.Grupos,
            .. novo.Agentes]);
        var chave = Chave(novo.Chave);
        if (await projetos.ObterPorChaveAsync(chave, cancellationToken) is { } existente)
            // A chave é única entre todos os donos; para quem não é o dono, só se diz que ela não está disponível.
            throw new InvalidOperationException(!dono.EDono(existente.CanalDoDono, existente.IdDoDono)
                ? $"A chave {chave} não está disponível."
                : existente.Estado == EstadoDoProjetoOperacional.Arquivado
                    ? $"A chave {chave} pertenceu a um projeto arquivado e não é reutilizada."
                    : $"Já existe o projeto {chave}.");
        var nomesDeGrupos = Normalizados(novo.Grupos);
        var handles = Normalizados(novo.Agentes);
        var projeto = Dominio(() => new ProjetoOperacional(chave, novo.Nome, dono.Canal, dono.IdDoUsuario,
            novo.AliasesDeRepositorio.Select(alias => alias?.Trim().ToLowerInvariant() ?? ""), nomesDeGrupos, handles,
            novo.IdEspacoDoBrain, novo.IdProjetoDoBrain, relogio.GetUtcNow()));
        foreach (var nome in projeto.Grupos)
        {
            var grupo = await grupos.ObterPorNomeAsync(nome, cancellationToken);
            if (grupo is null) throw new InvalidOperationException($"O grupo {nome} não existe.");
            if (grupo.Estado == EstadoDoGrupo.Arquivado) throw new InvalidOperationException($"O grupo {nome} está arquivado.");
        }
        foreach (var handle in projeto.Agentes)
        {
            var agente = await agentes.ObterPorHandleAsync(handle, cancellationToken);
            if (agente is null) throw new InvalidOperationException($"O agente {handle} não existe.");
            if (agente.Estado == EstadoDoAgente.Arquivado) throw new InvalidOperationException($"O agente {handle} está arquivado.");
        }
        await AlterarEGravarAsync(unidade, async () =>
        {
            await projetos.AdicionarAsync(projeto, cancellationToken);
            return projeto;
        }, cancellationToken);
        return Dto(projeto);
    }

    public async Task<ProjetoOperacionalDto?> ObterAsync(ProprietarioDaExecucao dono, string chave,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(dono);
        var projeto = await DoDonoAsync(projetos, dono, chave, cancellationToken);
        return projeto is null ? null : Dto(projeto);
    }

    public async Task<IReadOnlyList<ProjetoOperacionalDto>> ListarAsync(ProprietarioDaExecucao dono,
        bool incluirArquivados = false, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(dono);
        var lista = new List<ProjetoOperacional>();
        foreach (var identidade in dono.Identidades)
            lista.AddRange(await projetos.ListarDoDonoAsync(identidade.Canal, identidade.IdDoUsuario, incluirArquivados,
                cancellationToken));
        return [.. lista.DistinctBy(projeto => projeto.Id).OrderBy(projeto => projeto.Chave, StringComparer.Ordinal).Select(Dto)];
    }

    public async Task<ProjetoOperacionalDto> ArquivarAsync(ProprietarioDaExecucao dono, string chave,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(dono);
        var projeto = await DoDonoAsync(projetos, dono, chave, cancellationToken)
            ?? throw new InvalidOperationException($"O projeto {chave?.Trim()} não existe.");
        if (projeto.Estado == EstadoDoProjetoOperacional.Arquivado)
            throw new InvalidOperationException($"O projeto {projeto.Chave} já está arquivado.");
        var abertas = await projetos.ContarDemandasAbertasAsync(projeto.Id, cancellationToken);
        if (abertas > 0)
            throw new InvalidOperationException(
                $"O projeto {projeto.Chave} tem {abertas} demanda(s) em aberto; conclua ou cancele antes de arquivar.");
        await AlterarEGravarAsync(unidade, () =>
        {
            projeto.Arquivar(relogio.GetUtcNow());
            projetos.Atualizar(projeto);
        }, cancellationToken);
        return Dto(projeto);
    }

    // Projeto de outro dono é tratado como inexistente.
    internal static async Task<ProjetoOperacional?> DoDonoAsync(IProjetoOperacionalRepository projetos,
        ProprietarioDaExecucao dono, string? chave, CancellationToken cancellationToken)
    {
        var normalizada = chave?.Trim().ToLowerInvariant();
        if (!ProjetoOperacional.ChaveValida(normalizada)) return null;
        var projeto = await projetos.ObterPorChaveAsync(normalizada!, cancellationToken);
        return projeto is not null && dono.EDono(projeto.CanalDoDono, projeto.IdDoDono) ? projeto : null;
    }

    internal static ProjetoOperacionalDto Dto(ProjetoOperacional projeto) => new()
    {
        Id = projeto.Id,
        Chave = projeto.Chave,
        Nome = projeto.Nome,
        Estado = projeto.Estado,
        AliasesDeRepositorio = Copia(projeto.AliasesDeRepositorio),
        Grupos = Copia(projeto.Grupos),
        Agentes = Copia(projeto.Agentes),
        IdEspacoDoBrain = projeto.IdEspacoDoBrain,
        IdProjetoDoBrain = projeto.IdProjetoDoBrain,
        CriadoEm = projeto.CriadoEm,
        AtualizadoEm = projeto.AtualizadoEm
    };

    private static string Chave(string? chave)
    {
        var normalizada = chave?.Trim().ToLowerInvariant();
        if (!ProjetoOperacional.ChaveValida(normalizada))
            throw new ArgumentException(
                "Chave de projeto inválida: use de 2 a 31 caracteres minúsculos (letras, números e -), começando por letra.");
        return normalizada!;
    }

    private static IEnumerable<string> Normalizados(IEnumerable<string> nomes) =>
        nomes.Select(nome => nome?.Trim().ToLowerInvariant() ?? "");
}
