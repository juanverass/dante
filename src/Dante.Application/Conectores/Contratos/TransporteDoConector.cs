namespace Dante.Application.Conectores;

// Como o D.A.N.T.E. fala com um servidor MCP externo (#404, AD-117). Stdio: um executável fixo do host, lançado em
// contenção, com o protocolo em stdin/stdout. Http: uma URL HTTPS (transporte Streamable HTTP do MCP).
public enum TransporteDoConector
{
    Stdio,
    Http
}
