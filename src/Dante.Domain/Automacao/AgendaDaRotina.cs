namespace Dante.Domain.Automacao;

// Cálculo puro das ocorrências de uma versão de rotina (AD-118): sem relógio, sem banco e sem estado. Quem dispara
// (#427) informa a referência e o instante atual.
//
// Horário local na mudança de fuso segue a RFC 5545 (iCalendar, 3.3.5):
// * inexistente (o relógio pula para a frente): é lido com o deslocamento de antes do salto; 02:30 num salto de
//   02:00 para 03:00 vira 03:30 do novo horário;
// * repetido (o relógio volta): vale só a primeira vez, no deslocamento de antes da volta.
// Duas ocorrências no mesmo instante são uma só. Uma ocorrência a menos de 5 minutos reais da anterior (o salto
// encurta o tempo entre horários que, no relógio, distam 5 minutos ou mais) é descartada: nenhuma rotina roda mais
// frequente que 5 minutos. O fim da validade é exclusivo: nada acontece nele nem depois.
public static class AgendaDaRotina
{
    // Atraso aceito como pontual: o ciclo de quem dispara não é instantâneo.
    public static readonly TimeSpan ToleranciaDeAtraso = TimeSpan.FromMinutes(1);

    private static readonly TimeSpan MinimoEntreOcorrencias =
        TimeSpan.FromMinutes(GatilhoDaRotina.MinimoEntreOcorrenciasEmMinutos);

    // Dias examinados: um antes (horários deslocados e vizinhos da referência) e uma semana inteira com folga.
    private const int DiasAntes = 2;
    private const int DiasDepois = 9;
    // Janela: um dia habilitado pode ficar sem janela na mudança de fuso; com um só dia por semana, a próxima abertura
    // fica duas semanas adiante no pior caso.
    private const int DiasDaJanela = 16;
    // O maior salto conhecido (Samoa, 2011) pulou um dia inteiro.
    private const int MinutosMaximosDeSalto = 2 * 24 * 60;

    // Agenda: a primeira ocorrência estritamente depois da referência. Contínuo: a referência é o fim da execução
    // anterior; a ocorrência é a referência mais o intervalo, ou o início seguinte da janela se cair fora dela. Nula
    // quando a validade termina antes.
    public static DateTimeOffset? Proxima(ConfiguracaoDaRotina configuracao, DateTimeOffset referencia)
    {
        ArgumentNullException.ThrowIfNull(configuracao);
        var gatilho = configuracao.Gatilho;
        var proxima = gatilho.Tipo == TipoDeGatilho.Agenda
            ? ProximaNaAgenda(gatilho, referencia)
            : ProximaNaJanela(gatilho, referencia.AddMinutes(gatilho.IntervaloEmMinutos!.Value));
        return DentroDaValidade(configuracao, proxima) ? proxima : null;
    }

    // O que fazer quando chega (ou passou) a ocorrência prevista. Atraso até a tolerância é pontual. Além dela:
    // Pular descarta o que se perdeu e calcula a próxima a partir de agora; ExecutarUmaVez dispara uma única vez agora.
    // No contínuo, só se dispara com agora dentro da janela, mesmo dentro da tolerância: fora dela (inclusive no fim,
    // que é exclusivo), espera o próximo início.
    public static DecisaoDaOcorrencia Decidir(ConfiguracaoDaRotina configuracao, DateTimeOffset prevista, DateTimeOffset agora)
    {
        ArgumentNullException.ThrowIfNull(configuracao);
        var gatilho = configuracao.Gatilho;
        if (!DentroDaValidade(configuracao, agora)) return new DecisaoDaOcorrencia(false, null, Encerrada: true);
        if (agora < prevista) return new DecisaoDaOcorrencia(false, prevista);
        var continuo = gatilho.Tipo == TipoDeGatilho.Continuo;
        if (agora - prevista <= ToleranciaDeAtraso || configuracao.PoliticaDeAtraso == PoliticaDeAtraso.ExecutarUmaVez)
        {
            if (!continuo) return Seguinte(configuracao, disparar: true, Proxima(configuracao, agora));
            var naJanela = ProximaNaJanela(gatilho, agora);
            return naJanela == agora
                ? new DecisaoDaOcorrencia(true, null)
                : Seguinte(configuracao, disparar: false, naJanela);
        }
        // Pular: no contínuo, como se a anterior tivesse terminado agora.
        return Seguinte(configuracao, disparar: false, Proxima(configuracao, agora));
    }

