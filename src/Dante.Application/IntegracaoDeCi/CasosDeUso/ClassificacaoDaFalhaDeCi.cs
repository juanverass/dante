using System.Text.RegularExpressions;

namespace Dante.Application.IntegracaoDeCi;

// Classificação determinística de um job que não passou (#239, AD-155): padrões conhecidos sobre texto já sanitizado. Sem padrão
// conhecido, a resposta é Indeterminada; nenhuma causa é inventada. O texto do log só é procurado: nunca é executado, obedecido nem
// repetido fora do campo de evidência. Quem escreve o código escreve o log, então o que vem dele nunca dá confiança alta fora do próprio
// código. Anotação também pode vir de um passo do workflow: cobrança só vale em job que nem começou, quando só o provedor escreve.
public static class ClassificacaoDaFalhaDeCi
{
    private const int LinhasDoTrecho = 40;
    private const int BytesDoTrecho = 4 * 1024;
    private const int TamanhoDaDescricao = 300;

    private sealed record Regra(CategoriaDaFalhaDeCi Categoria, string Causa, AcaoSugeridaParaCi Acao, Regex Padrao);

    private static readonly Regra[] DoProvedor =
    [
        new(CategoriaDaFalhaDeCi.LimiteDeMinutosOuCobranca, "O provedor recusou o job por cobrança ou limite de minutos da conta.", AcaoSugeridaParaCi.VerificarConta,
            Padrao("spending limit|account payments have failed|billing|included minutes|minutes quota|storage quota")),
        new(CategoriaDaFalhaDeCi.RunnerIndisponivel, "O runner sumiu ou foi desligado durante o job.", AcaoSugeridaParaCi.VerificarHost,
            Padrao("lost communication with the server|runner has received a shutdown signal|no runner matching|runner.{0,40}(offline|not found)")),
        new(CategoriaDaFalhaDeCi.LimiteDeRecursos, "O job passou do tempo máximo.", AcaoSugeridaParaCi.Investigar,
            Padrao("exceeded the maximum execution time"))
    ];

    private static readonly Regra[] DeRecursos =
    [
        new(CategoriaDaFalhaDeCi.LimiteDeRecursos, "O disco do runner encheu.", AcaoSugeridaParaCi.VerificarHost,
            Padrao("no space left on device|enospc|disk quota exceeded|there is not enough space on the disk")),
        new(CategoriaDaFalhaDeCi.LimiteDeRecursos, "Faltou memória no runner.", AcaoSugeridaParaCi.VerificarHost,
            Padrao(@"javascript heap out of memory|cannot allocate memory|out of memory: kill|exit code 137\b"))
    ];

    private static readonly Regra[] DeInfraestrutura =
    [
        new(CategoriaDaFalhaDeCi.Infraestrutura, "O Docker do runner não respondeu ou recusou a imagem.", AcaoSugeridaParaCi.Revalidar,
            Padrao("cannot connect to the docker daemon|toomanyrequests|error response from daemon.{0,80}(timeout|unavailable|rate limit)")),
        new(CategoriaDaFalhaDeCi.Infraestrutura, "Um pacote ou serviço externo não pôde ser baixado.", AcaoSugeridaParaCi.Revalidar,
            Padrao(@"\bnu1301\b|unable to load the service index|could not resolve host|temporary failure in name resolution|tls handshake timeout|npm err! (network|code e(conn|timedout|ai_again))")),
        new(CategoriaDaFalhaDeCi.Infraestrutura, "O runtime do host caiu, e não um teste.", AcaoSugeridaParaCi.Revalidar,
            Padrao("internal clr error|test host process crashed"))
    ];

    private static readonly Regra[] DeCodigo =
    [
        new(CategoriaDaFalhaDeCi.ErroNoCodigoOuTeste, "A compilação falhou.", AcaoSugeridaParaCi.Corrigir,
            Padrao(@"\berror (cs|fs|bc|ts|msb|ca|ide|nu11)\d+\b|failed to solve: process|npm err! code elifecycle")),
        new(CategoriaDaFalhaDeCi.ErroNoCodigoOuTeste, "Há teste reprovado.", AcaoSugeridaParaCi.Corrigir,
            Padrao(@"\[fail\]|failed!\s+-\s+failed:|com falha!\s+.\s+com falha:|\btests?\s+[1-9]\d* failed\b|^\s*[1-9]\d* failed\b|assertionerror|error: expect\(|^\s*fail\s+\S+\.(test|spec)\.|^\s*--- fail:"))
    ];

