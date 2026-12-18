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
          esteira plano             Mostra o plano Sombra da esteira para uma Issue (somente leitura).
          supervisionar             Opera o Worker local com aprovações humanas.
          tui                       Painel interativo do Worker local: projetos, grupos, agentes, execuções e aprovações.
          cadastro                  Cadastro administrativo local de agentes e grupos (só no host).
          remoto credencial gerar   Gera a credencial deste cliente para o modo remoto (só o hash é exibido).
          web                       Acesso web do dono (só no host): código de entrada e sessões.

        Opções globais:
          -h, --help      Mostra esta ajuda.
          --version       Mostra a versão.

        Códigos de saída:
          0    sucesso (ajuda, versão ou plano aguardando autorização humana)
          1    falha interna
          2    uso inválido
          3    plano bloqueado (o plano sai completo no stdout)
          4    configuração inválida (do host no modo local, ou do modo remoto)
          5    modo remoto: autenticação ou autorização recusada
          6    modo remoto: falha de rede, TLS, tempo, endpoint indisponível ou resposta inválida
          7    cadastro recusado pelas regras do domínio (nada gravado)
          130  interrompido (Ctrl+C)

        stdout recebe só dados; erros vão para o stderr. Credenciais nunca entram por argumento.
        Use "dante esteira plano --help", "dante cadastro --help", "dante remoto --help" e "dante web --help" para os
        detalhes.

        """;

    public const string EsteiraPlano =
        """
        dante esteira plano - plano Sombra da esteira (AD-85)

        Mostra o que uma execução supervisionada faria com a Issue: identidade (Issue, SHA base, hash), grupo,
        implementador, revisor, cotas, gates a-h e bloqueios. Somente leitura: não faz claim, não comenta, não muda
        label, não cria branch, PR ou execução, não grava no banco e não inicia agente nem sessão.

        Uso:
          dante esteira plano --repo <alias> --grupo <nome> [--issue <numero>] [--sha <sha>] [--json]
                              [--modo local|remoto]

        Opções:
          --repo <alias>      Repositório cadastrado: dante ou '@dante' (o @ é opcional). Obrigatória.
          --grupo <nome>      Grupo Roteiro que executaria a Issue (como engenharia). Obrigatória.
          --issue <numero>    Issue a reavaliar pelos gates da seleção. Sem ela, a próxima candidata.
          --sha <sha>         SHA base de um plano anterior (40 ou 64 hexadecimais); se a base mudou, o plano bloqueia.
          --json              Saída JSON estável (formato dante.esteira.plano/v1) para scripts.
          --modo <modo>       local (padrão) ou remoto; sem ela, vale DANTE_MODO. Nunca troca de modo sozinha.
          -h, --help          Mostra esta ajuda.

        Exemplos (Bash, zsh e PowerShell):
          dante esteira plano --repo dante --grupo engenharia --issue 359
          dante esteira plano --repo '@dante' --grupo engenharia --issue 359 --sha <sha> --json

        No PowerShell, @dante sem aspas é splatting: use dante ou '@dante'. Não use # antes do número da Issue.

        Modo local: o plano é montado no próprio host com a configuração do usuário que executa (variáveis de ambiente
        do serviço e appsettings.json ao lado do executável). Sem banco, GitHub App, política ou grupo, o gate
        respectivo sai não configurado, sem acesso à rede.

        Modo remoto: o plano é pedido ao host em DANTE_REMOTO_URL (https), autenticado pela credencial deste cliente
        (veja dante remoto --help). Mesmo plano e mesmo JSON v1; nenhum segredo do host sai dele. Se o remoto falhar,
        a CLI sai com 4, 5 ou 6 e não consulta o modo local.

        Códigos de saída: 0 aguardando autorização humana; 3 bloqueado; 2 uso inválido; 4 configuração inválida;
        5 autenticação recusada; 6 falha remota; 1 falha interna; 130 interrompido.

        """;

    public const string Remoto =
        """
        dante remoto - modo remoto da CLI (AD-87)

        A CLI consulta o DANTE de outra máquina pelo endpoint autenticado e somente leitura da WebApi do host. O
        endpoint vem desabilitado; habilitá-lo e expor o host são decisões operacionais do host.

        Uso:
          dante remoto credencial gerar
          dante esteira plano --modo remoto --repo <alias> --grupo <nome> [...]

        dante remoto credencial gerar
          Gera um token de 256 bits neste cliente, grava-o no cofre do usuário e imprime no stdout só o hash
          (sha256:...), que o operador declara no host em CliRemota:Clientes:<cliente>:HashDoToken. O token nunca é
          exibido, nunca entra por argumento e não é copiado do host. Se o cofre já tiver uma credencial, nada é
          sobrescrito (código 4).

        Cofre da credencial (uma origem por execução, sem alternativa automática):
          Windows         Gerenciador de Credenciais, credencial genérica dante-cli (remover: cmdkey /delete:dante-cli)
          Linux, macOS    ~/.config/dante/token-remoto (ou $XDG_CONFIG_HOME/dante/token-remoto), permissão 600,
                          sem link simbólico, num diretório que grupo e outros não alteram; senão, código 5
          Qualquer        DANTE_REMOTO_TOKEN_ARQUIVO=<caminho absoluto> escolhe esse arquivo

        Ambiente:
          DANTE_REMOTO_URL    https://host[:porta]/ do host (http:// só para localhost). Obrigatória no modo remoto.
          DANTE_MODO          local ou remoto, quando --modo não é informada.

        Revogar: o operador marca CliRemota:Clientes:<cliente>:Revogado=true (ou remove o cliente) no host.

        Códigos de saída: 0 sucesso; 2 uso inválido; 4 configuração inválida ou credencial já existente;
        5 autenticação recusada; 6 falha remota.

        """;

    public const string Cadastro =
        """
        dante cadastro - cadastro administrativo local de agentes e grupos (#373)

        Cria agentes e grupos e ativa versões de grupo com as mesmas regras do cadastro pelo Telegram (versões
        imutáveis, hash, revisor sem escrita, confinamento de escrita do host). Só no próprio host: não existe no modo
        remoto nem na WebApi. Nunca migra o banco, não inicia Worker, esteira nem sessão de agente.

        Uso:
          dante cadastro agente criar --arquivo <agente.json> --autor <apelido> --banco <host:porta/database> [--json]
          dante cadastro grupo criar --arquivo <grupo.json> --autor <apelido> --banco <host:porta/database> [--json]
          dante cadastro grupo ativar <nome> --versao <n> --hash <hash> --autor <apelido> --banco <host:porta/database>
                                     [--json]
          dante cadastro listar --banco <host:porta/database> [--arquivados] [--json]

        Opções:
          --arquivo <caminho>  JSON com a configuração (arquivo regular de até 64 KiB). Sem autor, banco ou credencial.
          --autor <apelido>    Apelido de CadastroLocal:Autores:<apelido>:Id; o ID precisa estar em
                               CadastroLocal:ProprietariosPermitidos.
          --banco <destino>    Confirmação do destino: igual ao de ConnectionStrings__Dante e presente em
                               CadastroLocal:BancosPermitidos. A porta 5432 (banco canônico) é sempre recusada.
          --versao <n>         Versão do grupo a ativar.
          --hash <hash>        Hash da versão (ou os 12 primeiros caracteres) que você conferiu na criação.
          --arquivados         Inclui arquivados na listagem.
          --json               Saída JSON estável (formato dante.cadastro/v1).

        Configuração (só no host):
          ConnectionStrings__Dante       só pelo ambiente do processo; nunca argumento, JSON ou appsettings.json.
          CadastroLocal__BancosPermitidos  destinos host:porta/database aceitos, separados por vírgula (vazia recusa).
          CadastroLocal__Autores__<apelido>__Id  ID gravado como autor.
          CadastroLocal__ProprietariosPermitidos  IDs autorizados, separados por vírgula.
          Telegram__AllowedUserIds       lista legada, consultada se a lista local estiver ausente.

        Cada gravação registra intenção e resultado em ~/.local/state/dante/cadastro-local.jsonl (600), com a origem
        cli-local. Modelo ou esforço no JSON do agente fazem o catálogo do driver ser consultado (processo efêmero).

        """;

    public const string Web =
        """
        dante web - acesso web do dono (AD-136)

        Só no host, sobre o estado local da seção AcessoWeb (desligada por padrão: exige AcessoWeb__Habilitado=true e
        AcessoWeb__Diretorio). Não fala com a WebApi pela rede e não aceita --modo.

        Uso:
          dante web codigo gerar              Gera o código de entrada de uso único (sai no stdout). Vale poucos minutos
                                              e aceita poucas tentativas; gerar outro invalida o anterior.
          dante web sessoes listar            Lista as sessões ativas (Id, criação, renovação, expiração e limite).
          dante web sessoes revogar <id>      Revoga uma sessão; a próxima requisição dela é recusada.
          dante web sessoes revogar --todas   Revoga todas as sessões.

        No host só ficam os hashes do código e das sessões; nenhuma senha é guardada.

        """;
}
