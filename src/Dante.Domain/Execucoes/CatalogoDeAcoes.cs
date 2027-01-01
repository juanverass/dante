using System.Text.RegularExpressions;

namespace Dante.Domain.Execucoes;

// Risco de uma ação do D.A.N.T.E. (AD-72, #311). Leitura: só lê. EscritaInterna: altera o ledger ou um artefato local do
// próprio D.A.N.T.E. (worktree, branch local), sem sair da máquina. EfeitoExterno: alcança algo fora dela (push, PR,
// comentário, API de terceiros).
public enum ClasseDeRisco
{
    Leitura,
    EscritaInterna,
    EfeitoExterno
}

// Quando uma ação exige aprovação humana do gateway (AD-72). Nunca: executa sem pedido (as ferramentas do
// dante_coordenacao, que já têm autorização própria). Sempre: só com aprovação válida. ConformeModo: quem chama informa se
// o modo da sessão exige aprovação; o mapeamento do modo é do gateway (PR 2), não deste catálogo.
public enum PoliticaDeAprovacao
{
    Nunca,
    ConformeModo,
    Sempre
}

// Forma de um parâmetro de ação. Texto: uma linha, sem caractere de controle. TextoLongo: várias linhas (\n). HashSha256:
// 64 hexadecimais minúsculos. ShaDeCommit: 40 (SHA-1) ou 64 (SHA-256) hexadecimais minúsculos. NomeDeBranch: nome de ref
// local seguro (sem "..", "//", "@{", espaço, ponta "/" ou ".", nem ".lock"). Email: endereço simples, sem espaço nem <>.
// Inteiro: decimal positivo sem zero à esquerda (número ou ID no provedor de código, #350). ArquivoDeWorkflow: nome de arquivo .yml
// ou .yaml, sem diretório (#473). Json: um valor JSON (objeto, lista ou escalar), gravado na forma canônica: chaves em ordem ordinal, sem
// espaços, sem chave repetida e com no máximo InspecaoDeCredenciais.ProfundidadeMaxima níveis (#407).
public enum TipoDeParametroDaAcao
{
    Texto,
    TextoLongo,
    HashSha256,
    ShaDeCommit,
    NomeDeBranch,
    Email,
    Inteiro,
    ArquivoDeWorkflow,
    Json
}

// Todo parâmetro declarado é obrigatório: o payload aprovado é sempre completo, nunca completado depois.
public sealed record ParametroDaAcao(string Nome, TipoDeParametroDaAcao Tipo, int Maximo, string Descricao, int Minimo = 1);

// Ação conhecida pelo gateway (AD-72): nome único no catálogo, risco, política e parâmetros. O que não está em
// CatalogoDeAcoes não existe para o D.A.N.T.E.: não é exposto, pedido nem executado. Construir uma definição fora do
// catálogo não a torna válida: o payload só é montado para a instância do próprio catálogo.
public sealed class DefinicaoDeAcao
{
    public DefinicaoDeAcao(string nome, ClasseDeRisco risco, PoliticaDeAprovacao politica, bool exigeRepositorio,
        string descricao, IReadOnlyList<ParametroDaAcao> parametros, bool inspecionaConteudo = false)
    {
        Nome = nome;
        Risco = risco;
        Politica = politica;
        ExigeRepositorio = exigeRepositorio;
        Descricao = descricao;
        Parametros = parametros;
        InspecionaConteudo = inspecionaConteudo;
    }

    public string Nome { get; }
    public ClasseDeRisco Risco { get; }
    public PoliticaDeAprovacao Politica { get; }
    // O alvo do payload é o alias de um repositório (@alias); sem ele, a ação não tem alvo.
    public bool ExigeRepositorio { get; }
    public string Descricao { get; }
    public IReadOnlyList<ParametroDaAcao> Parametros { get; }
    // Todo parâmetro de texto passa por InspecaoDeCredenciais.EmTexto e todo Json por EmJson (#407, AD-113, AD-145). Só as ações da
    // plataforma: as anteriores não passam a usar a inspeção, e o payload e o hash delas não mudam.
    public bool InspecionaConteudo { get; }

