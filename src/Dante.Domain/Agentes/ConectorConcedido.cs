namespace Dante.Domain.Agentes;

// Conector (servidor de ferramentas externo ao D.A.N.T.E.) que uma versão concede (AD-116), com a lista fechada das
// ferramentas dele que o agente pode chamar. A forma é conferida por ConfiguracaoDoAgente. Quem aplica é o dante_conectores
// (#420, AD-124), só para as ferramentas que o host declara como leitura.
public sealed record ConectorConcedido(string Nome, IReadOnlyList<string> Ferramentas);
