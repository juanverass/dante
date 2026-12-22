namespace Dante.Application.Conectores;

// O que um conector devolveu a um tools/call (#420): só o texto dos itens de conteúdo, na ordem, e se o servidor marcou
// isError. Texto do servidor, nunca confiável: quem o entrega a um agente o marca como dado, com a origem, e o corta.
public sealed record RetornoDoConector(string Texto, bool Erro);
