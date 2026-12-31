using Dante.Application.Execucoes;
using Dante.Domain.Agentes;
using Dante.Domain.Demandas;
using Dante.Domain.Execucoes;
using Dante.Domain.Grupos;
using Dante.Infrastructure.Data.Orquestracao;
using Dante.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Dante.Infrastructure.Modulos.Execucoes;

public sealed class AutorizacaoPreviaRepository(OrquestracaoDbContext context)
    : Repository<AutorizacaoPrevia>(context), IAutorizacaoPreviaRepository
{
    public async Task<IReadOnlyList<AutorizacaoPrevia>> ListarAtivasAsync(CancellationToken cancellationToken = default) =>
        await DbSet.Where(x => x.Estado == EstadoDaAutorizacaoPrevia.Ativa && x.IdProjeto == null).OrderBy(x => x.Alias)
            .ToListAsync(cancellationToken);

    public async Task<IReadOnlyList<AutorizacaoPrevia>> ListarEmVigorAsync(CancellationToken cancellationToken = default) =>
        await DbSet.Where(x => (x.Estado == EstadoDaAutorizacaoPrevia.Ativa || x.Estado == EstadoDaAutorizacaoPrevia.Pausada) &&
                x.IdProjeto == null)
            .OrderBy(x => x.Alias).ToListAsync(cancellationToken);

    public async Task<IReadOnlyList<AutorizacaoPrevia>> ListarEmVigorDoDonoAsync(IReadOnlyCollection<IdentidadeDeCanal> identidades,
        CancellationToken cancellationToken = default) =>
        // Sem rastrear: quem muda as relê travadas, e a releitura precisa trazer o estado de agora.
        await DbSet.AsNoTracking().Where(FiltroDeIdentidades.De<AutorizacaoPrevia>(identidades, x => x.CanalDoDono, x => x.IdDoDono))
            .Where(x => x.Estado == EstadoDaAutorizacaoPrevia.Ativa || x.Estado == EstadoDaAutorizacaoPrevia.Pausada)
            .OrderBy(x => x.CriadaEm).ToListAsync(cancellationToken);

    public Task<Guid?> ObterIdEmVigorDoProjetoAsync(Guid idProjeto, CancellationToken cancellationToken = default) =>
        DbSet.AsNoTracking().Where(x => x.IdProjeto == idProjeto &&
                (x.Estado == EstadoDaAutorizacaoPrevia.Ativa || x.Estado == EstadoDaAutorizacaoPrevia.Pausada))
            .Select(x => (Guid?)x.Id).SingleOrDefaultAsync(cancellationToken);

    public async Task<(int Total, int Desde)> ContarUsosAsync(Guid idAutorizacao, DateTimeOffset desde,
        CancellationToken cancellationToken = default)
    {
        var decisoes = await Context.Set<AprovacaoDeAcao>().AsNoTracking().Where(x => x.IdAutorizacaoPrevia == idAutorizacao)
            .Select(x => x.DecididaEm).ToListAsync(cancellationToken);
        return (decisoes.Count, decisoes.Count(d => d > desde));
    }

    public async Task<FatosDoPedido> LerFatosDoPedidoAsync(AprovacaoDeAcao pedido, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(pedido);
        var execucoes = Context.Set<Execucao>().AsNoTracking();
        var idProjeto = await (from e in execucoes
                               join d in Context.Set<Demanda>().AsNoTracking() on e.IdDemanda equals d.Id
                               where e.Id == pedido.IdExecucao
                               select (Guid?)d.IdProjeto).SingleOrDefaultAsync(cancellationToken);
        var agente = pedido.IdVersaoDoSolicitante is not { } idVersao ? null
            : await (from v in Context.Set<VersaoDoAgente>().AsNoTracking()
                     join a in Context.Set<Agente>().AsNoTracking() on v.IdAgente equals a.Id
                     where v.Id == idVersao
                     select new { a.Id, a.Handle, v.HashDaConfiguracao }).SingleOrDefaultAsync(cancellationToken);
        var equipe = await (from e in execucoes
                            join v in Context.Set<VersaoDoGrupo>().AsNoTracking() on e.IdVersaoDoGrupo equals v.Id
                            join g in Context.Set<GrupoDeAgentes>().AsNoTracking() on v.IdGrupo equals g.Id
                            where e.Id == pedido.IdExecucaoRaiz
                            select new { v.Id, g.Nome, v.HashDaConfiguracao }).SingleOrDefaultAsync(cancellationToken);
        // A equipe só cobre quem participa da versão dela congelada na execução raiz.
        var naEquipe = agente is not null && equipe is not null && await Context.Set<ParticipanteDaVersaoDoGrupo>().AsNoTracking()
            .AnyAsync(p => p.IdVersaoDoGrupo == equipe.Id && p.IdAgente == agente.Id, cancellationToken);
        return new FatosDoPedido(idProjeto, agente is null ? null : new GrupoAutorizado(agente.Handle, agente.HashDaConfiguracao),
            equipe is null ? null : new GrupoAutorizado(equipe.Nome, equipe.HashDaConfiguracao), naEquipe);
    }

    public async Task<AutorizacaoPrevia?> ObterParaAtualizarAsync(Guid id, CancellationToken cancellationToken = default)
    {
        if (Context.Database.CurrentTransaction is null)
            throw new InvalidOperationException("Travar a autorização exige uma transação.");
        // Lida antes sem trava, a instância rastreada guardaria os valores daquela leitura: a releitura travada precisa trazer os de agora.
        // Com mudança pendente, fica como está, e a gravação confere a versão (xmin).
        if (DbSet.Local.FirstOrDefault(x => x.Id == id) is { } lida && Context.Entry(lida).State == EntityState.Unchanged)
            Context.Entry(lida).State = EntityState.Detached;
        return (await DbSet.FromSql($"SELECT *, xmin FROM orquestracao.autorizacoes_previas WHERE id = {id} FOR UPDATE")
            .ToListAsync(cancellationToken)).SingleOrDefault();
    }

    public Task<AutorizacaoPrevia?> LerAtualAsync(Guid id, CancellationToken cancellationToken = default) =>
        DbSet.AsNoTracking().SingleOrDefaultAsync(x => x.Id == id, cancellationToken);

    public Task<AutorizacaoPrevia?> ObterEmVigorAsync(string alias, CancellationToken cancellationToken = default) =>
        DbSet.SingleOrDefaultAsync(x => x.Alias == alias &&
            (x.Estado == EstadoDaAutorizacaoPrevia.Ativa || x.Estado == EstadoDaAutorizacaoPrevia.Pausada), cancellationToken);

    public async Task<IReadOnlyList<AutorizacaoPrevia>> ListarDoDonoAsync(IReadOnlyCollection<IdentidadeDeCanal> identidades,
        int limite, CancellationToken cancellationToken = default) =>
        await DbSet.Where(FiltroDeIdentidades.De<AutorizacaoPrevia>(identidades, x => x.CanalDoDono, x => x.IdDoDono)).OrderByDescending(x => x.CriadaEm).Take(limite)
            .ToListAsync(cancellationToken);
}
