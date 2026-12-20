using Dante.Domain.Catalogo;

namespace Dante.Application.Catalogo;

// Entrega a uma sessão as skills concedidas a uma versão de agente (AD-115). A concessão (nome e hash inteiro) é da
// versão do agente (#412); aqui só é conferida. Uma skill só chega se está Ativa e o hash concedido é o da versão
// ativa íntegra; senão fica de fora, sem aviso no texto da sessão. A entrega é só texto: não muda ferramenta,
// permissão, perfil nem repositório de ninguém.
public interface IEntregaDeSkillsAppService
{
    // Lista curta para o início da sessão, em ordem de nome.
    Task<IReadOnlyList<SkillDaSessaoDto>> ListarParaSessaoAsync(IReadOnlyCollection<ConcessaoDeSkill> concessoes,
        CancellationToken cancellationToken = default);
    // A mesma lista em Markdown, vazia quando nada chega.
    Task<string> ListaCurtaAsync(IReadOnlyCollection<ConcessaoDeSkill> concessoes, CancellationToken cancellationToken = default);
    // Conteúdo sob demanda: as instruções (caminho nulo ou SKILL.md) ou um arquivo de apoio. Conferido de novo a cada
    // leitura: skill desativada, trocada ou não concedida é recusada (InvalidOperationException).
    Task<string> LerAsync(IReadOnlyCollection<ConcessaoDeSkill> concessoes, string nome, string? caminho = null,
        CancellationToken cancellationToken = default);
}
