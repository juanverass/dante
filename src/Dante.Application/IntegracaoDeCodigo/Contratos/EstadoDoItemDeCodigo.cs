namespace Dante.Application.IntegracaoDeCodigo;

// Estado de uma Issue (ou de um PR lido pela lista de Issues) quando foi lido. Concluido é só Issue fechada como
// concluída ou PR mesclado: fechada como não planejada, duplicada ou sem motivo, e PR fechado sem merge, são
// FechadoSemConclusao e nunca resolvem uma dependência.
public enum EstadoDoItemDeCodigo
{
    Aberto,
    Concluido,
    FechadoSemConclusao
}