    // Pedido de aprovação só existe para ação que pode exigi-lo.
    public bool Protegida => Politica != PoliticaDeAprovacao.Nunca;

    // modoExigeAprovacao só conta para ConformeModo; vem de quem conhece o modo da sessão.
    public bool ExigeAprovacao(bool modoExigeAprovacao) => Politica switch
    {
        PoliticaDeAprovacao.Sempre => true,
        PoliticaDeAprovacao.ConformeModo => modoExigeAprovacao,
        _ => false
    };
}

// Catálogo fechado do gateway (AD-72, #311). Uma ação nova entra aqui, com migration que atualize a lista de ações
// protegidas aceitas pelo banco (ck_aprovacoes_de_acao_acao); mudar a forma de uma ação é criar outra, nunca editar esta.
public static class CatalogoDeAcoes
{
    public const int TamanhoMaximoDoNome = 63;
    public const string PrefixoDoCoordenacao = "dante_coordenacao.";

    private static readonly Regex FormatoDoNome = new("^[a-z][a-z0-9_]*\\.[a-z][a-z0-9_]*$", RegexOptions.CultureInvariant);

    // Ferramentas atuais do dante_coordenacao (#308–#310): autorização própria (canal da sessão, token, perfil, posse da
    // etapa); entram no catálogo com política Nunca para o gateway registrá-las sem mudar o comportamento (PR 2). Os
    // parâmetros são validados pelos contratos delas, não aqui: com política Nunca, nenhum payload é montado.
    public static readonly DefinicaoDeAcao EstadoDaExecucao = Coordenacao("estado_da_execucao", ClasseDeRisco.Leitura,
        "Estado das delegações da execução.");
    public static readonly DefinicaoDeAcao EntregarResultado = Coordenacao("entregar_resultado", ClasseDeRisco.EscritaInterna,
        "Resultado estruturado da etapa, gravado uma vez no ledger.");
    public static readonly DefinicaoDeAcao ConsultarAgente = Coordenacao("consultar_agente", ClasseDeRisco.EscritaInterna,
        "Delegação consulta.v1 a um agente concedido.");
    public static readonly DefinicaoDeAcao ProporPlano = Coordenacao("propor_plano", ClasseDeRisco.EscritaInterna,
        "Plano do coordenador, validado antes do gate.");
    public static readonly DefinicaoDeAcao EntregarSintese = Coordenacao("entregar_sintese", ClasseDeRisco.EscritaInterna,
        "Síntese validada do coordenador.");
    // Artefatos versionados (#425, AD-109): uma versão de texto da execução, no ledger e no diretório privado do host.
    public static readonly DefinicaoDeAcao EntregarArtefato = Coordenacao("entregar_artefato", ClasseDeRisco.EscritaInterna,
        "Versão de artefato de texto da execução, guardada pelo SHA-256.");

    // Ferramentas de leitura dos conectores externos (#420, AD-124), pelo dante_conectores. Os nomes são dinâmicos (os que a
    // versão concede e o host declara como leitura), então o catálogo tem uma ação só, de leitura e política Nunca, que vale
    // para toda ferramenta do servidor: a concessão de cada uma é conferida pelo gateway contra o escopo da sessão, e o
    // caso de uso confere de novo o catálogo do host a cada chamada. Ferramenta de conector com efeito nunca passa por aqui.
    public const string ServidorDosConectores = "dante_conectores";

    public static readonly DefinicaoDeAcao LerConector = new(ServidorDosConectores + ".ler", ClasseDeRisco.Leitura,
        PoliticaDeAprovacao.Nunca, exigeRepositorio: false,
        "Chamada de uma ferramenta de leitura concedida de um conector externo.", []);

