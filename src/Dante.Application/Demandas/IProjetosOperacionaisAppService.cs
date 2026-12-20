using Dante.Application.Execucoes;

namespace Dante.Application.Demandas;

// Cadastro e consulta de projetos operacionais (AD-103), sempre filtrados pelo dono: projeto de outro dono é tratado como
// inexistente. Recusas de entrada viram ArgumentException; de estado (chave em uso, projeto arquivado, participante
// inválido), InvalidOperationException; corrida de gravação, ConflitoDeConcorrenciaException. As mensagens podem ser
// mostradas ao usuário. Nada aqui executa demandas, e remoção física não existe.
public interface IProjetosOperacionaisAppService
{
    // Grupos e agentes precisam existir e não estar arquivados; o espaço/projeto do Brain é só referenciado por Id.
    Task<ProjetoOperacionalDto> CriarAsync(ProprietarioDaExecucao dono, NovoProjetoOperacionalDto novo,
        CancellationToken cancellationToken = default);
    Task<ProjetoOperacionalDto?> ObterAsync(ProprietarioDaExecucao dono, string chave, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<ProjetoOperacionalDto>> ListarAsync(ProprietarioDaExecucao dono, bool incluirArquivados = false,
        CancellationToken cancellationToken = default);
    // Recusado enquanto houver demanda fora de Concluida e Cancelada.
    Task<ProjetoOperacionalDto> ArquivarAsync(ProprietarioDaExecucao dono, string chave, CancellationToken cancellationToken = default);
}
