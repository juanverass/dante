using Dante.Application.Execucoes;
using Dante.Infrastructure.Identidades;

namespace Dante.WebApi.EventosWeb;

// O dono da interface web (#418, AD-138). A sessão web (AD-136) prova só que é o dono do host, sem dizer qual identidade
// de canal ele tem; a identidade vem do vínculo do host (#402, AD-106): a única web:<id> de Identidades:Donos, resolvida
// com todas as identidades ligadas a ela. Sem nenhuma, a web não tem dono para os eventos e recusa (503); com mais de
// uma, a WebApi não sobe, porque a interface web tem um único dono.
public sealed class DonoDaWeb(ProprietarioDaExecucao? proprietario)
{
    public ProprietarioDaExecucao? Proprietario { get; } = proprietario;

    public static DonoDaWeb DaConfiguracao(IConfiguration configuracao)
    {
        var donos = LeituraDasIdentidades.Donos(configuracao);
        var vinculos = new IdentidadesDoDono(donos);
        var web = donos.SelectMany(dono => dono.Identidades)
            .Where(identidade => identidade.Canal == LeituraDasIdentidades.CanalWeb).ToArray();
        if (web.Length > 1)
            throw new InvalidOperationException(
                $"Mais de uma identidade {LeituraDasIdentidades.CanalWeb} em {LeituraDasIdentidades.Secao}: a interface web tem um único dono.");
        return new(web is [var unica] ? vinculos.Resolver(unica.Canal, unica.IdDoUsuario) : null);
    }
}