    // Primeiro consumidor do gateway (#311, PR 3): commit do artefato aprovado no gate do Roteiro, pelo D.A.N.T.E., na
    // branch da worktree, sem push. O artefato é o hash do diff aprovado no gate; a identidade do autor é explícita.
    public static readonly DefinicaoDeAcao EntregarArtefatoDoRoteiro = new("dante.entregar_artefato_do_roteiro",
        ClasseDeRisco.EscritaInterna, PoliticaDeAprovacao.Sempre, exigeRepositorio: true,
        "Commit local do artefato aprovado do roteiro na branch da worktree, sem push.",
        [
            new("artefato", TipoDeParametroDaAcao.HashSha256, 64, "Hash do diff aprovado no gate do roteiro."),
            new("autor_email", TipoDeParametroDaAcao.Email, 254, "E-mail do autor do commit."),
            new("autor_nome", TipoDeParametroDaAcao.Texto, 100, "Nome do autor do commit."),
            new("base", TipoDeParametroDaAcao.ShaDeCommit, 64, "Commit base da worktree."),
            new("branch", TipoDeParametroDaAcao.NomeDeBranch, 200, "Branch da worktree."),
            new("mensagem", TipoDeParametroDaAcao.TextoLongo, 2000, "Mensagem do commit.")
        ]);

    // Mutações no provedor de código (#350, Epic #334), todas EfeitoExterno e Sempre: nenhuma tem autorização prévia nesta
    // etapa, e nenhuma é ferramenta de sessão (agente nenhum as chama). Quem executa é o D.A.N.T.E., com credencial do
    // host de escopo mínimo por operação, depois de reconferir no provedor cada fato do payload. Os IDs no provedor
    // prendem o pedido ao objeto exato: renumeração, transferência ou outro repositório mudam o payload.
    public const string PrefixoDoProvedorDeCodigo = "github.";

    // Claim de uma Issue autorizada: status:ready → status:in-progress e um comentário do D.A.N.T.E., sob os gates da
    // política da esteira (AD-80) relidos na hora, com a mesma base, Issue e política do pedido.
    public static readonly DefinicaoDeAcao ReivindicarIssue = new(PrefixoDoProvedorDeCodigo + "reivindicar_issue",
        ClasseDeRisco.EfeitoExterno, PoliticaDeAprovacao.Sempre, exigeRepositorio: true,
        "Claim da Issue autorizada no GitHub: troca de status e comentário do D.A.N.T.E.",
        [
            new("adicionar", TipoDeParametroDaAcao.Texto, 50, "Label de status aplicada."),
            new("base_branch", TipoDeParametroDaAcao.NomeDeBranch, 200, "Branch padrão lida no GitHub."),
            new("base_sha", TipoDeParametroDaAcao.ShaDeCommit, 64, "SHA da branch padrão lido no GitHub."),
            new("comentario", TipoDeParametroDaAcao.TextoLongo, 2000, "Comentário do claim."),
            new("issue", TipoDeParametroDaAcao.Inteiro, 10, "Número da Issue."),
            new("issue_id", TipoDeParametroDaAcao.Inteiro, 19, "ID da Issue no GitHub."),
            new("politica_hash", TipoDeParametroDaAcao.HashSha256, 64, "Hash da política da esteira."),
            new("politica_versao", TipoDeParametroDaAcao.Inteiro, 10, "Versão da política da esteira."),
            new("remover", TipoDeParametroDaAcao.Texto, 50, "Label de status removida."),
            new("repositorio_id", TipoDeParametroDaAcao.Inteiro, 19, "ID do repositório no GitHub.")
        ]);

