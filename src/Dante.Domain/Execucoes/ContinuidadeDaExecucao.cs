using System.Globalization;
using Dante.Domain.Comum;
using Dante.Domain.Grupos;

namespace Dante.Domain.Execucoes;

public enum EstadoDaContinuidade
{
    // Há um implementador ativo (ou nenhum passo de escrita começou ainda).
    Ativa,
    // Ninguém elegível por cota: o trabalho do passo volta à fila para AguardandoAte, sem contar tentativa.
    AguardandoCota,
    // Trocas esgotadas: a execução fica Bloqueada com o motivo.
    Bloqueada
}

// Estado durável da continuidade por cota de um Roteiro (#344), um por execução com a política. Guarda quem é o
// implementador ativo, a troca pendente (o agente ativo chegou ao limiar durante um passo e sai na próxima fronteira),
// as saturações registradas por papel (até quando valem), quem saiu por cota (histerese), as trocas feitas e a pausa.
// Só muda sob a posse do trabalho do passo (fila da AD-67), na mesma transação que cria o passo seguinte ou devolve o
// trabalho, então dois implementadores nunca escrevem ao mesmo tempo e um reinício encontra o estado gravado.
public sealed class ContinuidadeDaExecucao : EntidadeBase
{
    public const int TamanhoMaximoDoMotivo = 1000;
    private const char Separador = '=';

    private readonly List<string> saturacoes = [];
    private readonly List<string> sairamPorCota = [];

    private ContinuidadeDaExecucao()
    {
    }

    public ContinuidadeDaExecucao(Execucao execucao, DateTimeOffset agora)
    {
        ArgumentNullException.ThrowIfNull(execucao);
        if (execucao.Tipo != TipoDeExecucao.Roteiro)
            throw new InvalidOperationException("A continuidade por cota é de um Roteiro.");
        IdExecucao = execucao.Id;
        Estado = EstadoDaContinuidade.Ativa;
        AtualizadaEm = agora;
    }

    public Guid IdExecucao { get; private set; }
    public string? PapelAtivo { get; private set; }
    public EstadoDaContinuidade Estado { get; private set; }
    public bool TrocaPendente { get; private set; }
    public int Trocas { get; private set; }
    public DateTimeOffset? AguardandoAte { get; private set; }
    public string? Motivo { get; private set; }
    public DateTimeOffset AtualizadaEm { get; private set; }
    // "papel=instante ISO 8601": saturação registrada e até quando vale.
    public IReadOnlyList<string> Saturacoes => saturacoes.AsReadOnly();
    public IReadOnlyList<string> SairamPorCota => sairamPorCota.AsReadOnly();

    public DateTimeOffset? SaturadoAte(string papel)
    {
        foreach (var item in saturacoes)
            if (item.StartsWith(papel + Separador, StringComparison.Ordinal))
                return DateTimeOffset.Parse(item[(papel.Length + 1)..], CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);
        return null;
    }

    public bool SaiuPorCota(string papel) => sairamPorCota.Contains(papel);

    // O ativo chegou ao limiar (leitura durante o passo): a troca fica para a próxima fronteira segura; o turno segue.
    public bool MarcarTrocaPendente(string papel, DateTimeOffset ate, string motivo, DateTimeOffset agora)
    {
        if (Estado != EstadoDaContinuidade.Ativa || papel != PapelAtivo)
            throw new InvalidOperationException("Só o implementador ativo tem troca pendente.");
        RegistrarSaturacao(papel, ate);
        var nova = !TrocaPendente;
        TrocaPendente = true;
        Motivo = Texto(motivo);
        AtualizadaEm = agora;
        return nova;
    }

    // Erro real de limite do provider ou leitura no limiar: o papel não recebe escrita até o instante informado.
    public void RegistrarSaturacao(string papel, DateTimeOffset ate)
    {
        if (!ConfiguracaoDoGrupo.PapelValido(papel)) throw new ArgumentException("Papel inválido.", nameof(papel));
        // Laço explícito: o Domain evita lambdas com captura.
        for (var i = saturacoes.Count - 1; i >= 0; i--)
            if (saturacoes[i].StartsWith(papel + Separador, StringComparison.Ordinal)) saturacoes.RemoveAt(i);
        saturacoes.Add(papel + Separador + ate.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture));
        saturacoes.Sort(StringComparer.Ordinal);
    }

    // Aplica a decisão da fronteira. Executar e Transferir deixam a continuidade ativa com o papel escolhido; a troca
    // conta e quem sai entra em "saiu por cota". Aguardar pausa até o instante; Bloquear encerra a alternância.
    public void Aplicar(DecisaoDeContinuidade decisao, DateTimeOffset agora)
    {
        ArgumentNullException.ThrowIfNull(decisao);
        if (Estado == EstadoDaContinuidade.Bloqueada) throw new InvalidOperationException("Continuidade bloqueada.");
        switch (decisao.Tipo)
        {
            case TipoDeDecisaoDeContinuidade.Executar:
                PapelAtivo = decisao.Papel ?? throw new ArgumentException("Decisão sem papel.", nameof(decisao));
                sairamPorCota.Remove(PapelAtivo);
                Estado = EstadoDaContinuidade.Ativa;
                AguardandoAte = null;
                TrocaPendente = false;
                break;
            case TipoDeDecisaoDeContinuidade.Transferir:
                // Sem ativo gravado (o primeiro passo parou por limite antes de qualquer fronteira), parte de De.
                if ((PapelAtivo is not null && decisao.De != PapelAtivo) || decisao.De is null || decisao.Papel is null ||
                    decisao.Papel == decisao.De)
                    throw new InvalidOperationException("A troca parte do implementador ativo para outro.");
                if (!sairamPorCota.Contains(decisao.De!)) sairamPorCota.Add(decisao.De!);
                sairamPorCota.Remove(decisao.Papel);
                sairamPorCota.Sort(StringComparer.Ordinal);
                PapelAtivo = decisao.Papel;
                Trocas++;
                Estado = EstadoDaContinuidade.Ativa;
                AguardandoAte = null;
                TrocaPendente = false;
                break;
            case TipoDeDecisaoDeContinuidade.Aguardar:
                AguardandoAte = decisao.AguardarAte ?? throw new ArgumentException("Pausa sem instante.", nameof(decisao));
                if (PapelAtivo is not null && !sairamPorCota.Contains(PapelAtivo))
                {
                    sairamPorCota.Add(PapelAtivo);
                    sairamPorCota.Sort(StringComparer.Ordinal);
                }
                Estado = EstadoDaContinuidade.AguardandoCota;
                TrocaPendente = false;
                break;
            case TipoDeDecisaoDeContinuidade.Bloquear:
                Estado = EstadoDaContinuidade.Bloqueada;
                AguardandoAte = null;
                break;
            default:
                throw new InvalidOperationException("Sem candidato não altera a continuidade.");
        }
        Motivo = Texto(decisao.Motivo);
        AtualizadaEm = agora;
    }

    private static string Texto(string motivo)
    {
        var texto = (motivo ?? "").ReplaceLineEndings(" ").Trim();
        return texto.Length <= TamanhoMaximoDoMotivo ? texto : texto[..TamanhoMaximoDoMotivo];
    }
}
