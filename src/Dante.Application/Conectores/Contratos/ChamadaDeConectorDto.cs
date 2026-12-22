namespace Dante.Application.Conectores;

// Desfecho de uma chamada que passou pelo gateway (#420). Executada: o conector respondeu. ErroDaFerramenta: respondeu com
// isError. Indisponivel: credencial ausente, contenção, prazo, tamanho, queda, protocolo ou ferramenta mudada no servidor;
// a mensagem é curta e do D.A.N.T.E., e a sessão continua.
public enum DesfechoDaChamadaDeConector
{
    Executada,
    ErroDaFerramenta,
    Indisponivel
}

// Retorno para o agente: Conteudo é dado não confiável do conector (ou a mensagem curta de indisponibilidade), já cortado
// no limite; Cortado diz se algo ficou de fora.
public sealed record ChamadaDeConectorDto(string Conector, string Ferramenta, DesfechoDaChamadaDeConector Desfecho,
    string Conteudo, bool Cortado);
