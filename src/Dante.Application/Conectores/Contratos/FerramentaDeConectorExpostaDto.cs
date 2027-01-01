namespace Dante.Application.Conectores;

// Ferramenta de leitura que o dante_conectores mostra a uma sessão (#420): nome exposto (<conector>__<ferramenta>), a
// origem e o schema canônico declarado pelo dono do host. A descrição é do D.A.N.T.E.; nada do servidor entra aqui.
// CriaPedido (#426, AD-125): ferramenta de efeito externo; chamá-la só grava o pedido de aprovação, nada chega ao conector.
public sealed record FerramentaDeConectorExpostaDto(string Nome, string Conector, string Ferramenta, string Schema, string Descricao,
    bool CriaPedido = false);
