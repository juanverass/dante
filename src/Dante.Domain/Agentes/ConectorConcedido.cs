namespace Dante.Domain.Agentes;

// Conector (servidor de ferramentas externo ao D.A.N.T.E.) que uma versão concede (AD-116), com a lista fechada das
// ferramentas dele que o agente pode chamar. A forma é conferida por ConfiguracaoDoAgente; esta entrega não conecta nada.
public sealed record ConectorConcedido(string Nome, IReadOnlyList<string> Ferramentas);
