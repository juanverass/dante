using System.Text;
using System.Text.Json;
using Dante.Application.Agentes;
using Dante.Application.Grupos;
using Dante.Application.Supervisao;
using static Dante.Worker.Supervisao.ArgumentosDaSupervisao;
using static Dante.Worker.Supervisao.ComandoDaSupervisao;

namespace Dante.Worker.Supervisao;

// Cadastro de grupos e agentes. Só o que identifica e descreve o cadastro sai daqui.
internal sealed class ModuloDeCadastros : IModuloDaSupervisao
{
    public IEnumerable<ComandoDaSupervisao> Comandos() =>
    [
        Leitura("grupos", 0, async (c, t) => Ok((await Grupos(c).ListarAsync(false, t)).Select(GrupoExibido))),
        Alteracao("grupo-criar", 1, async (c, t) => Ok(GrupoExibido(await Grupos(c)
            .CriarAsync(Cadastro(() => CadastroEmJson.Grupo(Encoding.UTF8.GetBytes(c.Argumentos[0]), c.Dono.IdDoUsuario)), t)))),
        Alteracao("grupo-ativar", 3, async (c, t) => Ok(GrupoExibido(await Grupos(c)
            .AtivarAsync(c.Argumentos[0], Numero(c.Argumentos[1]), Hash(c.Argumentos[2]), c.Dono.IdDoUsuario, t)))),
        Alteracao("grupo-desativar", 1, async (c, t) => Ok(GrupoExibido(await Grupos(c).DesativarAsync(c.Argumentos[0], t)))),
        Alteracao("grupo-reativar", 1, async (c, t) => Ok(GrupoExibido(await Grupos(c).ReativarAsync(c.Argumentos[0], t)))),
        Leitura("agentes", 0, async (c, t) => Ok((await Agentes(c).ListarAsync(false, t))
            .Where(a => !a.Embutido).Select(AgenteExibido))),
        Alteracao("agente-criar", 1, async (c, t) => Ok(AgenteExibido(await Agentes(c)
            .CriarAsync(Cadastro(() => CadastroEmJson.Agente(Encoding.UTF8.GetBytes(c.Argumentos[0]), c.Dono.IdDoUsuario)), t)))),
        Alteracao("agente-desativar", 1, async (c, t) => Ok(AgenteExibido(await Agentes(c).DesativarAsync(c.Argumentos[0], t)))),
        Alteracao("agente-reativar", 1, async (c, t) => Ok(AgenteExibido(await Agentes(c).ReativarAsync(c.Argumentos[0], t))))
    ];

    private static ICadastroDeGruposAppService Grupos(ChamadaDaSupervisao c) =>
        c.Servicos.GetRequiredService<ICadastroDeGruposAppService>();

    private static ICadastroDeAgentesAppService Agentes(ChamadaDaSupervisao c) =>
        c.Servicos.GetRequiredService<ICadastroDeAgentesAppService>();

    // Instruções de agente e caminhos do host não saem daqui.
    private static object AgenteExibido(AgenteDto a) => new
    {
        a.Handle, a.Nome, a.Estado, Versao = a.NumeroDaVersaoAtual, a.VersaoAtual?.HashDaConfiguracao, a.VersaoAtual?.Configuracao.Driver,
        a.VersaoAtual?.Configuracao.Modelo, a.VersaoAtual?.Configuracao.PodeEscrever, a.VersaoAtual?.Configuracao.Capacidades,
        // Concessões (AD-116): nomes, hashes e ferramentas; nenhum segredo.
        a.VersaoAtual?.Configuracao.Skills, a.VersaoAtual?.Configuracao.Conectores, a.VersaoAtual?.Configuracao.Memoria
    };

    private static object GrupoExibido(GrupoDeAgentesDto g) => new
    {
        g.Nome, g.Descricao, g.Estado, VersaoAtual = g.NumeroDaVersaoAtual, VersaoAtiva = g.NumeroDaVersaoAtiva,
        g.VersaoAtual?.HashDaConfiguracao,
        Participantes = g.VersaoAtual?.Participantes.Select(p => new { p.Papel, p.Handle, p.PodeEscrever }),
        Repositorios = g.VersaoAtual?.Configuracao?.Politica.RepositoriosPermitidos
    };

    private static T Cadastro<T>(Func<T> leitura)
    {
        try { return leitura(); }
        catch (InvalidDataException) { throw new ArgumentException("Cadastro vazio: esperado um objeto JSON."); }
        catch (JsonException falha)
        {
            // O caminho JSON, nunca o valor lido.
            throw new ArgumentException(falha.Path is { Length: > 1 } caminho ? $"Cadastro inválido em {caminho}." : "Cadastro em JSON inválido.");
        }
    }
}
