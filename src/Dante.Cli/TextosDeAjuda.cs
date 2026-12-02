namespace Dante.Cli;

// Textos de ajuda (#361). Exemplos válidos igualmente em Bash/zsh e PowerShell: só opções nomeadas, sem caracteres que
// um dos shells interprete (o # inicia comentário nos dois, por isso a Issue vai sem ele; @nome sem aspas é splatting no
// PowerShell, por isso o alias vai sem @ ou entre aspas simples).
public static class TextosDeAjuda
{
    public const string Geral =
        """
        dante - CLI do D.A.N.T.E.

        Uso:
          dante <comando> [opções]
          dante --help | --version

        Comandos:
          esteira plano   Mostra o plano Sombra da esteira para uma Issue (somente leitura).

        Opções globais:
          -h, --help      Mostra esta ajuda.
          --version       Mostra a versão.

        Códigos de saída:
          0    sucesso (ajuda, versão ou plano aguardando autorização humana)
          1    falha interna
          2    uso inválido
          3    plano bloqueado (o plano sai completo no stdout)
          4    configuração local do host inválida
          130  interrompido (Ctrl+C)

        stdout recebe só dados; erros vão para o stderr. Credenciais nunca entram por argumento.
        Use "dante esteira plano --help" para os detalhes do comando.

        """;

    public const string EsteiraPlano =
        """
        dante esteira plano - plano Sombra da esteira (AD-85)

        Mostra o que uma execução supervisionada faria com a Issue: identidade (Issue, SHA base, hash), grupo,
        implementador, revisor, cotas, gates a-h e bloqueios. Somente leitura: não faz claim, não comenta, não muda
        label, não cria branch, PR ou execução, não grava no banco e não inicia agente nem sessão.

        Uso:
          dante esteira plano --repo <alias> --grupo <nome> [--issue <numero>] [--sha <sha>] [--json]

        Opções:
          --repo <alias>      Repositório cadastrado: dante ou '@dante' (o @ é opcional). Obrigatória.
          --grupo <nome>      Grupo Roteiro que executaria a Issue (como engenharia). Obrigatória.
          --issue <numero>    Issue a reavaliar pelos gates da seleção. Sem ela, a próxima candidata.
          --sha <sha>         SHA base de um plano anterior (40 ou 64 hexadecimais); se a base mudou, o plano bloqueia.
          --json              Saída JSON estável (formato dante.esteira.plano/v1) para scripts.
          -h, --help          Mostra esta ajuda.

        Exemplos (Bash, zsh e PowerShell):
          dante esteira plano --repo dante --grupo engenharia --issue 359
          dante esteira plano --repo '@dante' --grupo engenharia --issue 359 --sha <sha> --json

        No PowerShell, @dante sem aspas é splatting: use dante ou '@dante'. Não use # antes do número da Issue.

        Modo de conexão: local. O plano é montado no próprio host com a configuração do usuário que executa (variáveis
        de ambiente do serviço e appsettings.json ao lado do executável). Sem banco, GitHub App, política ou grupo, o
        gate respectivo sai não configurado, sem acesso à rede. O modo remoto (outra máquina falando com o host) ainda
        não existe: depende de um endpoint autenticado, que não é contornado.

        Códigos de saída: 0 aguardando autorização humana; 3 bloqueado; 2 uso inválido; 4 configuração inválida;
        1 falha interna; 130 interrompido.

        """;
}
