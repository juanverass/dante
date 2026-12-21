namespace Dante.Application.Catalogo;

// Lê uma pasta local no formato SKILL.md (AD-115). Nada é executado nem baixado. Link, caminho que sai da pasta, arquivo
// grande demais, script, binário ou arquivo executável recusam a pasta inteira (ArgumentException com mensagem para o
// usuário), sem ignorar nada.
public interface ILeitorDeDiretorioDeSkill
{
    Task<DiretorioDeSkillLidoDto> LerAsync(string diretorio, CancellationToken cancellationToken = default);
}
