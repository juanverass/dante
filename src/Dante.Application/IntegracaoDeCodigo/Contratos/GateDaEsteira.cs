namespace Dante.Application.IntegracaoDeCodigo;

// Gates explícitos para a futura execução supervisionada (#359, itens a–h da Issue), na ordem.
public enum GateDaEsteira
{
    // (a) GitHub App de leitura instalada e autorizada no repositório (AD-80).
    GitHubAppDeLeitura,
    // (b) Política externa válida e Issue autorizada por humano, com a identidade presa ao SHA base (AD-80).
    PoliticaEIssueAutorizada,
    // (c) Agente escritor com confinamento conferido pelo host e cota conhecida (AD-79, AD-84).
    AgenteEscritor,
    // (d) Revisor independente, somente leitura, em revisão confinada (AD-69, AD-79).
    RevisorIndependente,
    // (e) CI manual no head exato da PR (AD-76/77, workflow_dispatch com -m:1).
    CiNoHeadExato,
    // (f) Aprovação humana do hash de cada mutação GitHub (AD-72, AD-82, AD-83).
    AprovacaoDeCadaMutacao,
    // (g) Evidência de proteção da credencial do push (risco residual da AD-82).
    ProtecaoDaCredencialDoPush,
    // (h) Migrations canônicas, serviço e ativação só com autorização operacional separada.
    AutorizacaoOperacional
}
