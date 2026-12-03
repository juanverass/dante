namespace Dante.Cli;

// Códigos de saída estáveis da CLI (#361): contrato com scripts Bash e PowerShell ($? / $LASTEXITCODE). Um valor
// publicado aqui não muda de significado; código novo ganha número novo.
public static class CodigosDeSaida
{
    // Ajuda, versão ou plano obtido em AguardandoAutorizacaoHumana (tudo o que a leitura confere está satisfeito).
    public const int Sucesso = 0;

    // Falha inesperada. A mensagem é fixa: nenhum detalhe interno, valor de configuração ou exceção sai no terminal.
    public const int FalhaInterna = 1;

    // Comando, opção ou valor inválido. Nada foi composto nem lido.
    public const int UsoInvalido = 2;

    // Plano obtido e Bloqueado: algum gate verificável agora não está satisfeito (bloqueado, não configurado ou
    // indeterminado). O plano completo sai normalmente no stdout.
    public const int PlanoBloqueado = 3;

    // A configuração local do host existe e é inválida (por exemplo, sandbox ou conexão de código malformados), ou a do
    // modo remoto (#362: DANTE_REMOTO_URL, arquivo do token, cofre indisponível ou credencial já existente ao gerar).
    // Nenhuma leitura externa foi feita.
    public const int ConfiguracaoInvalida = 4;

    // Modo remoto (#362): autenticação ou autorização recusada. Credencial ausente, insegura ou malformada no cliente
    // (nada foi enviado), ou o host respondeu 401/403 (nada foi lido).
    public const int AutenticacaoRecusada = 5;

    // Modo remoto (#362): o transporte falhou. Rede, TLS, tempo esgotado, endpoint desabilitado, limite de taxa, erro do
    // host ou resposta fora do contrato v1. Nunca cai para o modo local.
    public const int FalhaRemota = 6;

    // Cadastro local (#373): o domínio recusou a operação (regra de agente, grupo, versão, hash ou participante). A
    // mensagem é a do próprio D.A.N.T.E.; nada foi gravado.
    public const int CadastroRecusado = 7;
    // Interrompido pelo usuário (Ctrl+C), como no shell.
    public const int Cancelado = 130;
}
