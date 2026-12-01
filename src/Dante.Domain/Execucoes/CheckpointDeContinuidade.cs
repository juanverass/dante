using Dante.Domain.Comum;
using Dante.Domain.Grupos;

namespace Dante.Domain.Execucoes;

public enum MotivoDoCheckpoint
{
    // O implementador ativo chegou ao limiar (leitura antes do passo ou durante ele) e saiu na fronteira.
    CotaNoLimiar,
    // O provider devolveu erro real de limite durante o passo: troca sem esperar nova leitura.
    ErroDeLimite,
    // Ninguém elegível: pausa durável até o reset ou a reconsulta.
    AguardandoCota,
    // Capacidade recuperada depois de uma pausa: o passo retoma.
    Retomada,
    // Trocas esgotadas: a execução bloqueia.
    LimiteDeTrocas
}

// Checkpoint de handoff da continuidade por cota (#344), imutável (trigger). Gravado sob posse na mesma transação da
// troca, da pausa ou da retomada, e entregue ao próximo implementador como resumo sanitizado: etapa e rodada, papéis de
// origem e destino, repositório, branch e SHA base da worktree, hash e lista das alterações ainda não commitadas
// (relativas à worktree, sem conteúdo), leituras de cota resumidas e a próxima ação. Nunca guarda transcript, saída do
// agente, credencial nem o diretório da worktree (a reserva é referenciada pelo id).
public sealed class CheckpointDeContinuidade : EntidadeBase
{
    public const int TamanhoDoHash = 64;
    public const int MaximoDeArquivos = 200;
    public const int TamanhoMaximoDoArquivo = 300;
    public const int TamanhoMaximoDoTexto = 1000;

    private CheckpointDeContinuidade()
    {
    }

    // etapa: onde o trabalho parou; continuacao: a etapa que retoma (a mesma, numa pausa antes de iniciar, ou a nova).
    public CheckpointDeContinuidade(Execucao execucao, EtapaDaExecucao etapa, EtapaDaExecucao? continuacao, int numero,
        MotivoDoCheckpoint motivo, string? papelDeOrigem, string? papelDeDestino, Guid? idReservaDeWorktree, string? alias, string? branch,
        string? shaBase, string? hashDasAlteracoes, IReadOnlyList<string> arquivosAlterados, string leituras,
        string proximaAcao, DateTimeOffset criadoEm)
    {
        ArgumentNullException.ThrowIfNull(execucao);
        ArgumentNullException.ThrowIfNull(etapa);
        ArgumentNullException.ThrowIfNull(arquivosAlterados);
        if (execucao.Tipo != TipoDeExecucao.Roteiro || etapa.IdExecucao != execucao.Id || etapa.Passo is not { } passo ||
            etapa.Rodada is not { } rodada || !new PassoDoRoteiro(passo).Escreve)
            throw new InvalidOperationException("Checkpoint de continuidade só num passo de escrita do próprio Roteiro.");
        if (continuacao is not null && (continuacao.IdExecucao != execucao.Id || continuacao.Passo != passo ||
                                        continuacao.Rodada != rodada))
            throw new InvalidOperationException("A continuação é o mesmo passo e rodada da etapa interrompida.");
        if (numero < 1) throw new ArgumentOutOfRangeException(nameof(numero), "Número do checkpoint deve ser positivo.");
        if (!Enum.IsDefined(motivo)) throw new ArgumentOutOfRangeException(nameof(motivo), "Motivo inválido.");
        if (hashDasAlteracoes is not null && hashDasAlteracoes.Length != TamanhoDoHash)
            throw new ArgumentException("Hash das alterações inválido.", nameof(hashDasAlteracoes));
        IdExecucao = execucao.Id;
        IdEtapa = etapa.Id;
        IdEtapaDeContinuacao = continuacao?.Id;
        Numero = numero;
        Motivo = motivo;
        Passo = passo;
        Rodada = rodada;
        PapelDeOrigem = papelDeOrigem;
        PapelDeDestino = papelDeDestino;
        IdReservaDeWorktree = idReservaDeWorktree;
        Alias = alias;
        Branch = branch;
        ShaBase = shaBase;
        HashDasAlteracoes = hashDasAlteracoes;
        var lista = new List<string>();
        foreach (var arquivo in arquivosAlterados)
        {
            if (lista.Count == MaximoDeArquivos) break;
            var nome = (arquivo ?? "").ReplaceLineEndings(" ").Trim();
            if (nome.Length == 0) continue;
            lista.Add(nome.Length <= TamanhoMaximoDoArquivo ? nome : nome[..TamanhoMaximoDoArquivo]);
        }
        ArquivosAlterados = lista.AsReadOnly();
        ArquivosOmitidos = Math.Max(0, arquivosAlterados.Count - lista.Count);
        Leituras = Texto(leituras);
        ProximaAcao = Texto(proximaAcao);
        CriadoEm = criadoEm;
    }

    public Guid IdExecucao { get; private set; }
    public Guid IdEtapa { get; private set; }
    public Guid? IdEtapaDeContinuacao { get; private set; }
    public int Numero { get; private set; }
    public MotivoDoCheckpoint Motivo { get; private set; }
    public TipoDePassoDoRoteiro Passo { get; private set; }
    public int Rodada { get; private set; }
    public string? PapelDeOrigem { get; private set; }
    public string? PapelDeDestino { get; private set; }
    public Guid? IdReservaDeWorktree { get; private set; }
    public string? Alias { get; private set; }
    public string? Branch { get; private set; }
    public string? ShaBase { get; private set; }
    public string? HashDasAlteracoes { get; private set; }
    public IReadOnlyList<string> ArquivosAlterados { get; private set; } = [];
    public int ArquivosOmitidos { get; private set; }
    public string Leituras { get; private set; } = "";
    public string ProximaAcao { get; private set; } = "";
    public DateTimeOffset CriadoEm { get; private set; }

    private static string Texto(string valor)
    {
        var texto = (valor ?? "").Trim();
        return texto.Length <= TamanhoMaximoDoTexto ? texto : texto[..TamanhoMaximoDoTexto];
    }
}
