namespace Dante.Application.IntegracaoDeCodigo;

// Por que a leitura no provedor de código não produziu um resultado confiável (#346). Diz respeito à leitura, nunca ao
// conteúdo: nenhum motivo autoriza executar nada.
//   NaoConfigurado  falta conexão, credencial, cadastro ou política no host; nada foi pedido à rede
//   NaoAutorizado   a conexão, o alias ou o repositório não conferem, ou o provedor recusou a credencial
//   SemPermissao    a credencial é válida, mas não tem a permissão de leitura necessária
//   NaoEncontrado   o item não existe (ou foi transferido) neste repositório
//   LimiteDeTaxa    o provedor limitou a taxa; RepetirApos diz quando tentar
//   Indisponivel    tempo limite, rede ou 5xx depois das tentativas da política
//   Incompleto      a paginação parou no limite com mais itens anunciados
//   Inconsistente   a resposta não confere com o pedido ou não tem a forma esperada
public enum MotivoDaFalhaDeCodigo
{
    NaoConfigurado,
    NaoAutorizado,
    SemPermissao,
    NaoEncontrado,
    LimiteDeTaxa,
    Indisponivel,
    Incompleto,
    Inconsistente
}
