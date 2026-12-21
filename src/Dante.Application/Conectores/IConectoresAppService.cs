namespace Dante.Application.Conectores;

// Consulta do estado dos conectores MCP externos declarados no host (#404). Somente leitura: abre a conversa com cada
// conector válido para listar e conferir as ferramentas, sem chamar nenhuma e sem mostrar credencial.
public interface IConectoresAppService
{
    Task<EstadoDosConectoresDto> ConsultarAsync(CancellationToken cancellationToken = default);
}