    // Converte data e hora locais do fuso num instante, pela RFC 5545 (ver o topo).
    public static DateTimeOffset Instante(TimeZoneInfo zona, DateOnly dia, TimeOnly horario)
    {
        ArgumentNullException.ThrowIfNull(zona);
        var local = dia.ToDateTime(horario, DateTimeKind.Unspecified);
        if (zona.IsAmbiguousTime(local))
        {
            var maior = TimeSpan.MinValue;
            foreach (var deslocamento in zona.GetAmbiguousTimeOffsets(local))
                if (deslocamento > maior) maior = deslocamento;
            return new DateTimeOffset(local, maior);
        }
        if (!zona.IsInvalidTime(local)) return new DateTimeOffset(local, zona.GetUtcOffset(local));
        // O último minuto válido antes do salto dá o deslocamento de antes.
        for (var minutos = 1; minutos <= MinutosMaximosDeSalto; minutos++)
        {
            var antes = local.AddMinutes(-minutos);
            if (!zona.IsInvalidTime(antes) && !zona.IsAmbiguousTime(antes))
                return new DateTimeOffset(local, zona.GetUtcOffset(antes));
        }
        throw new InvalidOperationException("Mudança de fuso sem horário válido anterior.");
    }

    private static DecisaoDaOcorrencia Seguinte(ConfiguracaoDaRotina configuracao, bool disparar, DateTimeOffset? proxima) =>
        proxima is { } instante && DentroDaValidade(configuracao, instante)
            ? new DecisaoDaOcorrencia(disparar, instante)
            : new DecisaoDaOcorrencia(disparar, null, Encerrada: true);

    private static bool DentroDaValidade(ConfiguracaoDaRotina configuracao, DateTimeOffset? instante) =>
        instante is { } valor && (configuracao.Limites.ValidaAte is not { } fim || valor < fim);

    private static DateOnly DiaLocal(TimeZoneInfo zona, DateTimeOffset instante) =>
        DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(instante, zona).DateTime);

    private static DateTimeOffset ProximaNaAgenda(GatilhoDaRotina gatilho, DateTimeOffset referencia)
    {
        var inicio = DiaLocal(gatilho.Zona, referencia).AddDays(-DiasAntes);
        var candidatas = new SortedSet<DateTimeOffset>();
        for (var dia = inicio; dia <= inicio.AddDays(DiasAntes + DiasDepois); dia = dia.AddDays(1))
        {
            if (!gatilho.Inclui(dia.DayOfWeek)) continue;
            foreach (var horario in gatilho.Horarios) candidatas.Add(Instante(gatilho.Zona, dia, horario));
        }
        DateTimeOffset? anterior = null;
        foreach (var candidata in candidatas)
        {
            // A distância conta da última mantida: uma descartada não descarta outras.
            if (anterior is { } antes && candidata - antes < MinimoEntreOcorrencias) continue;
            anterior = candidata;
            if (candidata > referencia) return candidata;
        }
        throw new InvalidOperationException("A agenda não tem ocorrência numa semana.");
    }

    // Primeiro instante em ou depois de 'instante' dentro da janela de funcionamento. Na mudança de fuso, abertura ou
    // fechamento deslocados (RFC 5545) podem deixar a janela do dia vazia ou invertida: esse dia não tem janela.
    private static DateTimeOffset ProximaNaJanela(GatilhoDaRotina gatilho, DateTimeOffset instante)
    {
        var inicioDaJanela = gatilho.InicioDaJanela!.Value;
        var fimDaJanela = gatilho.FimDaJanela!.Value;
        var primeiro = DiaLocal(gatilho.Zona, instante).AddDays(-1);
        for (var dia = primeiro; dia <= primeiro.AddDays(DiasDaJanela); dia = dia.AddDays(1))
        {
            if (!gatilho.Inclui(dia.DayOfWeek)) continue;
            var abre = Instante(gatilho.Zona, dia, inicioDaJanela);
            var fecha = GatilhoDaRotina.Minuto(fimDaJanela) == 0
                ? Instante(gatilho.Zona, dia.AddDays(1), TimeOnly.MinValue)
                : Instante(gatilho.Zona, dia, fimDaJanela);
            if (abre >= fecha || instante >= fecha) continue;
            return instante < abre ? abre : instante;
        }
        throw new InvalidOperationException("A janela de funcionamento não abre em duas semanas.");
    }
}
