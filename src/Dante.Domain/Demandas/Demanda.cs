using System.Text.RegularExpressions;
using Dante.Domain.Comum;
using Dante.Domain.Execucoes;

namespace Dante.Domain.Demandas;

// Pedido persistente de trabalho dentro de um projeto operacional (AD-103), independente de Issue do GitHub. A Execucao
// continua sendo a tentativa e aponta para a demanda; a demanda não executa nada sozinha. O número vem de sequência do
// banco (código D…). O objetivo segue o tratamento do RoteiroDaExecucao: o que fica é o texto que pode ser guardado e o
// SHA-256 do original com a demanda como sal. Credencial no objetivo é recusada antes (Application), então hoje o texto
// guardado é o próprio original. O dono é o do projeto, repetido aqui para filtrar e para o banco conferir dependências.
// Conteúdo só muda em Rascunho; toda mudança de estado passa por um método que recusa a origem inválida.
public sealed class Demanda : EntidadeBase
{
    public const int TamanhoMaximoDoTitulo = 200;
    public const int TamanhoMaximoDoObjetivo = RoteiroDaExecucao.TamanhoMaximoDoObjetivo;
    public const int TamanhoMaximoDoCriterio = 500;
    public const int MaximoDeCriterios = 30;
    public const int TamanhoMaximoDaChaveDeDeduplicacao = 128;
    public const int TamanhoMaximoDaReferencia = 200;
    public const int TamanhoMaximoDoMotivo = 1000;

    private static readonly Regex FormatoDaChaveDeDeduplicacao =
        new("^[A-Za-z0-9._:/#-]{1,128}$", RegexOptions.CultureInvariant);

    private static readonly IReadOnlyDictionary<EstadoDaDemanda, EstadoDaDemanda[]> Transicoes =
        new Dictionary<EstadoDaDemanda, EstadoDaDemanda[]>
        {
            [EstadoDaDemanda.Rascunho] = [EstadoDaDemanda.Pronta, EstadoDaDemanda.Cancelada],
            [EstadoDaDemanda.Pronta] = [EstadoDaDemanda.Rascunho, EstadoDaDemanda.EmExecucao, EstadoDaDemanda.Cancelada],
            [EstadoDaDemanda.EmExecucao] =
            [
                EstadoDaDemanda.AguardandoPessoa, EstadoDaDemanda.Pronta, EstadoDaDemanda.Concluida, EstadoDaDemanda.Cancelada
            ],
            [EstadoDaDemanda.AguardandoPessoa] = [EstadoDaDemanda.EmExecucao, EstadoDaDemanda.Cancelada],
            [EstadoDaDemanda.Concluida] = [],
            [EstadoDaDemanda.Cancelada] = []
        };

    private Demanda()
    {
    }

    // pronta: nasce em Pronta em vez de Rascunho, com as mesmas exigências de MarcarPronta.
    public Demanda(long numero, ProjetoOperacional projeto, string titulo, string objetivo,
        IEnumerable<string>? criteriosDeAceite, TipoDeDestinatario tipoDeDestinatario, string destinatario,
        PrioridadeDaDemanda prioridade, DateTimeOffset? prazo, OrigemDaDemanda origem, string? referenciaDaOrigem,
        string chaveDeDeduplicacao, bool pronta, DateTimeOffset criadaEm)
    {
        ArgumentNullException.ThrowIfNull(projeto);
        if (numero < 1) throw new ArgumentOutOfRangeException(nameof(numero), "Número da demanda deve ser positivo.");
        if (!projeto.AceitaDemandas) throw new InvalidOperationException($"O projeto {projeto.Chave} está arquivado.");
        if (!Enum.IsDefined(origem)) throw new ArgumentException("Origem da demanda inválida.", nameof(origem));
        if (chaveDeDeduplicacao is null || !FormatoDaChaveDeDeduplicacao.IsMatch(chaveDeDeduplicacao))
            throw new ArgumentException(
                "Chave de deduplicação inválida: até 128 caracteres entre letras, números e . _ : / # -.",
                nameof(chaveDeDeduplicacao));
        Numero = numero;
        IdProjeto = projeto.Id;
        CanalDoDono = projeto.CanalDoDono;
        IdDoDono = projeto.IdDoDono;
        Origem = origem;
        ReferenciaDaOrigem = TextoOpcional(referenciaDaOrigem, TamanhoMaximoDaReferencia, "Referência da origem",
            nameof(referenciaDaOrigem));
        ChaveDeDeduplicacao = chaveDeDeduplicacao;
        // Todo instante fica em UTC: timestamp with time zone só aceita deslocamento zero, e a releitura volta igual.
        criadaEm = criadaEm.ToUniversalTime();
        CriadaEm = criadaEm;
        DefinirConteudo(projeto, titulo, objetivo, criteriosDeAceite, tipoDeDestinatario, destinatario, prioridade, prazo,
            criadaEm);
        if (pronta) MarcarPronta(criadaEm);
    }

