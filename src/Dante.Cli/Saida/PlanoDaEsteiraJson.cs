using System.Text.Json;
using System.Text.Json.Serialization;
using Dante.Application.IntegracaoDeCodigo;

namespace Dante.Cli.Saida;

// Formato JSON estável do plano na CLI (#361), versão 1: "formato" identifica o contrato e muda só com versão nova.
// É um contrato próprio da interface, mapeado do PlanoDaEsteiraDto, para que scripts Bash/PowerShell não dependam da
// forma interna da Application. Nomes em camelCase; enums como texto; datas em ISO 8601 (UTC); campos ausentes saem
// null, nunca somem. Nenhum segredo: a referência da credencial da conexão, o corpo e os comentários da Issue e os
// valores de configuração não fazem parte do formato. Toda string passa pela Sanitizacao.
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

    public static string Serializar(PlanoDaEsteiraDto plano) => JsonSerializer.Serialize(Mapear(plano), Opcoes);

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

    private static string S(string valor) => Sanitizacao.Texto(valor);

    private static string? SN(string? valor) => Sanitizacao.TextoOuNulo(valor);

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
