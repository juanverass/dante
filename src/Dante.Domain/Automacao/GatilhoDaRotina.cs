namespace Dante.Domain.Automacao;

// Gatilho de uma versão de rotina (AD-118), já normalizado: dias em ordem (domingo primeiro), horários em ordem e na
// granularidade de minuto, fuso IANA conferido no banco de fusos da máquina.
// * Agenda: dias da semana e horários locais. Nunca mais frequente que 5 minutos, inclusive na virada de um dia
//   escolhido para o dia seguinte também escolhido.
// * Contínuo: intervalo (5 minutos a 7 dias) contado do fim da execução anterior, só dentro da janela de funcionamento
//   [início, fim) dos dias escolhidos. Fim 00:00 significa até o fim do dia; janela que atravessa a meia-noite não existe
//   (escolha os dois dias).
// * Evento: reservado (#433), sempre recusado.
// Texto livre nunca vira gatilho: só estes campos estruturados.
public sealed class GatilhoDaRotina
{
    public const int MinimoEntreOcorrenciasEmMinutos = 5;
    public const int MaximoDeHorarios = 24 * 60 / MinimoEntreOcorrenciasEmMinutos;
    public const int IntervaloMaximoEmMinutos = 7 * 24 * 60;
    public const int TamanhoMaximoDoFuso = 64;
    private const int MinutosPorDia = 24 * 60;

    public GatilhoDaRotina(TipoDeGatilho tipo, string fuso, IEnumerable<DayOfWeek> dias, IEnumerable<TimeOnly>? horarios = null,
        int? intervaloEmMinutos = null, TimeOnly? inicioDaJanela = null, TimeOnly? fimDaJanela = null)
    {
        if (tipo == TipoDeGatilho.Evento)
            throw new ArgumentException("O gatilho por evento é reservado e ainda não pode ser usado.", nameof(tipo));
        if (!Enum.IsDefined(tipo)) throw new ArgumentOutOfRangeException(nameof(tipo), "Tipo de gatilho inválido.");
        ArgumentNullException.ThrowIfNull(dias);
        Tipo = tipo;
        (Fuso, Zona) = ResolverFuso(fuso);
        Dias = NormalizarDias(dias);
        if (tipo == TipoDeGatilho.Agenda)
        {
            if (intervaloEmMinutos is not null || inicioDaJanela is not null || fimDaJanela is not null)
                throw new ArgumentException("A agenda não tem intervalo nem janela de funcionamento.", nameof(tipo));
            Horarios = NormalizarHorarios(horarios ?? []);
            ValidarEspacamento();
            return;
        }
        if (horarios is not null && horarios.Any())
            throw new ArgumentException("O gatilho contínuo não tem horários fixos.", nameof(horarios));
        Horarios = [];
        if (intervaloEmMinutos is not { } intervalo || intervalo < MinimoEntreOcorrenciasEmMinutos ||
            intervalo > IntervaloMaximoEmMinutos)
            throw new ArgumentException(
                $"Intervalo do gatilho contínuo: de {MinimoEntreOcorrenciasEmMinutos} a {IntervaloMaximoEmMinutos} minutos.",
                nameof(intervaloEmMinutos));
        IntervaloEmMinutos = intervalo;
        if (inicioDaJanela is not { } inicio || fimDaJanela is not { } fim)
            throw new ArgumentException("O gatilho contínuo precisa do início e do fim da janela de funcionamento.",
                nameof(inicioDaJanela));
        if (!EmMinutoExato(inicio) || !EmMinutoExato(fim))
            throw new ArgumentException("A janela de funcionamento usa horas e minutos, sem segundos.", nameof(inicioDaJanela));
        if (Minuto(inicio) >= MinutoDoFim(fim))
            throw new ArgumentException(
                "A janela de funcionamento termina depois de começar, no mesmo dia (fim 00:00 = fim do dia).",
                nameof(fimDaJanela));
        InicioDaJanela = inicio;
        FimDaJanela = fim;
    }

    public static GatilhoDaRotina Agenda(string fuso, IEnumerable<DayOfWeek> dias, IEnumerable<TimeOnly> horarios) =>
        new(TipoDeGatilho.Agenda, fuso, dias, horarios);

    public static GatilhoDaRotina Continuo(int intervaloEmMinutos, string fuso, IEnumerable<DayOfWeek> dias, TimeOnly inicio,
        TimeOnly fim) =>
        new(TipoDeGatilho.Continuo, fuso, dias, null, intervaloEmMinutos, inicio, fim);

    public TipoDeGatilho Tipo { get; }
    // Identificador IANA, como informado (sem espaços nas pontas).
    public string Fuso { get; }
    public IReadOnlyList<DayOfWeek> Dias { get; }
    // Só na agenda.
    public IReadOnlyList<TimeOnly> Horarios { get; }
    // Só no contínuo.
    public int? IntervaloEmMinutos { get; }
    public TimeOnly? InicioDaJanela { get; }
    // 00:00 = até o fim do dia.
    public TimeOnly? FimDaJanela { get; }