    public long Numero { get; private set; }
    public Guid IdProjeto { get; private set; }
    public string CanalDoDono { get; private set; } = "";
    public long IdDoDono { get; private set; }
    public string Titulo { get; private set; } = "";
    public string Objetivo { get; private set; } = "";
    public string HashDoObjetivoOriginal { get; private set; } = "";
    public string[] CriteriosDeAceite { get; private set; } = [];
    public TipoDeDestinatario TipoDeDestinatario { get; private set; }
    public string Destinatario { get; private set; } = "";
    public PrioridadeDaDemanda Prioridade { get; private set; }
    public DateTimeOffset? Prazo { get; private set; }
    public OrigemDaDemanda Origem { get; private set; }
    public string? ReferenciaDaOrigem { get; private set; }
    public string ChaveDeDeduplicacao { get; private set; } = "";
    public EstadoDaDemanda Estado { get; private set; } = EstadoDaDemanda.Rascunho;
    public string? Motivo { get; private set; }
    public DateTimeOffset CriadaEm { get; private set; }
    public DateTimeOffset AtualizadaEm { get; private set; }

    public string Codigo => FormatarCodigo(Numero);
    public bool Terminal => Transicoes[Estado].Length == 0;

    public static string FormatarCodigo(long numero) => $"D{numero}";

    public static bool PodeTransitar(EstadoDaDemanda de, EstadoDaDemanda para) => Transicoes[de].Contains(para);

    // Aceita D123, d123 ou 123.
    public static bool TentarInterpretarCodigo(string? codigo, out long numero)
    {
        numero = 0;
        var texto = codigo?.Trim() ?? "";
        if (texto.StartsWith('D') || texto.StartsWith('d')) texto = texto[1..];
        return texto.Length is > 0 and <= 18 && texto.All(char.IsAsciiDigit) && long.TryParse(texto, out numero) && numero > 0;
    }

    public bool MesmoDono(string canal, long id) => CanalDoDono == canal && IdDoDono == id;

    // Rascunho → Pronta: precisa de ao menos um critério de aceite e de projeto ativo.
    public void MarcarPronta(DateTimeOffset quando, ProjetoOperacional? projeto = null)
    {
        if (projeto is not null) ConferirProjeto(projeto);
        if (CriteriosDeAceite.Length == 0)
            throw new InvalidOperationException("A demanda precisa de ao menos um critério de aceite para ficar pronta.");
        Transitar(EstadoDaDemanda.Rascunho, EstadoDaDemanda.Pronta, quando);
    }

    public void VoltarParaRascunho(DateTimeOffset quando) =>
        Transitar(EstadoDaDemanda.Pronta, EstadoDaDemanda.Rascunho, quando);

    // Pronta → EmExecucao: só com todas as dependências concluídas. Quem chama entrega as demandas de que esta depende.
    public void Iniciar(IReadOnlyCollection<Demanda> dependencias, DateTimeOffset quando)
    {
        ArgumentNullException.ThrowIfNull(dependencias);
        if (dependencias.FirstOrDefault(dependencia => dependencia.Estado != EstadoDaDemanda.Concluida) is { } pendente)
            throw new InvalidOperationException($"A demanda depende de {pendente.Codigo}, ainda não concluída.");
        Transitar(EstadoDaDemanda.Pronta, EstadoDaDemanda.EmExecucao, quando);
    }

    public void AguardarPessoa(string motivo, DateTimeOffset quando)
    {
        var texto = ProjetoOperacional.TextoObrigatorio(motivo, TamanhoMaximoDoMotivo, "Motivo", nameof(motivo));
        Transitar(EstadoDaDemanda.EmExecucao, EstadoDaDemanda.AguardandoPessoa, quando);
        Motivo = texto;
    }

    public void Retomar(DateTimeOffset quando)
    {
        Transitar(EstadoDaDemanda.AguardandoPessoa, EstadoDaDemanda.EmExecucao, quando);
        Motivo = null;
    }

    // A tentativa acabou sem concluir: a demanda volta à fila.
    public void Devolver(string? motivo, DateTimeOffset quando)
    {
        var texto = TextoOpcional(motivo, TamanhoMaximoDoMotivo, "Motivo", nameof(motivo));
        Transitar(EstadoDaDemanda.EmExecucao, EstadoDaDemanda.Pronta, quando);
        Motivo = texto;
    }

