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

    // A configuração local do host existe e é inválida (por exemplo, sandbox ou conexão de código malformados). Nenhuma
    // leitura externa foi feita.
    public const int ConfiguracaoInvalida = 4;

    // Interrompido pelo usuário (Ctrl+C), como no shell.
    public const int Cancelado = 130;
}
