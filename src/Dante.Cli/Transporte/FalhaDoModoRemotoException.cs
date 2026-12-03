namespace Dante.Cli.Transporte;

// Por que o modo remoto não entregou um plano (#362). Cada valor tem mensagem fixa e código de saída próprios na
// AplicacaoDaCli; nenhum carrega o token, a URL, o corpo da resposta ou a mensagem de uma exceção.
public enum FalhaDoModoRemoto
{
    // DANTE_REMOTO_URL ausente, malformada, com credencial embutida ou sem TLS fora de loopback.
    ConfiguracaoInvalida,
    // A origem escolhida não tem credencial.
    CredencialAusente,
    // O arquivo da credencial pode ser lido por grupo ou outros, é link simbólico ou está em diretório alheio (#365).
    CredencialInsegura,
    // O conteúdo da origem não tem a forma de um token da CLI.
    CredencialMalformada,
    // "credencial gerar" encontrou uma credencial na origem; nada foi sobrescrito.
    CredencialJaExiste,
    // O cofre não pôde ser lido ou gravado (API do Windows, permissão, disco).
    CofreIndisponivel,
    // 401: o host não reconheceu a credencial (desconhecida, revogada ou recusada).
    NaoAutenticado,
    // 403: credencial válida sem permissão para o repositório ou a operação, ou transporte inseguro.
    AcessoNegado,
    // 404: o host não oferece o endpoint (desabilitado por padrão).
    EndpointIndisponivel,
    // 429: limite de consultas do cliente, ou de tentativas sem autenticação da origem (#365), atingido.
    LimiteDeTaxa,
    // 400: o host recusou o pedido.
    PedidoRecusado,
    // 5xx.
    FalhaNoHost,
    // Conexão, DNS ou porta.
    Rede,
    // Handshake TLS recusado (certificado não confiável, nome diferente).
    Tls,
    // Sem resposta completa dentro do limite.
    TempoEsgotado,
    // Resposta fora do contrato: redirecionamento, tipo, tamanho, JSON, formato diferente de v1 ou outro pedido.
    RespostaInvalida
}

public sealed class FalhaDoModoRemotoException(FalhaDoModoRemoto falha, string? origem = null, Exception? causa = null)
    : Exception($"Modo remoto: {falha}.", causa)
{
    public FalhaDoModoRemoto Falha { get; } = falha;

    // Descrição fixa da origem da credencial (nunca o conteúdo), para orientar o usuário.
    public string? Origem { get; } = origem;
}