    public static DiagnosticoDoJobDeCiDto Classificar(ExecucaoDeCiDto execucao, JobDeCiDto job, IReadOnlyList<string>? anotacoes,
        LogDeJobDeCiDto? log)
    {
        ArgumentNullException.ThrowIfNull(execucao);
        ArgumentNullException.ThrowIfNull(job);
        var evidencias = new List<EvidenciaDeCiDto>();
        if (job.Etapas.FirstOrDefault(e => e.Estado is EstadoDaExecucao.Falha or EstadoDaExecucao.Expirada) is { } etapa)
            evidencias.Add(new(TipoDeEvidenciaDeCi.EtapaComFalha, $"etapa {etapa.Numero}: {Curto(etapa.Nome)}", job.UrlOficial, job.IdDoJob, etapa.Numero));

        var naoComecou = job.Etapas.Count == 0;
        foreach (var regra in DoProvedor.Where(r => naoComecou || r.Categoria != CategoriaDaFalhaDeCi.LimiteDeMinutosOuCobranca))
            if (anotacoes?.FirstOrDefault(a => Casa(regra, a)) is { } anotacao)
                return Pronto(regra, naoComecou ? ConfiancaDoDiagnosticoDeCi.Alta : ConfiancaDoDiagnosticoDeCi.Media, [.. evidencias, Anotacao(anotacao)]);
        if (job.Estado == EstadoDaExecucao.Expirada)
            return Pronto(DoProvedor[2], ConfiancaDoDiagnosticoDeCi.Alta,
                [.. evidencias, new(TipoDeEvidenciaDeCi.RespostaDoProvedor, "job encerrado pelo provedor por tempo", job.UrlOficial, job.IdDoJob)]);

        if (log?.Trecho is not { } texto)
            return Montar(CategoriaDaFalhaDeCi.LogsInacessiveis, "O job falhou, e o log dele não pôde ser lido.", AcaoSugeridaParaCi.Investigar,
                ConfiancaDoDiagnosticoDeCi.Baixa,
                [.. evidencias, new(TipoDeEvidenciaDeCi.RespostaDoProvedor, $"log: {log?.Disponibilidade ?? DisponibilidadeDoLogDeCi.Indisponivel}", job.UrlOficial, job.IdDoJob)],
                "Sem o log, não dá para dizer a causa.", null);

        var linhas = texto.Texto.Split('\n').Select(SemHorario).ToArray();
        var recurso = Achar(DeRecursos, linhas);
        var infra = Achar(DeInfraestrutura, linhas);
        var codigo = Achar(DeCodigo, linhas);
        // Disco e memória derrubam compilação e testes: com o sinal deles, os erros do código são consequência provável.
        if (recurso is { } r) return DoLog(r, ConfiancaDoDiagnosticoDeCi.Media, codigo is null ? null : "Também há erro de compilação ou teste, que pode ser consequência.");
        if (codigo is { } c)
            return infra is null ? DoLog(c, ConfiancaDoDiagnosticoDeCi.Alta, null)
                : DoLog(c, ConfiancaDoDiagnosticoDeCi.Baixa, "Também há sinal de falha de infraestrutura no mesmo log; a causa pode ser ela.");
        if (infra is { } i) return DoLog(i, ConfiancaDoDiagnosticoDeCi.Media, null);
        return Montar(CategoriaDaFalhaDeCi.Indeterminada, "Não é possível classificar esta falha com o que foi lido.", AcaoSugeridaParaCi.Investigar,
            ConfiancaDoDiagnosticoDeCi.Baixa, evidencias, texto.Truncado ? "Só o final do log foi lido, e nada conhecido aparece nele."
                : "Nada conhecido aparece no log.", Trecho(linhas, linhas.Length - 1));

        DiagnosticoDoJobDeCiDto DoLog((Regra Regra, int Linha) achado, ConfiancaDoDiagnosticoDeCi confianca, string? limitacao) =>
            Montar(achado.Regra.Categoria, achado.Regra.Causa, achado.Regra.Acao, confianca,
                [.. evidencias, new(TipoDeEvidenciaDeCi.TrechoDeLog, Curto(linhas[achado.Linha]), job.UrlOficial, job.IdDoJob)], limitacao,
                Trecho(linhas, achado.Linha));

        DiagnosticoDoJobDeCiDto Pronto(Regra regra, ConfiancaDoDiagnosticoDeCi confianca, IReadOnlyList<EvidenciaDeCiDto> provas) =>
            Montar(regra.Categoria, regra.Causa, regra.Acao, confianca, provas, null, null);

        EvidenciaDeCiDto Anotacao(string mensagem) => new(TipoDeEvidenciaDeCi.AnotacaoDoProvedor, Curto(mensagem), job.UrlOficial, job.IdDoJob);

        DiagnosticoDoJobDeCiDto Montar(CategoriaDaFalhaDeCi categoria, string causa, AcaoSugeridaParaCi acao, ConfiancaDoDiagnosticoDeCi confianca,
            IReadOnlyList<EvidenciaDeCiDto> provas, string? limitacao, TrechoDeLogDeCi? trecho) => new()
        {
            Falha = MatrizDeFalhasDeCi.Classificar(categoria, execucao, provas),
            IdDoJob = job.IdDoJob, NomeDoJob = Curto(job.Nome), UrlOficial = job.UrlOficial, ConcluidoEm = job.ConcluidoEm,
            Causa = causa, Confianca = confianca, Acao = acao, Limitacao = limitacao, Trecho = trecho
        };
    }

