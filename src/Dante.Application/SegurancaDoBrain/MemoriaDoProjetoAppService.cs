using Dante.Application.EspacosDeConhecimento;
using Dante.Application.Projetos;
using Dante.Domain.Agentes;

namespace Dante.Application.SegurancaDoBrain;

// Memória compartilhada por projeto e equipe (#421, AD-123). Uma instância por abertura de sessão: o orquestrador é o adapter,
// a identidade é a do dono da raiz (nunca do agente) e o acesso é o espaço/projeto do Brain ligado ao projeto operacional.
// Duas equipes compartilham memória só quando os projetos delas apontam para o mesmo projeto do Brain; sem vínculo completo
// (espaço e projeto) não há acesso. Confidencial e secreto ficam fora: o acesso nunca os permite.
public sealed class MemoriaDoProjetoAppService(LeituraDoBrainAppService leitura, IEspacoDeConhecimentoRepository espacos,
    IProjetoRepository projetos, AutorizacaoDoBrain autorizacao)
{
    public const string RecusaSemIdentidade = "o dono da execução não tem identidade no Brain.";
    public const string RecusaSemAcesso =
        "o espaço/projeto do Brain ligado ao projeto não pertence ao dono da execução, foi arquivado ou removido.";

    public async Task<ResolucaoDaMemoriaDto> ResolverAsync(IdentidadeDoBrain? dono, VinculoDaMemoriaDto vinculo,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(vinculo);
        // Nenhuma é ausência de memória, mesmo com a ferramenta Brain concedida (AD-116).
        if (vinculo.Concessao == EscopoDeMemoria.Nenhuma || !Enum.IsDefined(vinculo.Concessao)) return ResolucaoDaMemoriaDto.SemMemoria;
        // Só espaço, sem projeto, daria acesso a tudo o que não tem projeto no espaço: não é memória de projeto.
        if (vinculo is not { IdEspacoDoBrain: { } idEspaco, IdProjetoDoBrain: { } idProjeto } ||
            idEspaco == Guid.Empty || idProjeto == Guid.Empty) return ResolucaoDaMemoriaDto.SemMemoria;
        if (dono is null || dono.IdTenant == Guid.Empty || dono.IdUsuario == Guid.Empty) return new(null, RecusaSemIdentidade);
        var acesso = new AcessoAoBrain(dono.IdUsuario, idEspaco, idProjeto);
        try
        {
            autorizacao.Estabelecer(dono, acesso);
            await leitura.ValidarAcessoAsync(acesso, cancellationToken);
        }
        catch (UnauthorizedAccessException)
        {
            return new(null, RecusaSemAcesso);
        }
        var espaco = await espacos.ObterPorIdAsync(idEspaco, cancellationToken);
        var projeto = await projetos.ObterPorIdAsync(idProjeto, cancellationToken);
        // O banco já filtra por tenant; a conferência explícita vale também para quem não filtra.
        if (espaco is null || projeto is null || espaco.IdTenant != dono.IdTenant) return new(null, RecusaSemAcesso);
        return new(new MemoriaDaSessaoDto(dono, acesso, vinculo.Concessao, espaco.Nome, projeto.Nome, vinculo.Origem), null);
    }
}