    // Push, pelo D.A.N.T.E., de um commit local inspecionado para uma branch nova do D.A.N.T.E. no GitHub: sem --force,
    // só criação (ou a mesma branch já no mesmo commit), com a base lida no GitHub e a contenção de caminhos conferida.
    public static readonly DefinicaoDeAcao PublicarBranch = new(PrefixoDoProvedorDeCodigo + "publicar_branch",
        ClasseDeRisco.EfeitoExterno, PoliticaDeAprovacao.Sempre, exigeRepositorio: true,
        "Push de um commit local inspecionado para uma branch nova do D.A.N.T.E. no GitHub, sem --force.",
        [
            new("arquivos", TipoDeParametroDaAcao.Inteiro, 10, "Arquivos alterados entre a base e o commit."),
            new("base", TipoDeParametroDaAcao.ShaDeCommit, 64, "SHA da branch padrão no GitHub, ancestral do commit."),
            new("base_branch", TipoDeParametroDaAcao.NomeDeBranch, 200, "Branch padrão no GitHub."),
            new("branch", TipoDeParametroDaAcao.NomeDeBranch, 200, "Branch local e remota."),
            new("commit", TipoDeParametroDaAcao.ShaDeCommit, 64, "Commit publicado."),
            new("commits", TipoDeParametroDaAcao.Inteiro, 10, "Commits entre a base e o commit."),
            new("issue", TipoDeParametroDaAcao.Inteiro, 10, "Número da Issue do trabalho."),
            new("repositorio_id", TipoDeParametroDaAcao.Inteiro, 19, "ID do repositório no GitHub.")
        ]);

    // Abertura da PR da branch publicada para a branch padrão, vinculada à Issue reivindicada (Closes #n no corpo).
    public static readonly DefinicaoDeAcao AbrirPullRequest = new(PrefixoDoProvedorDeCodigo + "abrir_pull_request",
        ClasseDeRisco.EfeitoExterno, PoliticaDeAprovacao.Sempre, exigeRepositorio: true,
        "Abertura da PR da branch publicada, vinculada à Issue, sem merge.",
        [
            new("base_branch", TipoDeParametroDaAcao.NomeDeBranch, 200, "Branch de destino (a padrão)."),
            new("branch", TipoDeParametroDaAcao.NomeDeBranch, 200, "Branch de origem no mesmo repositório."),
            new("commit", TipoDeParametroDaAcao.ShaDeCommit, 64, "Head esperado da branch de origem."),
            new("corpo", TipoDeParametroDaAcao.TextoLongo, 4000, "Corpo da PR."),
            new("issue", TipoDeParametroDaAcao.Inteiro, 10, "Número da Issue vinculada."),
            new("issue_id", TipoDeParametroDaAcao.Inteiro, 19, "ID da Issue no GitHub."),
            new("repositorio_id", TipoDeParametroDaAcao.Inteiro, 19, "ID do repositório no GitHub."),
            new("titulo", TipoDeParametroDaAcao.Texto, 256, "Título da PR.")
        ]);

    // Comentário de revisão numa PR aberta, preso ao head revisado: head diferente na hora de comentar recusa.
    public static readonly DefinicaoDeAcao ComentarRevisao = new(PrefixoDoProvedorDeCodigo + "comentar_revisao",
        ClasseDeRisco.EfeitoExterno, PoliticaDeAprovacao.Sempre, exigeRepositorio: true,
        "Comentário de revisão numa PR aberta, preso ao head revisado.",
        [
            new("corpo", TipoDeParametroDaAcao.TextoLongo, 8000, "Texto da revisão."),
            new("head", TipoDeParametroDaAcao.ShaDeCommit, 64, "Head da PR que foi revisado."),
            new("pull_request", TipoDeParametroDaAcao.Inteiro, 10, "Número da PR."),
            new("pull_request_id", TipoDeParametroDaAcao.Inteiro, 19, "ID da PR no GitHub."),
            new("repositorio_id", TipoDeParametroDaAcao.Inteiro, 19, "ID do repositório no GitHub.")
        ]);

