using Dante.Domain.Grupos;

namespace Dante.Domain.Execucoes;

// Um revisor da lista no momento da decisão, na ordem de preferência (#518, AD-173).
// * Recusa: por que ele não pode revisar agora neste host (versão, capacidade ou revisão confinada); nulo quando pode.
// * Leitura: a cota da conta dele lida agora, já com o limite real do provider.
public sealed record CandidatoARevisor(string Papel, string? Recusa, LeituraDeCota Leitura);

// Papel: quem revisa; nulo quando todos os que podem revisar estão sem cota. AguardarAte: o reset mais próximo entre os que foram passados
// por falta de cota (nulo: não informado); sem ninguém, é até quando a revisão espera.
public sealed record DecisaoDoRevisor(string? Papel, DateTimeOffset? AguardarAte, string Motivo)
{
    // Regra, na ordem da lista:
    // 1. revisa o primeiro com cota, desde que todos os anteriores estejam sem ela (ou não possam revisar neste host);
    // 2. leitura indeterminada nunca causa troca: se é a do papel atual da etapa, ele fica e espera; a de outro só não o escolhe. O
    //    preferido com leitura indeterminada não perde a revisão que é dele, e também não a toma de volta da reserva;
    // 3. sem ninguém, espera o reset mais próximo.
    // O preferido é sempre o primeiro a ser olhado: recuperada a cota, a revisão seguinte é dele.
    public static DecisaoDoRevisor Decidir(string papelAtual, IReadOnlyList<CandidatoARevisor> candidatos, DateTimeOffset agora)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(papelAtual);
        ArgumentNullException.ThrowIfNull(candidatos);
        DateTimeOffset? proximo = null;
        var motivos = new List<string>();
        foreach (var candidato in candidatos)
        {
            if (candidato.Recusa is { } recusa)
            {
                // A recusa do papel atual é dita pelo próprio passo, que falha com o motivo; capacidade do host não é cota.
                if (candidato.Papel == papelAtual) return new(papelAtual, null, recusa);
                motivos.Add($"{candidato.Papel}: {recusa}");
                continue;
            }
            switch (candidato.Leitura.Situacao)
            {
                case SituacaoDaCota.Disponivel:
                    motivos.Add($"{candidato.Papel}: {candidato.Leitura.Motivo}");
                    return new(candidato.Papel, proximo, string.Join("; ", motivos));
                case SituacaoDaCota.Indeterminada when candidato.Papel == papelAtual:
                    return new(papelAtual, null, $"{papelAtual}: {candidato.Leitura.Motivo}");
                case SituacaoDaCota.Saturada when candidato.Leitura.LiberaEm is { } libera && libera > agora &&
                    (proximo is null || libera < proximo):
                    proximo = libera;
                    break;
            }
            motivos.Add($"{candidato.Papel}: {candidato.Leitura.Motivo}");
        }
        return new(null, proximo, "nenhum revisor com cota (" + string.Join("; ", motivos) + ")");
    }
}