    internal TimeZoneInfo Zona { get; }

    internal static int Minuto(TimeOnly horario) => horario.Hour * 60 + horario.Minute;

    // Fim exclusivo da janela em minutos do dia: 00:00 é o fim do dia (1440).
    internal static int MinutoDoFim(TimeOnly fim) => Minuto(fim) == 0 ? MinutosPorDia : Minuto(fim);

    internal bool Inclui(DayOfWeek dia)
    {
        foreach (var item in Dias)
            if (item == dia) return true;
        return false;
    }

    private static bool EmMinutoExato(TimeOnly horario) => horario.Second == 0 && horario.Millisecond == 0 &&
        horario.Microsecond == 0 && horario.Nanosecond == 0;

    // Só identificador IANA: um identificador do Windows mudaria de significado conforme a máquina.
    private static (string, TimeZoneInfo) ResolverFuso(string? fuso)
    {
        var id = fuso?.Trim();
        if (string.IsNullOrEmpty(id) || id.Length > TamanhoMaximoDoFuso)
            throw new ArgumentException("Informe o fuso IANA (por exemplo, America/Sao_Paulo).", nameof(fuso));
        TimeZoneInfo zona;
        try
        {
            zona = TimeZoneInfo.FindSystemTimeZoneById(id);
        }
        catch (Exception exception) when (exception is TimeZoneNotFoundException or InvalidTimeZoneException)
        {
            throw new ArgumentException($"Fuso desconhecido: {id}. Use um identificador IANA.", nameof(fuso), exception);
        }
        if (!zona.HasIanaId || !string.Equals(zona.Id, id, StringComparison.Ordinal))
            throw new ArgumentException($"Fuso {id} não é um identificador IANA.", nameof(fuso));
        return (id, zona);
    }

    private static IReadOnlyList<DayOfWeek> NormalizarDias(IEnumerable<DayOfWeek> dias)
    {
        var conjunto = new SortedSet<DayOfWeek>();
        foreach (var dia in dias)
        {
            if (!Enum.IsDefined(dia)) throw new ArgumentOutOfRangeException(nameof(dias), "Dia da semana inválido.");
            if (!conjunto.Add(dia)) throw new ArgumentException($"O dia {dia} aparece mais de uma vez.", nameof(dias));
        }
        if (conjunto.Count == 0) throw new ArgumentException("Escolha ao menos um dia da semana.", nameof(dias));
        return conjunto.ToArray().AsReadOnly();
    }

    private static IReadOnlyList<TimeOnly> NormalizarHorarios(IEnumerable<TimeOnly> horarios)
    {
        var conjunto = new SortedSet<TimeOnly>();
        foreach (var horario in horarios)
        {
            if (!EmMinutoExato(horario))
                throw new ArgumentException("Horários usam horas e minutos, sem segundos.", nameof(horarios));
            if (!conjunto.Add(horario))
                throw new ArgumentException($"O horário {horario:HH\\:mm} aparece mais de uma vez.", nameof(horarios));
        }
        if (conjunto.Count == 0) throw new ArgumentException("A agenda precisa de ao menos um horário.", nameof(horarios));
        if (conjunto.Count > MaximoDeHorarios)
            throw new ArgumentException($"No máximo {MaximoDeHorarios} horários por dia.", nameof(horarios));
        return conjunto.ToArray().AsReadOnly();
    }

    // No relógio local: entre dois horários do mesmo dia e entre o último de um dia escolhido e o primeiro do dia
    // seguinte, se também escolhido. A compressão real na mudança de fuso é tratada pelo cálculo (AgendaDaRotina).
    private void ValidarEspacamento()
    {
        for (var i = 1; i < Horarios.Count; i++)
            if (Minuto(Horarios[i]) - Minuto(Horarios[i - 1]) < MinimoEntreOcorrenciasEmMinutos)
                throw new ArgumentException(
                    $"Agenda mais frequente que {MinimoEntreOcorrenciasEmMinutos} minutos: {Horarios[i - 1]:HH\\:mm} e " +
                    $"{Horarios[i]:HH\\:mm}.", nameof(Horarios));
        var virada = MinutosPorDia + Minuto(Horarios[0]) - Minuto(Horarios[^1]);
        if (virada >= MinimoEntreOcorrenciasEmMinutos) return;
        foreach (var dia in Dias)
            if (Inclui((DayOfWeek)(((int)dia + 1) % 7)))
                throw new ArgumentException(
                    $"Agenda mais frequente que {MinimoEntreOcorrenciasEmMinutos} minutos na virada do dia: " +
                    $"{Horarios[^1]:HH\\:mm} e {Horarios[0]:HH\\:mm}.", nameof(Horarios));
    }
}
