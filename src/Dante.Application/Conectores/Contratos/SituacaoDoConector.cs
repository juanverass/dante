namespace Dante.Application.Conectores;

// Desabilitado: o arquivo do conector (ou o diretório do catálogo) é inválido, e nada foi contatado. Indisponivel: o
// arquivo é válido, mas falta credencial ou contenção, ou o servidor falhou (prazo, tamanho, queda, protocolo).
// Disponivel: a conversa terminou e as ferramentas foram conferidas; cada uma tem sua própria situação.
public enum SituacaoDoConector
{
    Desabilitado,
    Indisponivel,
    Disponivel
}
