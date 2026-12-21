namespace Dante.Application.Catalogo;

// Catálogo de skills versionadas (AD-115), no padrão da AD-69: identidade (nome, estado) separada do conteúdo (versões
// imutáveis com hash), e uma versão só vale depois de ativada por decisão humana vinculada ao hash. Recusas de entrada
// viram ArgumentException; de estado (versão adulterada, já ativa, skill inexistente), InvalidOperationException; corrida
// de gravação, ConflitoDeConcorrenciaException. As mensagens podem ser mostradas ao usuário. Agente não cria nem edita
// skill: só quem chama este cadastro, que nenhuma ferramenta de agente expõe.
public interface ICatalogoDeSkillsAppService
{
    // Importa a pasta local; a skill é a do name do SKILL.md. Conteúdo novo cria a próxima versão, não ativada; conteúdo
    // igual a uma versão existente não cria nada e devolve aquela versão.
    Task<ImportacaoDeSkillDto> ImportarAsync(string diretorio, long idDoAutor, CancellationToken cancellationToken = default);
    // Inclui versões e ativações, da mais recente para a mais antiga.
    Task<SkillDto?> ObterAsync(string nome, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<SkillDto>> ListarAsync(CancellationToken cancellationToken = default);
    // Decisão humana: hashConfirmado é o hash (ou o prefixo exibido, ao menos 12 caracteres) que a pessoa viu.
    Task<SkillDto> AtivarAsync(string nome, int numeroDaVersao, string hashConfirmado, long idDoAutor,
        CancellationToken cancellationToken = default);
    // Nenhuma sessão nova recebe a skill até nova ativação.
    Task<SkillDto> DesativarAsync(string nome, CancellationToken cancellationToken = default);
}
