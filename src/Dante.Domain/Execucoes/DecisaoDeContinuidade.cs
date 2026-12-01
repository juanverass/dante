using System.Globalization;
using Dante.Domain.Grupos;

namespace Dante.Domain.Execucoes;

// Um implementador da política no momento da decisão, na ordem de preferência.
// * RecusaDeCapacidade: por que ele não pode escrever agora (escrita, capacidade, perfil, sandbox ou autorização do
//   host conferidos para este passo); nulo quando pode.
// * Leitura: a cota lida agora.
// * SaturadoAte: saturação registrada antes (erro real de limite ou leitura no limiar durante o passo); enquanto não
//   vence, vale mais que uma leitura que diga o contrário (cota divergente).
// * SaiuPorCota: deixou de ser o ativo por cota; só volta abaixo do limiar de retorno (histerese).
public sealed record CandidatoDaContinuidade(string Papel, string? RecusaDeCapacidade, LeituraDeCota Leitura,
    DateTimeOffset? SaturadoAte = null, bool SaiuPorCota = false);

public enum TipoDeDecisaoDeContinuidade
{
    // O papel executa o passo (o ativo continua, ou o primeiro elegível começa ou retoma depois de uma pausa).
    Executar,
    // Troca de implementador na fronteira: De sai, Papel assume a partir do checkpoint.
    Transferir,
    // Nenhum implementador elegível por cota: pausa durável até AguardarAte, sem perder o trabalho.
    Aguardar,
    // Trocas esgotadas: a execução bloqueia para decisão humana em vez de alternar sem fim.
    Bloquear,
    // Nenhum implementador pode escrever neste host (capacidade ou autorização): o passo falha, como sem a política.
    SemCandidato
}

public sealed record DecisaoDeContinuidade(TipoDeDecisaoDeContinuidade Tipo, string? Papel, string? De,
    DateTimeOffset? AguardarAte, string Motivo)
{
    // Mesmo com reset distante (semana), reconsulta a cada tanto: reset parcial, janela que muda e cota divergente só
    // aparecem numa leitura nova.
    public static readonly TimeSpan EsperaMaxima = TimeSpan.FromHours(6);
    public static readonly TimeSpan EsperaMinima = TimeSpan.FromMinutes(1);

    // Política determinística, igual para qualquer provider (#344):
    // 1. o ativo continua enquanto for elegível (nunca volta ao preferido só porque ele se recuperou: evita ping-pong);
    // 2. senão, o primeiro elegível na ordem de preferência assume; havendo ativo, é uma troca, contada;
    // 3. trocas esgotadas bloqueiam; sem ninguém elegível por cota, aguarda o reset mais próximo informado (ou a
    //    reconsulta), limitado à espera máxima; sem ninguém capaz de escrever, não há candidato.
    public static DecisaoDeContinuidade Decidir(PoliticaDeContinuidade politica, string? papelAtivo, int trocasRealizadas,
        IReadOnlyList<CandidatoDaContinuidade> candidatos, DateTimeOffset agora)
    {
        ArgumentNullException.ThrowIfNull(politica);
        ArgumentNullException.ThrowIfNull(candidatos);
        CandidatoDaContinuidade? ativo = null;
        foreach (var candidato in candidatos)
            if (candidato.Papel == papelAtivo) ativo = candidato;
        if (ativo is not null && Elegivel(politica, ativo, true, agora))
            return new(TipoDeDecisaoDeContinuidade.Executar, ativo.Papel, null, null,
                $"{ativo.Papel} continua ({ativo.Leitura.Motivo})");
        foreach (var candidato in candidatos)
        {
            if (candidato.Papel == papelAtivo || !Elegivel(politica, candidato, false, agora)) continue;
            if (papelAtivo is null)
                return new(TipoDeDecisaoDeContinuidade.Executar, candidato.Papel, null, null,
                    $"{candidato.Papel} assume ({candidato.Leitura.Motivo})");
            var causa = ativo is null ? $"{papelAtivo} não está mais na política" : Causa(politica, ativo, agora);
            if (trocasRealizadas >= politica.MaximoDeTrocas)
                return new(TipoDeDecisaoDeContinuidade.Bloquear, null, papelAtivo, null,
                    $"{causa}; limite de {politica.MaximoDeTrocas} troca(s) de implementador atingido, nada é alternado " +
                    "sem decisão");
            return new(TipoDeDecisaoDeContinuidade.Transferir, candidato.Papel, papelAtivo, null,
                $"{causa}; {candidato.Papel} assume ({candidato.Leitura.Motivo})");
        }
        DateTimeOffset? proximo = null;
        var capazes = 0;
        var motivos = new List<string>();
        foreach (var candidato in candidatos)
        {
            if (candidato.RecusaDeCapacidade is not null)
            {
                motivos.Add($"{candidato.Papel}: {candidato.RecusaDeCapacidade}");
                continue;
            }
            capazes++;
            motivos.Add($"{candidato.Papel}: {Causa(politica, candidato, agora)}");
            foreach (var instante in new[] { candidato.Leitura.LiberaEm, candidato.SaturadoAte })
                if (instante is { } valor && valor > agora && (proximo is null || valor < proximo)) proximo = valor;
        }
        if (capazes == 0)
            return new(TipoDeDecisaoDeContinuidade.SemCandidato, null, papelAtivo, null,
                "nenhum implementador pode escrever neste host (" + string.Join("; ", motivos) + ")");
        var ate = proximo ?? agora.AddMinutes(politica.ReconsultaEmMinutos);
        if (ate - agora > EsperaMaxima) ate = agora + EsperaMaxima;
        if (ate - agora < EsperaMinima) ate = agora + EsperaMinima;
        return new(TipoDeDecisaoDeContinuidade.Aguardar, null, papelAtivo, ate,
            "nenhum implementador elegível por cota (" + string.Join("; ", motivos) + ")");
    }

    // Elegível para escrever agora: capaz, sem saturação registrada vigente, leitura disponível e, para quem saiu por
    // cota e não é o ativo, abaixo do limiar de retorno.
    private static bool Elegivel(PoliticaDeContinuidade politica, CandidatoDaContinuidade candidato, bool ativo,
        DateTimeOffset agora)
    {
        if (candidato.RecusaDeCapacidade is not null) return false;
        if (candidato.SaturadoAte is { } ate && ate > agora) return false;
        if (candidato.Leitura.Situacao != SituacaoDaCota.Disponivel) return false;
        if (!ativo && candidato.SaiuPorCota && candidato.Leitura.MaiorPercentual > politica.LimiarDeRetorno) return false;
        return true;
    }

    private static string Causa(PoliticaDeContinuidade politica, CandidatoDaContinuidade candidato, DateTimeOffset agora)
    {
        if (candidato.RecusaDeCapacidade is not null) return candidato.RecusaDeCapacidade;
        if (candidato.SaturadoAte is { } ate && ate > agora)
            return $"{candidato.Papel} saturado até {ate.UtcDateTime.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)} UTC";
        if (candidato.Leitura.Situacao == SituacaoDaCota.Disponivel && candidato.SaiuPorCota)
            return $"{candidato.Papel} ainda acima do retorno de {politica.LimiarDeRetorno}% ({candidato.Leitura.Motivo})";
        return $"{candidato.Papel} {(candidato.Leitura.Situacao == SituacaoDaCota.Saturada ? "no limiar" : "sem leitura confiável")}" +
            $" ({candidato.Leitura.Motivo})";
    }
}
