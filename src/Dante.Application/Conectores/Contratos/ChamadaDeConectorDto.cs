using Dante.Domain.Execucoes;

namespace Dante.Application.Conectores;

// Desfecho de uma chamada que passou pelo gateway (#420). Executada: o conector respondeu. ErroDaFerramenta: respondeu com
// isError. Indisponivel: credencial ausente, contenção, prazo, tamanho, queda, protocolo ou ferramenta mudada no servidor;
// a mensagem é curta e do D.A.N.T.E., e a sessão continua. Pedida (#426, AD-125): ferramenta de efeito externo; o conector não
// foi contatado, e o pedido de aprovação foi gravado (ou o vigente do mesmo payload devolvido).
public enum DesfechoDaChamadaDeConector
{
    Executada,
    ErroDaFerramenta,
    Indisponivel,
    Pedida
}

// Retorno para o agente: Conteudo é dado não confiável do conector (ou a mensagem curta de indisponibilidade, ou o aviso do
// pedido), já cortado no limite; Cortado diz se algo ficou de fora.
public sealed record ChamadaDeConectorDto(string Conector, string Ferramenta, DesfechoDaChamadaDeConector Desfecho,
    string Conteudo, bool Cortado)
{
    // Só em Pedida.
    public PedidoDeConectorDto? Pedido { get; init; }
}

// O pedido gravado: o código que o agente e o dono veem (o id curto do /acoes), o estado e o dono da execução. Aprovado: a
// autorização prévia do projeto já o aprovou, e o Worker o executa sem a sessão.
public sealed record PedidoDeConectorDto(Guid Id, string Codigo, EstadoDaAprovacaoDeAcao Estado, string CanalDoDono, long IdDoDono)
{
    public const int TamanhoDoCodigo = 8;

    public bool Aprovado => Estado == EstadoDaAprovacaoDeAcao.Aprovada;

    public static string CodigoDe(Guid id) => id.ToString("N", System.Globalization.CultureInfo.InvariantCulture)[..TamanhoDoCodigo];
}
