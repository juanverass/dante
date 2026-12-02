namespace Dante.Application.IntegracaoDeCodigo;

// Satisfeito: conferido agora, por leitura. Pendente: depende de decisão humana ou operacional futura, que nenhuma
// leitura satisfaz. Bloqueado: conferido e recusado. NaoConfigurado: falta configuração no host (App, política, grupo,
// conexão); nunca vale como satisfeito. Indeterminado: a leitura falhou ou veio incompleta; nunca vale como satisfeito.
public enum SituacaoDoGateDaEsteira
{
    Satisfeito,
    Pendente,
    Bloqueado,
    NaoConfigurado,
    Indeterminado
}
