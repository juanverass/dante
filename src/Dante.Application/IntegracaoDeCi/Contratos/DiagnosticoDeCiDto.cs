namespace Dante.Application.IntegracaoDeCi;

public enum EstadoDoDiagnosticoDeCi
{
    // O repositório, a PR ou o CI não puderam ser lidos: Situacao diz por quê.
    Indisponivel,
    SemFalha,
    EmAndamento,
    Concluido,
    // A PR recebeu outro commit durante a leitura: nada do anterior é apresentado como atual.
    CommitMudou
}

public enum ConfiancaDoDiagnosticoDeCi
{
    Baixa,
    Media,
    Alta
}

// O que fazer com a falha, para uma pessoa ou para quem automatizar. É sugestão: o diagnóstico não faz nada.
public enum AcaoSugeridaParaCi
{
    Corrigir,
    Revalidar,
    VerificarHost,
    VerificarConta,
    Investigar
}

// Diagnóstico das falhas do CI de uma PR, no commit atual dela (#239, AD-155). Somente leitura. Causa, Limitacao e a ação são textos e
// valores do D.A.N.T.E.; o que veio do CI está só em Falha.Evidencias, NomeDoJob e Trecho, sanitizado, e é dado não confiável.
public sealed record DiagnosticoDeCiDto
{
    public required SituacaoDoCiDoPullRequestDto Situacao { get; init; }
    public required EstadoDoDiagnosticoDeCi Estado { get; init; }
    public required DateTimeOffset ObtidoEm { get; init; }
    public string? ShaDoHead { get; init; }
    public IReadOnlyList<DiagnosticoDoJobDeCiDto> Jobs { get; init; } = [];
    // Jobs com falha além do limite de leitura.
    public int JobsNaoLidos { get; init; }
    // Diagnósticos anteriores desta PR neste processo, do mais novo para o mais antigo, com o commit de cada um.
    public IReadOnlyList<ResumoDoDiagnosticoDeCiDto> Anteriores { get; init; } = [];
}

public sealed record DiagnosticoDoJobDeCiDto
{
    public required FalhaDeCiDto Falha { get; init; }
    public required long IdDoJob { get; init; }
    public required string NomeDoJob { get; init; }
    public required Uri UrlOficial { get; init; }
    public DateTimeOffset? ConcluidoEm { get; init; }
    public required string Causa { get; init; }
    public required ConfiancaDoDiagnosticoDeCi Confianca { get; init; }
    public required AcaoSugeridaParaCi Acao { get; init; }
    // O que impede afirmar mais.
    public string? Limitacao { get; init; }
    // As linhas do log que sustentam a causa, com um pouco do que as cerca.
    public TrechoDeLogDeCi? Trecho { get; init; }

    // Para um agente: os fatos do host fora do envelope, tudo o que veio do CI dentro dele.
    public string ParaContextoDeAgente()
    {
        var execucao = Falha.Execucao;
        var externo = $"job: {NomeDoJob}\n" + string.Join('\n', Falha.Evidencias.Select(e => $"{e.Tipo}: {e.Descricao}")) +
            (Trecho is null ? "" : $"\nlog:\n{Trecho.Texto}");
        return $"Execução {execucao.IdDaExecucao}, tentativa {execucao.Tentativa}, job {IdDoJob}, commit {execucao.Sha}.\n" +
            $"Classificação do D.A.N.T.E.: {Falha.Categoria}, confiança {Confianca}. {Causa}" + (Limitacao is null ? "" : $" {Limitacao}") + "\n" +
            SanitizacaoDeTextoDeCi.Sanitizar(externo, 16 * 1024).ParaContextoDeAgente($"ci job {IdDoJob}");
    }
}

public sealed record ResumoDoDiagnosticoDeCiDto(string Sha, DateTimeOffset ObtidoEm, IReadOnlyList<CategoriaDaFalhaDeCi> Categorias);
