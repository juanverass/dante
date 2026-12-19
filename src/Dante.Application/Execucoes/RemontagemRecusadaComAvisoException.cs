namespace Dante.Application.Execucoes;

// A remontagem do payload encontrou um fato que o dono precisa saber (#416, AD-131): por exemplo, um commit de outra pessoa
// na branch da PR depois da aprovação. O gateway cancela sem executar, como em qualquer remontagem impossível, mas grava
// este aviso no lugar do motivo genérico. A mensagem é montada pelo D.A.N.T.E. (nunca texto do provedor ou de terceiros) e
// ainda passa pela redação de segredos antes de ir ao ledger e ao Telegram.
public sealed class RemontagemRecusadaComAvisoException(string aviso) : InvalidOperationException(aviso);
