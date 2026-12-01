namespace Dante.Application.IntegracaoDeCodigo;

// Concluida: toda Issue nomeada foi avaliada com dados completos; só aqui existe próxima candidata.
// Incompleta: faltou parte dos dados (paginação no limite, histórico incompleto, avaliação limitada); as candidatas são
// informativas e nenhuma é a próxima. Falhou: nada confiável foi lido.
public enum SituacaoDaSelecao
{
    Concluida,
    Incompleta,
    Falhou
}
