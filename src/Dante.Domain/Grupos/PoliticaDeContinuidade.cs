using System.Globalization;
using System.Text.Json;

namespace Dante.Domain.Grupos;

// Continuidade por cota de uma versão de Roteiro (#344): quem pode executar os passos de escrita (implementar e
// corrigir), em ordem de preferência, e a regra de troca. Nenhum provider é fixo: a ordem lista papéis do grupo, e o
// mesmo limiar vale para qualquer agente. A versão congela a política (entra no hash), e uma execução usa a da versão
// em que começou.
// * Implementadores: de 1 a 4 papéis distintos do grupo, todos com escrita; o primeiro é o preferido no início. Com um só
//   (#369, AD-96), não há troca: o passo pausa com checkpoint e retoma quando a cota da conta volta. Os
//   papéis de implementar e corrigir do roteiro precisam estar na lista; o revisor nunca está (revisar exige papel sem
//   escrita), então a troca de implementador nunca dá escrita a quem revisa.
// * LimiarPercentual: uso a partir do qual o agente não recebe nem continua escrita (98 por padrão).
// * HistereseEmPontos: quem saiu por cota só volta abaixo de limiar − histerese, para não alternar perto do limiar.
// * ReconsultaEmMinutos: espera sem reset informado (ou com leitura indisponível) até reconsultar.
// * MaximoDeTrocas: teto de trocas por execução; acima dele, a execução bloqueia em vez de alternar sem fim.
// * MonitoramentoEmMinutos: intervalo de leitura da cota do agente ativo durante um passo de escrita; a leitura nunca
//   interrompe o turno, só marca a troca para a próxima fronteira.
// * Revisores (#518, AD-173): opcional, de 2 a 4 papéis em ordem de preferência. O primeiro é o do passo revisar; os demais são
//   reservas, que só revisam com todos os anteriores sem cota. Nenhum deles implementa. Nula, a revisão é sempre do papel do passo, e o
//   JSON (logo, o hash da versão) é byte a byte o de antes.
public sealed record PoliticaDeContinuidade(
    IReadOnlyList<string> Implementadores,
    int LimiarPercentual = PoliticaDeContinuidade.LimiarPadrao,
    int HistereseEmPontos = PoliticaDeContinuidade.HisteresePadrao,
    int ReconsultaEmMinutos = PoliticaDeContinuidade.ReconsultaPadrao,
    int MaximoDeTrocas = PoliticaDeContinuidade.TrocasPadrao,
    int MonitoramentoEmMinutos = PoliticaDeContinuidade.MonitoramentoPadrao,
    IReadOnlyList<string>? Revisores = null)
{
    public const int LimiarPadrao = 98;
    public const int HisteresePadrao = 5;
    public const int ReconsultaPadrao = 15;
    public const int TrocasPadrao = 6;
    public const int MonitoramentoPadrao = 10;
    public const int MinimoDeImplementadores = 1;
    public const int MaximoDeImplementadores = 4;
    public const int MinimoDeRevisores = 2;
    public const int MaximoDeRevisores = 4;

    // Forma validada: papéis normalizados (minúsculos, sem pontas), únicos, e limites dentro das faixas. A ordem dos
    // implementadores é a preferência e faz parte da configuração (não é ordenada).
    public static PoliticaDeContinuidade Normalizar(PoliticaDeContinuidade politica)
    {
        ArgumentNullException.ThrowIfNull(politica);
        ArgumentNullException.ThrowIfNull(politica.Implementadores);
        var papeis = new List<string>();
        foreach (var bruto in politica.Implementadores)
        {
            var papel = bruto?.Trim().ToLowerInvariant();
            if (!ConfiguracaoDoGrupo.PapelValido(papel))
                throw new ArgumentException($"Implementador inválido na continuidade: {bruto}.", nameof(politica));
            if (papeis.Contains(papel!))
                throw new ArgumentException($"O papel {papel} aparece mais de uma vez na continuidade.", nameof(politica));
            papeis.Add(papel!);
        }
        if (papeis.Count is < MinimoDeImplementadores or > MaximoDeImplementadores)
            throw new ArgumentException(
                $"A continuidade lista de {MinimoDeImplementadores} a {MaximoDeImplementadores} papéis implementadores.",
                nameof(politica));
        Faixa(politica.LimiarPercentual, 50, 100, "Limiar da continuidade");
        Faixa(politica.HistereseEmPontos, 0, 20, "Histerese da continuidade");
        if (politica.LimiarPercentual - politica.HistereseEmPontos < 1)
            throw new ArgumentException("A histerese não pode zerar o limiar.", nameof(politica));
        Faixa(politica.ReconsultaEmMinutos, 1, 240, "Reconsulta da continuidade (minutos)");
        Faixa(politica.MaximoDeTrocas, 1, 20, "Máximo de trocas da continuidade");
        Faixa(politica.MonitoramentoEmMinutos, 1, 60, "Monitoramento da continuidade (minutos)");
        return politica with { Implementadores = papeis.AsReadOnly(), Revisores = NormalizarRevisores(politica.Revisores, papeis) };
    }

    private static IReadOnlyList<string>? NormalizarRevisores(IReadOnlyList<string>? informados, List<string> implementadores)
    {
        if (informados is null) return null;
        var papeis = new List<string>();
        foreach (var bruto in informados)
        {
            var papel = bruto?.Trim().ToLowerInvariant();
            if (!ConfiguracaoDoGrupo.PapelValido(papel))
                throw new ArgumentException($"Revisor inválido na continuidade: {bruto}.", nameof(informados));
            if (papeis.Contains(papel!))
                throw new ArgumentException($"O revisor {papel} aparece mais de uma vez na continuidade.", nameof(informados));
            if (implementadores.Contains(papel!))
                throw new ArgumentException($"O papel {papel} implementa na continuidade e não pode revisar.", nameof(informados));
            papeis.Add(papel!);
        }
        if (papeis.Count is < MinimoDeRevisores or > MaximoDeRevisores)
            throw new ArgumentException($"A continuidade lista de {MinimoDeRevisores} a {MaximoDeRevisores} papéis revisores: o do passo " +
                "revisar e as reservas.", nameof(informados));
        return papeis.AsReadOnly();
    }

    public bool Revisa(string? papel)
    {
        if (Revisores is null) return false;
        foreach (var item in Revisores)
            if (item == papel) return true;
        return false;
    }

    public bool Implementa(string? papel)
    {
        foreach (var item in Implementadores)
            if (item == papel) return true;
        return false;
    }

    // Uso a partir do qual quem saiu por cota pode voltar.
    public int LimiarDeRetorno => LimiarPercentual - HistereseEmPontos;

    // JSON canônico (chaves em ordem fixa, implementadores na ordem de preferência): parte do hash da versão e forma
    // gravada da política.
    public void Escrever(Utf8JsonWriter json)
    {
        ArgumentNullException.ThrowIfNull(json);
        json.WriteStartObject();
        json.WriteNumber("histereseEmPontos", HistereseEmPontos);
        json.WriteStartArray("implementadores");
        foreach (var papel in Implementadores) json.WriteStringValue(papel);
        json.WriteEndArray();
        json.WriteNumber("limiarPercentual", LimiarPercentual);
        json.WriteNumber("maximoDeTrocas", MaximoDeTrocas);
        json.WriteNumber("monitoramentoEmMinutos", MonitoramentoEmMinutos);
        json.WriteNumber("reconsultaEmMinutos", ReconsultaEmMinutos);
        if (Revisores is not null)
        {
            json.WriteStartArray("revisores");
            foreach (var papel in Revisores) json.WriteStringValue(papel);
            json.WriteEndArray();
        }
        json.WriteEndObject();
    }

    public string Json()
    {
        using var buffer = new MemoryStream();
        using (var json = new Utf8JsonWriter(buffer)) Escrever(json);
        return System.Text.Encoding.UTF8.GetString(buffer.ToArray());
    }

    // Lê a forma gravada; campo desconhecido, ausente ou fora do tipo recusa (a versão deixa de ser íntegra).
    public static PoliticaDeContinuidade Ler(string json)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(json);
        using var documento = JsonDocument.Parse(json);
        var raiz = documento.RootElement;
        if (raiz.ValueKind != JsonValueKind.Object) throw new ArgumentException("Continuidade gravada inválida.", nameof(json));
        string[] esperadas =
        [
            "histereseEmPontos", "implementadores", "limiarPercentual", "maximoDeTrocas", "monitoramentoEmMinutos",
            "reconsultaEmMinutos"
        ];
        var lidas = 0;
        List<string>? revisores = null;
        foreach (var propriedade in raiz.EnumerateObject())
        {
            if (propriedade.Name == "revisores" && revisores is null)
            {
                revisores = [];
                foreach (var item in propriedade.Value.EnumerateArray()) revisores.Add(item.GetString() ?? "");
                continue;
            }
            if (Array.IndexOf(esperadas, propriedade.Name) < 0)
                throw new ArgumentException($"Campo desconhecido na continuidade: {propriedade.Name}.", nameof(json));
            lidas++;
        }
        if (lidas != esperadas.Length) throw new ArgumentException("Continuidade gravada incompleta.", nameof(json));
        var papeis = new List<string>();
        foreach (var item in raiz.GetProperty("implementadores").EnumerateArray()) papeis.Add(item.GetString() ?? "");
        return Normalizar(new PoliticaDeContinuidade(papeis, raiz.GetProperty("limiarPercentual").GetInt32(),
            raiz.GetProperty("histereseEmPontos").GetInt32(), raiz.GetProperty("reconsultaEmMinutos").GetInt32(),
            raiz.GetProperty("maximoDeTrocas").GetInt32(), raiz.GetProperty("monitoramentoEmMinutos").GetInt32(),
            revisores));
    }

    public override string ToString() => string.Create(CultureInfo.InvariantCulture,
        $"{string.Join(" > ", Implementadores)} (limiar {LimiarPercentual}%)");

    private static void Faixa(int valor, int minimo, int maximo, string nome)
    {
        if (valor < minimo || valor > maximo)
            throw new ArgumentException($"{nome}: de {minimo} a {maximo}.", nameof(valor));
    }
}