    // Transição status:in-progress → status:review da Issue (#352), presa à PR que o D.A.N.T.E. abriu para ela nesta
    // execução (número, ID e head lidos no pedido), com um comentário do D.A.N.T.E. É a única via do D.A.N.T.E. para
    // status:review: sem esta aprovação, o status não muda.
    public static readonly DefinicaoDeAcao EncaminharParaRevisao = new(PrefixoDoProvedorDeCodigo + "encaminhar_para_revisao",
        ClasseDeRisco.EfeitoExterno, PoliticaDeAprovacao.Sempre, exigeRepositorio: true,
        "Transição da Issue para status:review, presa à PR aberta pelo D.A.N.T.E., com comentário do D.A.N.T.E.",
        [
            new("adicionar", TipoDeParametroDaAcao.Texto, 50, "Label de status aplicada."),
            new("comentario", TipoDeParametroDaAcao.TextoLongo, 2000, "Comentário do encaminhamento."),
            new("head", TipoDeParametroDaAcao.ShaDeCommit, 64, "Head da PR lido no pedido."),
            new("issue", TipoDeParametroDaAcao.Inteiro, 10, "Número da Issue."),
            new("issue_id", TipoDeParametroDaAcao.Inteiro, 19, "ID da Issue no GitHub."),
            new("pull_request", TipoDeParametroDaAcao.Inteiro, 10, "Número da PR da Issue."),
            new("pull_request_id", TipoDeParametroDaAcao.Inteiro, 19, "ID da PR no GitHub."),
            new("remover", TipoDeParametroDaAcao.Texto, 50, "Label de status removida."),
            new("repositorio_id", TipoDeParametroDaAcao.Inteiro, 19, "ID do repositório no GitHub.")
        ]);

    // Disparo do CI manual da PR do próprio D.A.N.T.E., no head publicado (#473, AD-151). O workflow permitido é o que o host declara;
    // o executor é o adapter de escrita do GitHub (#417, AD-132).
    public static readonly DefinicaoDeAcao DispararCi = new(PrefixoDoProvedorDeCodigo + "disparar_ci",
        ClasseDeRisco.EfeitoExterno, PoliticaDeAprovacao.Sempre, exigeRepositorio: true,
        "Disparo do CI manual no head da PR aberta pelo D.A.N.T.E.",
        [
            new("branch", TipoDeParametroDaAcao.NomeDeBranch, 200, "Branch da PR, no mesmo repositório."),
            new("head", TipoDeParametroDaAcao.ShaDeCommit, 64, "Head esperado da PR."),
            new("pull_request", TipoDeParametroDaAcao.Inteiro, 10, "Número da PR."),
            new("pull_request_id", TipoDeParametroDaAcao.Inteiro, 19, "ID da PR no GitHub."),
            new("repositorio_id", TipoDeParametroDaAcao.Inteiro, 19, "ID do repositório no GitHub."),
            new("workflow", TipoDeParametroDaAcao.ArquivoDeWorkflow, 100, "Arquivo do workflow declarado no host.")
        ]);

