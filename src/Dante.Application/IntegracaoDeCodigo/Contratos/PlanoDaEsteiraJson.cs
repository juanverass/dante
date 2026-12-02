using System.Collections;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Dante.Domain.Grupos;

namespace Dante.Application.IntegracaoDeCodigo;

// Formato JSON estável do plano (#361), versão 1: "formato" identifica o contrato e muda só com versão nova. É um
// contrato próprio das interfaces, mapeado do PlanoDaEsteiraDto, para que scripts Bash/PowerShell não dependam da forma
// interna da Application. Nasceu na CLI; desde a #362 (AD-87) vive aqui, sem mudança de forma, porque dois adaptadores
// o produzem: a CLI local e o endpoint remoto da WebApi, cuja resposta a CLI remota lê de volta (Desserializar).
// Nomes em camelCase; enums como texto; datas em ISO 8601 (UTC); campos ausentes saem null, nunca somem. Nenhum
// segredo: a referência da credencial da conexão, o corpo e os comentários da Issue e os valores de configuração não
// fazem parte do formato. Toda string passa pela SanitizacaoDoPlano.
// Escape padrão do System.Text.Json: a saída é ASCII puro, legível igual no Windows PowerShell 5.1 (página de código
// OEM), no PowerShell 7 e nos shells Unix (ConvertFrom-Json e jq decodificam os \uXXXX).
public static class PlanoDaEsteiraJson
{
    public const string Formato = "dante.esteira.plano/v1";

