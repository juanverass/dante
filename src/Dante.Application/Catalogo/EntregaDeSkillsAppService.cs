using System.Text;
using Dante.Domain.Catalogo;
using Dante.Domain.Execucoes;

namespace Dante.Application.Catalogo;

// Entrega de skills a uma sessão (AD-115). Só lê o catálogo: nenhuma porta de agente, permissão ou execução entra aqui,
// então a entrega não tem como mudar o que o agente pode fazer. Cada leitura confere de novo a concessão contra a versão
// ativa: desativar ou ativar outra versão tira a skill das sessões novas e das leituras seguintes. Interno: quem usa
// depende de IEntregaDeSkillsAppService.
internal sealed class EntregaDeSkillsAppService(ISkillRepository skills, IVersaoDaSkillRepository versoes)
    : IEntregaDeSkillsAppService
{
    public async Task<IReadOnlyList<SkillDaSessaoDto>> ListarParaSessaoAsync(IReadOnlyCollection<ConcessaoDeSkill> concessoes,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(concessoes);
        var lista = new List<SkillDaSessaoDto>();
        foreach (var concessao in concessoes.Distinct().OrderBy(concessao => concessao.Nome, StringComparer.Ordinal))
            if (await ResolverAsync(concessao, cancellationToken) is { } conteudo)
                lista.Add(new SkillDaSessaoDto(conteudo.Nome, conteudo.Descricao, concessao.Hash,
                    conteudo.Arquivos.Select(arquivo => arquivo.Nome).ToArray()));
        return lista;
    }

    public async Task<string> ListaCurtaAsync(IReadOnlyCollection<ConcessaoDeSkill> concessoes,
        CancellationToken cancellationToken = default)
    {
        var lista = await ListarParaSessaoAsync(concessoes, cancellationToken);
        if (lista.Count == 0) return "";
        var texto = new StringBuilder("Skills disponíveis (leia o conteúdo só quando for usar):\n");
        foreach (var skill in lista) texto.Append("- ").Append(skill.Nome).Append(": ").Append(skill.Descricao).Append('\n');
        return texto.ToString();
    }

    public async Task<string> LerAsync(IReadOnlyCollection<ConcessaoDeSkill> concessoes, string nome, string? caminho = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(concessoes);
        // Nome ou caminho pedidos pela sessão só aparecem numa mensagem depois de validados: um valor com credencial não
        // é repetido.
        if (!Skill.NomeValido(nome)) throw new InvalidOperationException("A skill pedida não está disponível para esta sessão.");
        var conteudo = null as ConteudoDaSkill;
        foreach (var concessao in concessoes.Where(concessao => concessao.Nome == nome).Distinct())
            conteudo ??= await ResolverAsync(concessao, cancellationToken);
        if (conteudo is null) throw new InvalidOperationException($"A skill {nome} não está disponível para esta sessão.");
        if (caminho is null || caminho == ConteudoDaSkill.NomeDasInstrucoes) return conteudo.Instrucoes;
        return conteudo.Arquivos.SingleOrDefault(arquivo => arquivo.Nome == caminho)?.Conteudo
               ?? throw new ArgumentException(InspecaoDeCredenciais.EmTexto(caminho) is null
                   ? $"A skill {nome} não tem o arquivo {caminho}."
                   : $"A skill {nome} não tem o arquivo pedido.");
    }

    // Ativa, com a versão ativa íntegra e o mesmo hash da concessão; qualquer outra coisa não chega. O estado da skill é
    // o gravado agora, nunca uma entidade rastreada neste escopo com o estado de antes de uma mudança feita em outro.
    private async Task<ConteudoDaSkill?> ResolverAsync(ConcessaoDeSkill concessao, CancellationToken cancellationToken)
    {
        var skill = await skills.ObterEstadoGravadoPorNomeAsync(concessao.Nome, cancellationToken);
        if (skill is not { Disponivel: true, IdVersaoAtiva: { } idAtiva }) return null;
        var versao = await versoes.ObterPorIdAsync(idAtiva, cancellationToken);
        if (versao is null || versao.IdSkill != skill.Id || versao.Numero != skill.NumeroDaVersaoAtiva ||
            versao.HashDoConteudo != concessao.Hash)
            return null;
        return versao.LerIntegro(skill.Nome);
    }
}