    public void Concluir(DateTimeOffset quando)
    {
        Transitar(EstadoDaDemanda.EmExecucao, EstadoDaDemanda.Concluida, quando);
        Motivo = null;
    }

    public void Cancelar(string? motivo, DateTimeOffset quando)
    {
        var texto = MotivoDoCancelamento(motivo);
        ConferirCancelavel();
        Estado = EstadoDaDemanda.Cancelada;
        Motivo = texto;
        AtualizadaEm = quando.ToUniversalTime();
    }

    // O motivo que Cancelar gravaria, conferido sem mudar nada: quem tem efeitos antes do cancelamento (a tentativa em
    // execução, #406) recusa a entrada inválida antes deles.
    public static string? MotivoDoCancelamento(string? motivo) =>
        TextoOpcional(motivo, TamanhoMaximoDoMotivo, "Motivo", nameof(motivo));

    public void ConferirCancelavel()
    {
        if (!PodeTransitar(Estado, EstadoDaDemanda.Cancelada))
            throw new TransicaoInvalidaException("demanda", Estado.ToString(), nameof(EstadoDaDemanda.Cancelada));
    }

    private void DefinirConteudo(ProjetoOperacional projeto, string titulo, string objetivo,
        IEnumerable<string>? criteriosDeAceite, TipoDeDestinatario tipoDeDestinatario, string destinatario,
        PrioridadeDaDemanda prioridade, DateTimeOffset? prazo, DateTimeOffset quando)
    {
        ConferirProjeto(projeto);
        if (Estado != EstadoDaDemanda.Rascunho)
            throw new InvalidOperationException("O conteúdo da demanda só muda em rascunho.");
        if (!Enum.IsDefined(tipoDeDestinatario))
            throw new ArgumentException("Tipo de destinatário inválido.", nameof(tipoDeDestinatario));
        if (!Enum.IsDefined(prioridade)) throw new ArgumentException("Prioridade inválida.", nameof(prioridade));
        var nomeDoDestinatario = destinatario?.Trim().ToLowerInvariant();
        if (!projeto.Participa(tipoDeDestinatario, nomeDoDestinatario))
            throw new ArgumentException(tipoDeDestinatario == TipoDeDestinatario.Agente
                ? $"O agente {nomeDoDestinatario} não participa do projeto {projeto.Chave}."
                : $"O grupo {nomeDoDestinatario} não participa do projeto {projeto.Chave}.", nameof(destinatario));
        prazo = prazo?.ToUniversalTime();
        if (prazo is { } limite && limite <= CriadaEm)
            throw new ArgumentException("O prazo precisa ser posterior à criação da demanda.", nameof(prazo));
        var criterios = (criteriosDeAceite ?? []).Select(criterio => ProjetoOperacional.TextoObrigatorio(criterio,
            TamanhoMaximoDoCriterio, "Critério de aceite", nameof(criteriosDeAceite))).ToArray();
        if (criterios.Length > MaximoDeCriterios)
            throw new ArgumentException($"No máximo {MaximoDeCriterios} critérios de aceite.", nameof(criteriosDeAceite));
        var texto = ProjetoOperacional.TextoObrigatorio(objetivo, TamanhoMaximoDoObjetivo, "Objetivo", nameof(objetivo));
        Titulo = ProjetoOperacional.TextoObrigatorio(titulo, TamanhoMaximoDoTitulo, "Título", nameof(titulo));
        Objetivo = texto;
        HashDoObjetivoOriginal = RoteiroDaExecucao.HashDoObjetivo(Id, texto);
        CriteriosDeAceite = criterios;
        TipoDeDestinatario = tipoDeDestinatario;
        Destinatario = nomeDoDestinatario!;
        Prioridade = prioridade;
        Prazo = prazo;
        AtualizadaEm = quando.ToUniversalTime();
    }

    private void ConferirProjeto(ProjetoOperacional projeto)
    {
        if (projeto.Id != IdProjeto) throw new InvalidOperationException("O projeto não é o da demanda.");
        if (!projeto.AceitaDemandas) throw new InvalidOperationException($"O projeto {projeto.Chave} está arquivado.");
    }

    private void Transitar(EstadoDaDemanda de, EstadoDaDemanda para, DateTimeOffset quando)
    {
        if (Estado != de || !PodeTransitar(de, para))
            throw new TransicaoInvalidaException("demanda", Estado.ToString(), para.ToString());
        Estado = para;
        AtualizadaEm = quando.ToUniversalTime();
    }

    private static string? TextoOpcional(string? valor, int tamanhoMaximo, string campo, string parametro) =>
        string.IsNullOrWhiteSpace(valor) ? null : ProjetoOperacional.TextoObrigatorio(valor, tamanhoMaximo, campo, parametro);
}