    private static readonly JsonSerializerOptions Opcoes = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never
    };

    // Leitura do v1 recebido de outro processo (CLI remota): estrita (campos obrigatórios e nulabilidade respeitados,
    // membro desconhecido recusado, nenhum elemento nulo em lista) e com cada texto sanitizado de novo, porque a resposta
    // vem da rede. Formato diferente de v1 é recusado. Qualquer violação lança JsonException.
    private static readonly JsonSerializerOptions OpcoesDeLeitura = new(Opcoes)
    {
        RespectNullableAnnotations = true,
        RespectRequiredConstructorParameters = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        MaxDepth = 16,
        Converters = { new TextoSanitizado() }
    };

    public static string Serializar(PlanoDaEsteiraDto plano) => Serializar(Mapear(plano));

    public static string Serializar(PlanoJson plano) => JsonSerializer.Serialize(plano, Opcoes);

    public static PlanoJson Desserializar(ReadOnlySpan<byte> utf8)
    {
        var plano = JsonSerializer.Deserialize<PlanoJson>(utf8, OpcoesDeLeitura)
            ?? throw new JsonException("Plano ausente.");
        if (!string.Equals(plano.Formato, Formato, StringComparison.Ordinal))
            throw new JsonException("Formato do plano diferente de v1.");
        ExigirElementos(plano);
        return plano;
    }

    private static readonly Regex Alias = new("^@[a-z][a-z0-9_]*$", RegexOptions.CultureInvariant,
        TimeSpan.FromMilliseconds(100));

    private static readonly Regex NumeroDaIssue = new("^[1-9][0-9]{0,9}$", RegexOptions.CultureInvariant,
        TimeSpan.FromMilliseconds(100));

    private static readonly Regex Sha = new("^(?:[0-9a-f]{40}|[0-9a-f]{64})$", RegexOptions.CultureInvariant,
        TimeSpan.FromMilliseconds(100));

    // Pedido recebido de fora do processo (a query do endpoint remoto, #362), já na forma normalizada que a CLI envia:
    // alias do cadastro com @ e minúsculo, grupo pela regra do GrupoDeAgentes, Issue positiva e SHA completo minúsculo.
    // As mesmas regras do parser da CLI; nada é corrigido nem completado. Fora delas, null.
    public static PedidoDoPlanoDaEsteiraDto? LerPedido(string? repositorio, string? grupo, string? issue, string? sha)
    {
        if (repositorio is null || !Alias.IsMatch(repositorio) || grupo is null) return null;
        try
        {
            GrupoDeAgentes.ValidarNome(grupo);
        }
        catch (ArgumentException)
        {
            return null;
        }
        int? numero = null;
        if (issue is not null)
        {
            if (!NumeroDaIssue.IsMatch(issue) || !int.TryParse(issue, NumberStyles.None, CultureInfo.InvariantCulture,
                    out var lido)) return null;
            numero = lido;
        }
        if (sha is not null && !Sha.IsMatch(sha)) return null;
        return new PedidoDoPlanoDaEsteiraDto(repositorio, grupo, numero, sha);
    }

    public static PlanoJson Mapear(PlanoDaEsteiraDto plano)
    {
        ArgumentNullException.ThrowIfNull(plano);
        var selecao = plano.Selecao;
        var baseLida = selecao.Base;
        var issue = plano.Issue;
        return new PlanoJson(
            Formato,
            plano.Sombra,
            plano.Situacao.ToString(),
            plano.ObtidoEm.ToUniversalTime(),
            new PedidoJson(S(plano.Pedido.Alias), SN(plano.Pedido.Grupo), plano.Pedido.Numero, SN(plano.Pedido.ShaBaseEsperado)),
            S(plano.HashDaIdentidade),
            baseLida is null ? null : new RepositorioJson(S(baseLida.Repositorio.Alias), S(baseLida.Repositorio.NomeCompleto),
                baseLida.Repositorio.IdNoProvedor, S(baseLida.Repositorio.Conexao.Id), S(baseLida.BranchPadrao),
                S(baseLida.ShaDaBranchPadrao)),
            selecao.VersaoDaPolitica is { } versao ? new PoliticaJson(versao, SN(selecao.HashDaPolitica)) : null,
            new SelecaoJson(selecao.Situacao.ToString(), selecao.MotivoDaFalha?.ToString(), SN(selecao.Mensagem),
                selecao.Candidatas.Select(c => c.Identidade.Numero).ToArray(),
                selecao.Excluidas.Select(e => new ExclusaoJson(e.Numero, e.Motivo.ToString(), e.Referencia)).ToArray()),
            issue is null ? null : new IssueJson(issue.Identidade.Numero, issue.Identidade.IdDaIssue, S(issue.Titulo),
                S(issue.UrlOficial.ToString()), issue.Identidade.AtualizadaEm.ToUniversalTime(),
                S(issue.Identidade.BranchDaBase), S(issue.Identidade.ShaDaBase), issue.Labels.Select(S).ToArray(),
                issue.Dependencias.ToArray(),
                issue.AutorizadaPor.Select(u => new UsuarioJson(u.Id, S(u.Login), u.Humano)).ToArray()),
            plano.Grupo is null ? null : new GrupoJson(S(plano.Grupo), plano.VersaoDoGrupo, SN(plano.HashDoGrupo)),
            SN(plano.Implementador),
            SN(plano.Revisor),
            plano.Agentes.Select(a => new AgenteJson(S(a.Papel), S(a.Handle), a.Driver.ToString(), a.VersaoDoAgente,
                S(a.HashDaVersao), a.Escreve, a.Passos.Select(S).ToArray(), a.ImplementadorDaContinuidade,
                a.Confinamento?.ToString(), SN(a.Recusa),
                a.Cota is not { } cota ? null : new CotaJson(cota.Situacao.ToString(), cota.MaiorPercentual,
                    SN(cota.JanelaLimitante), cota.LiberaEm?.ToUniversalTime(), cota.ConsultadaEm?.ToUniversalTime(),
                    S(cota.Motivo)))).ToArray(),
            plano.Etapas.Select(e => new EtapaJson(e.Ordem, e.Tipo.ToString(), SN(e.Papel), SN(e.Agente), SN(e.AcaoProtegida),
                e.Gates.Select(Letra).ToArray(), S(e.Descricao), e.Rodadas)).ToArray(),
            plano.Gates.Select(g => new GateJson(Letra(g.Gate), g.Gate.ToString(), Nome(g.Gate), g.Situacao.ToString(),
                g.Bloqueia, S(g.Motivo))).ToArray(),
            plano.Bloqueadores.Select(g => Letra(g.Gate)).ToArray(),
            plano.Riscos.Select(S).ToArray());
    }

    // Os gates a–h na ordem da AD-85 (GateDaEsteira).
    public static string Letra(GateDaEsteira gate) => ((char)('a' + (int)gate)).ToString();

    public static string Nome(GateDaEsteira gate) => gate switch
    {
        GateDaEsteira.GitHubAppDeLeitura => "GitHub App de leitura",
        GateDaEsteira.PoliticaEIssueAutorizada => "Política e Issue autorizada",
        GateDaEsteira.AgenteEscritor => "Agente escritor",
        GateDaEsteira.RevisorIndependente => "Revisor independente",
        GateDaEsteira.CiNoHeadExato => "CI no head exato",
        GateDaEsteira.AprovacaoDeCadaMutacao => "Aprovação de cada mutação",
        GateDaEsteira.ProtecaoDaCredencialDoPush => "Proteção da credencial do push",
        GateDaEsteira.AutorizacaoOperacional => "Autorização operacional",
        _ => gate.ToString()
    };

    private static string S(string valor) => SanitizacaoDoPlano.Texto(valor);

    private static string? SN(string? valor) => SanitizacaoDoPlano.TextoOuNulo(valor);

    // A nulabilidade respeitada na leitura vale para membros, não para elementos de lista: um [null] em agentes, gates
    // ou textos é recusado aqui, em vez de virar falha no meio da saída.
    private static void ExigirElementos(object? valor)
    {
        switch (valor)
        {
            case null or string:
                return;
            case IEnumerable lista:
                foreach (var item in lista)
                {
                    if (item is null) throw new JsonException("Elemento nulo no plano.");
                    ExigirElementos(item);
                }
                return;
            default:
                if (valor.GetType().DeclaringType != typeof(PlanoDaEsteiraJson)) return;
                foreach (var propriedade in valor.GetType().GetProperties())
                    if (propriedade.GetIndexParameters().Length == 0) ExigirElementos(propriedade.GetValue(valor));
                return;
        }
    }

    private sealed class TextoSanitizado : JsonConverter<string>
    {
        public override string Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
            reader.TokenType == JsonTokenType.String
                ? SanitizacaoDoPlano.Texto(reader.GetString())
                : throw new JsonException("Texto esperado.");

        public override void Write(Utf8JsonWriter writer, string value, JsonSerializerOptions options) =>
            writer.WriteStringValue(value);
    }

    public sealed record PlanoJson(string Formato, bool Sombra, string Situacao, DateTimeOffset ObtidoEm, PedidoJson Pedido,
        string HashDaIdentidade, RepositorioJson? Repositorio, PoliticaJson? Politica, SelecaoJson Selecao,
        IssueJson? Issue, GrupoJson? Grupo, string? Implementador, string? Revisor, IReadOnlyList<AgenteJson> Agentes,
        IReadOnlyList<EtapaJson> Etapas, IReadOnlyList<GateJson> Gates, IReadOnlyList<string> Bloqueadores,
        IReadOnlyList<string> Riscos);

    public sealed record PedidoJson(string Repositorio, string? Grupo, int? Issue, string? ShaBaseEsperado);

    public sealed record RepositorioJson(string Alias, string NomeCompleto, long? Id, string Conexao, string BranchPadrao,
        string ShaBase);

    public sealed record PoliticaJson(int Versao, string? Hash);

    public sealed record SelecaoJson(string Situacao, string? MotivoDaFalha, string? Mensagem, IReadOnlyList<int> Candidatas,
        IReadOnlyList<ExclusaoJson> Excluidas);

    public sealed record ExclusaoJson(int Numero, string Motivo, int? Referencia);

    public sealed record IssueJson(int Numero, long Id, string Titulo, string Url, DateTimeOffset AtualizadaEm,
        string BranchBase, string ShaBase, IReadOnlyList<string> Labels, IReadOnlyList<int> Dependencias,
        IReadOnlyList<UsuarioJson> AutorizadaPor);

    public sealed record UsuarioJson(long Id, string Login, bool Humano);

    public sealed record GrupoJson(string Nome, int? Versao, string? Hash);

    public sealed record AgenteJson(string Papel, string Handle, string Driver, int Versao, string HashDaVersao, bool Escreve,
        IReadOnlyList<string> Passos, bool ImplementadorDaContinuidade, string? Confinamento, string? Recusa, CotaJson? Cota);

    public sealed record CotaJson(string Situacao, decimal? MaiorPercentual, string? JanelaLimitante, DateTimeOffset? LiberaEm,
        DateTimeOffset? ConsultadaEm, string Motivo);

    public sealed record EtapaJson(int Ordem, string Tipo, string? Papel, string? Agente, string? AcaoProtegida,
        IReadOnlyList<string> Gates, string Descricao, int? Rodadas);

    public sealed record GateJson(string Letra, string Gate, string Nome, string Situacao, bool Bloqueia, string Motivo);
}
