namespace Dante.Application.Automacao;

// Cadastro versionado de rotinas (AD-118), no padrão da AD-69: identidade (nome, estado) separada do comportamento
// (versões imutáveis com hash), e uma versão só vale depois de ativada por decisão humana vinculada ao hash. Recusas de
// entrada viram ArgumentException; de estado (nome em uso, rotina arquivada, versão adulterada ou vencida),
// InvalidOperationException; corrida de gravação, ConflitoDeConcorrenciaException. As mensagens podem ser mostradas ao
// usuário. Nada aqui dispara rotina (#427); remoção física não existe.
public interface ICadastroDeRotinasAppService
{
    // Cria a rotina Inativa e a v1, ainda não ativada.
    Task<RotinaDto> CriarAsync(NovaRotinaDto nova, CancellationToken cancellationToken = default);
    // Inclui versões e ativações, da mais recente para a mais antiga.
    Task<RotinaDto?> ObterAsync(string nome, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<RotinaDto>> ListarAsync(bool incluirArquivadas = false, CancellationToken cancellationToken = default);
    // Cria a próxima versão, não ativada; recusa quando nada muda. A versão ativa continua a mesma até nova ativação.
    Task<RotinaDto> EditarAsync(string nome, ConfiguracaoDaRotinaDto configuracao, long idDoAutor,
        CancellationToken cancellationToken = default);
    // Decisão humana: hashConfirmado é o hash (ou o prefixo exibido, ao menos 12 caracteres) que a pessoa viu.
    Task<RotinaDto> AtivarAsync(string nome, int numeroDaVersao, string hashConfirmado, long idDoAutor,
        CancellationToken cancellationToken = default);
    Task<RotinaDto> PausarAsync(string nome, CancellationToken cancellationToken = default);
    Task<RotinaDto> RetomarAsync(string nome, CancellationToken cancellationToken = default);
    Task<RotinaDto> ArquivarAsync(string nome, CancellationToken cancellationToken = default);
}
