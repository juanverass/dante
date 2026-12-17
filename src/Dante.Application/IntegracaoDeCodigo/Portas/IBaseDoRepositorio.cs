namespace Dante.Application.IntegracaoDeCodigo;

// Traz para o repositório cadastrado o commit que o claim congelou como base (#369, AD-97). Só acrescenta objetos e uma
// referência refs/dante/base/<sha>: não muda branch, HEAD, index nem arquivo do checkout. Quem roda é o host, com a credencial
// de leitura; nenhum agente chama.
public interface IBaseDoRepositorio
{
    // Garante que o commit existe localmente. Falha: FalhaNoProvedorDeCodigoException ou InvalidOperationException com o motivo.
    Task GarantirAsync(string alias, string sha, CancellationToken cancellationToken = default);
}