    // Avanço direto da branch de uma PR do próprio D.A.N.T.E. (#473, AD-151): do head esperado para um commit que descende dele, sem
    // --force. Reescrever histórico e mesclar na branch padrão continuam fora do catálogo.
    public static readonly DefinicaoDeAcao AtualizarBranch = new(PrefixoDoProvedorDeCodigo + "atualizar_branch",
        ClasseDeRisco.EfeitoExterno, PoliticaDeAprovacao.Sempre, exigeRepositorio: true,
        "Avanço direto da branch da PR aberta pelo D.A.N.T.E., sem --force.",
        [
            new("arquivos", TipoDeParametroDaAcao.Inteiro, 10, "Arquivos alterados entre a base e o commit novo."),
            new("base", TipoDeParametroDaAcao.ShaDeCommit, 64, "SHA da branch padrão no GitHub, ancestral do commit novo."),
            new("base_branch", TipoDeParametroDaAcao.NomeDeBranch, 200, "Branch padrão no GitHub."),
            new("branch", TipoDeParametroDaAcao.NomeDeBranch, 200, "Branch da PR, no mesmo repositório."),
            new("commit", TipoDeParametroDaAcao.ShaDeCommit, 64, "Commit novo, descendente do head esperado."),
            new("commits", TipoDeParametroDaAcao.Inteiro, 10, "Commits entre o head esperado e o novo."),
            new("head", TipoDeParametroDaAcao.ShaDeCommit, 64, "Head esperado da PR."),
            new("issue", TipoDeParametroDaAcao.Inteiro, 10, "Número da Issue do trabalho."),
            new("pull_request", TipoDeParametroDaAcao.Inteiro, 10, "Número da PR."),
            new("pull_request_id", TipoDeParametroDaAcao.Inteiro, 19, "ID da PR no GitHub."),
            new("repositorio_id", TipoDeParametroDaAcao.Inteiro, 19, "ID do repositório no GitHub.")
        ]);

    // Ações da plataforma (#407, AD-113): efeitos fora do provedor de código, todos EfeitoExterno e Sempre, sem repositório alvo. Só
    // contrato: nenhuma tem executor, e a autorização prévia por repositório não aceita nenhuma; esperam a autorização por projeto. O
    // conteúdo livre é inspecionado (AD-145): credencial nunca vai no pedido, só a referência secret://host/NOME, resolvida no host pelo
    // consumidor.

    // Envio de uma mensagem por um canal, a partir de um modelo identificado pelo hash. A chave de idempotência impede o reenvio.
    public static readonly DefinicaoDeAcao EnviarMensagem = new("mensagem.enviar",
        ClasseDeRisco.EfeitoExterno, PoliticaDeAprovacao.Sempre, exigeRepositorio: false,
        "Envio de uma mensagem a um destinatário por um canal, a partir de um modelo.",
        [
            new("canal", TipoDeParametroDaAcao.Texto, 50, "Canal de envio."),
            new("chave_de_idempotencia", TipoDeParametroDaAcao.Texto, 100, "Chave que impede o reenvio da mesma mensagem."),
            new("conteudo", TipoDeParametroDaAcao.TextoLongo, 4000, "Texto da mensagem, já preenchido."),
            new("destinatario", TipoDeParametroDaAcao.Texto, 254, "Destinatário no canal."),
            new("modelo", TipoDeParametroDaAcao.Texto, 100, "Nome do modelo da mensagem."),
            new("modelo_hash", TipoDeParametroDaAcao.HashSha256, 64, "Hash do modelo usado.")
        ], inspecionaConteudo: true);

    // Chamada de uma ferramenta de um conector, presa ao hash do catálogo do conector e aos argumentos canônicos.
    public static readonly DefinicaoDeAcao ExecutarConector = new("conector.executar",
        ClasseDeRisco.EfeitoExterno, PoliticaDeAprovacao.Sempre, exigeRepositorio: false,
        "Chamada de uma ferramenta de um conector externo com argumentos canônicos.",
        [
            new("argumentos", TipoDeParametroDaAcao.Json, 8000, "Argumentos da ferramenta, em JSON canônico."),
            new("catalogo_hash", TipoDeParametroDaAcao.HashSha256, 64, "Hash do catálogo de ferramentas do conector."),
            new("conector", TipoDeParametroDaAcao.Texto, 100, "Nome do conector."),
            new("ferramenta", TipoDeParametroDaAcao.Texto, 100, "Ferramenta chamada no conector.")
        ], inspecionaConteudo: true);