    // Job na fila do provedor sem runner além do limite da política.
    public static DiagnosticoDoJobDeCiDto SemRunner(ExecucaoDeCiDto execucao, JobDeCiDto job, TimeSpan espera) => new()
    {
        Falha = MatrizDeFalhasDeCi.Classificar(CategoriaDaFalhaDeCi.RunnerIndisponivel, execucao,
            [new(TipoDeEvidenciaDeCi.TempoSemRunner, $"sem runner há {(int)espera.TotalMinutes} min", job.UrlOficial, job.IdDoJob)]),
        IdDoJob = job.IdDoJob, NomeDoJob = Curto(job.Nome), UrlOficial = job.UrlOficial,
        Causa = "Nenhum runner pegou o job.", Confianca = ConfiancaDoDiagnosticoDeCi.Alta, Acao = AcaoSugeridaParaCi.VerificarHost
    };

    private static (Regra Regra, int Linha)? Achar(IEnumerable<Regra> regras, string[] linhas)
    {
        foreach (var regra in regras)
            if (Array.FindIndex(linhas, l => Casa(regra, l)) is >= 0 and var indice) return (regra, indice);
        return null;
    }

    // Linha enorme não é mensagem de ferramenta: só o começo é conferido.
    private static bool Casa(Regra regra, string texto) => regra.Padrao.IsMatch(texto.Length > 2000 ? texto[..2000] : texto);

    private static TrechoDeLogDeCi Trecho(string[] linhas, int foco)
    {
        var inicio = Math.Max(0, Math.Min(foco - 5, linhas.Length - LinhasDoTrecho));
        // Do foco para a frente; se não couber, corta o fim, e não a linha que sustenta a causa.
        var escolhidas = new List<string>();
        var bytes = 0;
        foreach (var linha in linhas.Skip(inicio).Take(LinhasDoTrecho))
        {
            var curta = linha.Length > 400 ? linha[..400] + "…" : linha;
            bytes += System.Text.Encoding.UTF8.GetByteCount(curta) + 1;
            if (bytes > BytesDoTrecho) break;
            escolhidas.Add(curta);
        }
        return SanitizacaoDeTextoDeCi.Sanitizar(string.Join('\n', escolhidas), BytesDoTrecho);
    }

    private static string Curto(string texto)
    {
        var limpo = SanitizacaoDeTextoDeCi.Sanitizar(texto.ReplaceLineEndings(" "), 1024).Texto.Trim();
        return limpo.Length == 0 ? "(sem texto)" : limpo.Length > TamanhoDaDescricao ? limpo[..TamanhoDaDescricao] + "…" : limpo;
    }

    // O provedor põe o horário no começo de cada linha.
    private static string SemHorario(string linha) => Horario.Replace(linha, "");

    private static readonly Regex Horario = new(@"^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}\.\d+Z ?", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking,
        TimeSpan.FromSeconds(1));

    private static Regex Padrao(string padrao) => new(padrao, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking,
        TimeSpan.FromSeconds(1));
}
