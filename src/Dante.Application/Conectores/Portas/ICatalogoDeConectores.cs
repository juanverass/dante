namespace Dante.Application.Conectores;

// Catálogo de conectores MCP do host (#404), lido a cada chamada de um diretório fora de qualquer repositório Git. Um
// arquivo inválido vira ArquivoDeConector com motivo e não afeta os demais. Não contata servidor nem lê credencial.
public interface ICatalogoDeConectores
{
    CatalogoDeConectoresLido Ler();
}
