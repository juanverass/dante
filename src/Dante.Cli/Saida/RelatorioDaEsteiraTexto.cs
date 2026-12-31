using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Dante.Application.Esteira;
using Dante.Domain.Execucoes;

namespace Dante.Cli.Saida;

// O relatório da operação (#478, AD-153) em texto, para ler de manhã o que aconteceu de noite. Só números, projetos e motivos
// enumerados: o relatório não traz texto de Issue, diff, saída de build nem credencial.
public static class RelatorioDaEsteiraTexto
{
    private static readonly CultureInfo Br = CultureInfo.GetCultureInfo("pt-BR");

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { Converters = { new JsonStringEnumConverter() } };

    public static RelatorioDaEsteiraDto Ler(JsonElement dados) =>
        dados.Deserialize<RelatorioDaEsteiraDto>(Json) ?? throw new JsonException("Relatório ausente.");

    public static void Escrever(RelatorioDaEsteiraDto r, TextWriter saida)
    {
        ArgumentNullException.ThrowIfNull(r);
        ArgumentNullException.ThrowIfNull(saida);
        saida.WriteLine($"Relatório da esteira de {Instante(r.Desde)} a {Instante(r.Ate)} (UTC)");
        saida.WriteLine(r.MedidoDesde is { } medido ? $"Medido desde {Instante(medido)}." : "Sem medição: a esteira ainda não gravou nenhum marco.");
        saida.WriteLine($"Período {H(r.HorasDoPeriodo)}: disponível {H(r.HorasDisponiveis)}, indisponível {H(r.HorasIndisponiveis)}, " +
            $"sem medição {H(r.HorasSemMedicao)}.");
        saida.WriteLine($"Ocioso com trabalho elegível: {H(r.OciosoComTrabalho)} de vaga.");
        saida.WriteLine();
        saida.WriteLine("Vagas      Disponível    Ocupada  Ocupação  Ocioso c/ trabalho  Ocioso s/ trabalho");
        foreach (var v in r.Vagas)
        {
            saida.WriteLine($"{v.Provedor,-9} {H(v.HorasDisponiveis),11} {H(v.HorasOcupadas),10} {Percentual(v.Ocupacao),9} " +
                $"{H(v.OciosoComTrabalho),19} {H(v.OciosoSemTrabalho),19}");
            if (v.ComTrabalho.Count > 0) saida.WriteLine($"  com trabalho: {Motivos(v.ComTrabalho)}");
            if (v.SemTrabalho.Count > 0) saida.WriteLine($"  sem trabalho: {Motivos(v.SemTrabalho)}");
        }
        saida.WriteLine();
        saida.WriteLine("Projeto              Assumidas  Entregues  Paradas  Encerradas  PRs CI verde  Rev./entregue  Corr./entregue  Validações a/r/i");
        foreach (var p in r.Projetos.Append(r.Total))
            saida.WriteLine($"{Cortar(p.Alias ?? "total", 20),-20} {p.Assumidas,9} {p.Entregues,10} {p.Paradas,8} {p.Encerradas,11} " +
                $"{p.PrsComCiVerde,13} {Media(p.RevisoesPorEntregue),14} {Media(p.CorrecoesPorEntregue),15} " +
                $"{$"{p.Validacoes.Aprovadas}/{p.Validacoes.Reprovadas}/{p.Validacoes.Indisponiveis}",17}");
        saida.WriteLine();
        saida.WriteLine("Recuperações automáticas: " + (r.Total.Recuperacoes.Count == 0 ? "nenhuma"
            : string.Join(", ", r.Total.Recuperacoes.Select(x => $"{Rotulo(x.Tipo)} {x.Quantidade}"))));
        var i = r.Total.Intervencoes;
        saida.WriteLine($"Intervenções humanas: {i.Total} (decisões {i.Decisoes}, retomadas {i.Retomadas}, trocas de autorização " +
            $"{i.TrocasDeAutorizacao}, ajustes de autorização {i.AjustesDeAutorizacao}).");
    }

    // Uma linha para o painel: as últimas 24 h no essencial, em até 78 colunas mesmo com números de três dígitos.
    public static string Resumo(int entregues, int paradas, double ociosoComTrabalho, double indisponivel, bool medido) => !medido
        ? "24 h: sem medição"
        : $"24 h: {entregues} entregues · {paradas} paradas · ocioso c/ trab. {Curta(ociosoComTrabalho)} h · indisp. {Curta(indisponivel)} h";

    public static string Rotulo(MotivoDaOciosidade motivo) => motivo switch
    {
        MotivoDaOciosidade.SemIssueElegivel => "sem Issue elegível",
        MotivoDaOciosidade.CandidataRecusada => "candidata recusada",
        MotivoDaOciosidade.LimiteDaAutorizacao => "limite da autorização",
        MotivoDaOciosidade.PoliticaDoProjeto => "política do projeto",
        MotivoDaOciosidade.FreioDeFalhas => "freio de falhas",
        MotivoDaOciosidade.SemValidacao => "sem validação",
        MotivoDaOciosidade.SelecaoIndisponivel => "seleção indisponível",
        MotivoDaOciosidade.SemAutorizacao => "sem autorização",
        MotivoDaOciosidade.Vaga => "vaga",
        MotivoDaOciosidade.Disco => "disco",
        MotivoDaOciosidade.Cota => "cota",
        MotivoDaOciosidade.Credencial => "credencial",
        MotivoDaOciosidade.PlanoRecusado => "plano recusado",
        MotivoDaOciosidade.GrupoIndisponivel => "grupo indisponível",
        MotivoDaOciosidade.DependenciaPendente => "espera outra Issue",
        MotivoDaOciosidade.MarcacoesImpeditivas => "labels não permitem",
        MotivoDaOciosidade.SemAutorizacaoHumana => "sem autorização humana nas labels",
        MotivoDaOciosidade.JaTeveAVez => "já teve a vez",
        MotivoDaOciosidade.IssuesParadas => "Issues paradas",
        MotivoDaOciosidade.IssuesEncerradas => "Issues encerradas",
        MotivoDaOciosidade.NaoAvaliadas => "não avaliadas",
        MotivoDaOciosidade.DependenciaInvalida => "dependências inválidas",
        MotivoDaOciosidade.ReservaParaPessoas => "reserva para pessoas",
        MotivoDaOciosidade.OutroProvedor => "outro provedor",
        MotivoDaOciosidade.SemMotivoRegistrado => "sem motivo registrado",
        _ => "outro"
    };

    public static string Rotulo(TipoDeRecuperacaoAutomatica tipo) => tipo switch
    {
        TipoDeRecuperacaoAutomatica.RodadaAdicional => "rodada adicional",
        TipoDeRecuperacaoAutomatica.RetomadaDaEscrita => "retomada da escrita",
        TipoDeRecuperacaoAutomatica.Reabertura => "reabertura",
        _ => "retomada automática"
    };

    private static string Motivos(IEnumerable<HorasPorMotivoDto> horas) => string.Join(", ", horas.Select(h => $"{Rotulo(h.Motivo)} {H(h.Horas)}"));

    private static string H(double horas) => horas.ToString("0.00", Br) + " h";

    private static string Curta(double horas) => horas.ToString("0.0", Br);

    private static string Media(double? valor) => valor is { } v ? v.ToString("0.00", Br) : "—";

    private static string Percentual(double? valor) => valor is { } v ? v.ToString("0%", Br) : "—";

    private static string Instante(DateTimeOffset instante) =>
        instante.ToUniversalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);

    private static string Cortar(string texto, int largura) => texto.Length <= largura ? texto : texto[..(largura - 1)] + "…";
}