    // Escrita num intervalo de uma planilha, presa ao hash dos valores lidos antes: outro conteúdo no intervalo é outro pedido.
    public static readonly DefinicaoDeAcao EscreverPlanilha = new("planilha.escrever",
        ClasseDeRisco.EfeitoExterno, PoliticaDeAprovacao.Sempre, exigeRepositorio: false,
        "Escrita de valores num intervalo de uma planilha cadastrada.",
        [
            new("alias", TipoDeParametroDaAcao.Texto, 64, "Alias da planilha cadastrada."),
            new("intervalo", TipoDeParametroDaAcao.Texto, 100, "Intervalo escrito."),
            new("valores", TipoDeParametroDaAcao.Json, 8000, "Valores novos, em JSON canônico."),
            new("valores_anteriores_hash", TipoDeParametroDaAcao.HashSha256, 64, "Hash dos valores lidos no intervalo antes do pedido.")
        ], inspecionaConteudo: true);

    public static IReadOnlyList<DefinicaoDeAcao> Todas { get; } =
    [
        EstadoDaExecucao, EntregarResultado, ConsultarAgente, ProporPlano, EntregarSintese, EntregarArtefato,
        EntregarArtefatoDoRoteiro,
        ReivindicarIssue, PublicarBranch, AbrirPullRequest, ComentarRevisao, EncaminharParaRevisao, DispararCi, AtualizarBranch,
        EnviarMensagem, ExecutarConector, EscreverPlanilha, LerConector
    ];

    // As ações de mutação no provedor de código (#350; o encaminhamento para revisão, #352; o disparo do CI manual, #417; o avanço da
    // branch da PR, #416).
    public static IReadOnlyList<DefinicaoDeAcao> DoProvedorDeCodigo { get; } =
        [ReivindicarIssue, PublicarBranch, AbrirPullRequest, ComentarRevisao, EncaminharParaRevisao, DispararCi, AtualizarBranch];

    // Só contrato (#473, AD-151; #407, AD-113): ninguém as executa até a Issue do consumidor tirá-las daqui. As do GitHub já passaram para
    // DoProvedorDeCodigo: o avanço da branch com a #416 (AD-131), e o disparo do CI com a #417 (AD-132). A escrita em planilha saiu com a
    // #430 (AD-130), executada pelas planilhas das execuções automáticas.
    public static IReadOnlyList<DefinicaoDeAcao> SemConsumidor { get; } = [EnviarMensagem, ExecutarConector];

    // As ações da plataforma (#407, AD-113), fora do provedor de código.
    public static IReadOnlyList<DefinicaoDeAcao> DaPlataforma { get; } = [EnviarMensagem, ExecutarConector, EscreverPlanilha];

    // As únicas ações que podem ter pedido de aprovação gravado (a lista do check do banco).
    public static IReadOnlyList<DefinicaoDeAcao> Protegidas { get; } = Todas.Where(a => a.Protegida).ToArray();

    // Nega o desconhecido: nome fora do catálogo é nulo, sem tentativa de correspondência aproximada.
    public static DefinicaoDeAcao? Obter(string? nome)
    {
        foreach (var acao in Todas)
            if (string.Equals(acao.Nome, nome, StringComparison.Ordinal)) return acao;
        return null;
    }

    // A ação de uma ferramenta de sessão: as do dante_conectores são todas a LerConector (nomes dinâmicos); as demais, o
    // nome completo servidor.ferramenta no catálogo.
    public static DefinicaoDeAcao? DaSessao(string? servidor, string? ferramenta) =>
        string.Equals(servidor, ServidorDosConectores, StringComparison.Ordinal) ? LerConector : Obter(servidor + "." + ferramenta);

    internal static bool NomeValido(string nome) => nome.Length <= TamanhoMaximoDoNome && FormatoDoNome.IsMatch(nome);

    private static DefinicaoDeAcao Coordenacao(string ferramenta, ClasseDeRisco risco, string descricao) =>
        new(PrefixoDoCoordenacao + ferramenta, risco, PoliticaDeAprovacao.Nunca, exigeRepositorio: false, descricao, []);
}
