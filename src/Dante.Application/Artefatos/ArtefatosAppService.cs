using System.Security.Cryptography;
using System.Text;
using Dante.Application.Execucoes;
using Dante.Domain.Artefatos;
using Dante.Domain.Execucoes;

namespace Dante.Application.Artefatos;

public sealed class ArtefatosAppService(
    IFilaDeTrabalho fila,
    IExecucaoRepository execucoes,
    IEtapaDaExecucaoRepository etapas,
    ISessaoDeAgenteRepository sessoes,
    IArtefatoRepository artefatos,
    IConteudoDeArtefatos conteudos,
    IUnitOfWorkDaOrquestracao unidade) : IArtefatosAppService
{
    public const string NaoEncontrado = "Artefato não encontrado.";
    public const string ExecucaoNaoEncontrada = "Execução não encontrada.";
    public const string ConteudoAlterado =
        "O conteúdo guardado deste artefato não confere com o SHA-256 registrado; a leitura foi recusada.";
    public const string ConteudoAusente = "O conteúdo deste artefato não está mais no host.";
    public const int MaximoDeLinhasNaComparacao = 400;
    // Comparação por LCS de linhas: acima disto (linhas de um × linhas do outro), é recusada em vez de ocupar o Worker.
    public const long MaximoDeCelulasNaComparacao = 4_000_000;
    // O conteúdo sem referência só é apagado depois deste prazo: a entrega grava o arquivo antes da linha.
    public static readonly TimeSpan CarenciaDoConteudo = TimeSpan.FromDays(1);

    public const string PosseDeOutraEtapa = "A posse do trabalho não é desta etapa; o artefato não é aceito.";
    public const string SessaoNaoVinculada = "A sessão não está vinculada a esta etapa.";

    public async Task<ArtefatoEntregueDto> EntregarSobPosseAsync(PosseDoTrabalho posse, Guid idEtapa, long numeroDaSessao,
        string nome, byte[] conteudo, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(posse);
        ArgumentNullException.ThrowIfNull(conteudo);
        nome = nome?.Trim() ?? "";
        if (Recusa(nome, conteudo) is { } recusa) throw new ArgumentException("Artefato recusado: " + recusa);
        var sha = Convert.ToHexStringLower(SHA256.HashData(conteudo));
        ArtefatoEntregueDto? entregue = null;
        // Reservado do disco ao commit: a limpeza do mesmo hash espera, e depois vê a linha nova (nunca apaga o arquivo que
        // esta entrega gravou ou reaproveitou).
        await using var reserva = await conteudos.ReservarAsync(sha, cancellationToken);
        await fila.GravarComPosseAsync(posse, async token =>
        {
            // Tudo conferido antes de tocar no disco: posse perdida (recusada pela fila antes daqui), trabalho de outra
            // etapa, sessão errada ou etapa fora de execução não deixam arquivo nem linha.
            var etapa = await etapas.ObterPorIdAsync(idEtapa, token) ??
                throw new InvalidOperationException("A etapa não existe.");
            var trabalho = await fila.ObterPorIdAsync(posse.IdTrabalho, token);
            if (trabalho is null || trabalho.IdExecucao != etapa.IdExecucao || (trabalho.IdEtapa is { } daPosse && daPosse != etapa.Id))
                throw new InvalidOperationException(PosseDeOutraEtapa);
            var execucao = await execucoes.ObterPorIdAsync(etapa.IdExecucao, token) ??
                throw new InvalidOperationException(ExecucaoNaoEncontrada);
            // Só a sessão vinculada sob posse a esta etapa (#305), do mesmo dono e canal da execução.
            var sessao = await sessoes.ObterPorNumeroAsync(numeroDaSessao, token);
            if (sessao is null || sessao.Canal != execucao.Canal || sessao.IdDoDono != execucao.IdDoUsuarioNoCanal ||
                etapa.IdSessaoDeAgente != sessao.Id)
                throw new InvalidOperationException(SessaoNaoVinculada);
            var ultima = await artefatos.ObterUltimaAsync(execucao.Id, nome, token);
            var nova = Artefato.Entregar(execucao, etapa, etapa.IdSessaoDeAgente, numeroDaSessao, sessao.Id, nome,
                conteudo.LongLength, sha, ultima, fila.Agora);
            // O conteúdo vai ao disco antes da linha, na mesma posse: a linha só existe com o conteúdo durável. Na entrega
            // repetida, a gravação repara um conteúdo alterado no disco e renova a data do arquivo reaproveitado.
            await conteudos.GravarAsync(sha, conteudo, token);
            if (nova is null)
            {
                entregue = new(execucao.Codigo, nome, ultima!.NumeroDaVersao, sha, conteudo.LongLength, false);
                return;
            }
            await artefatos.AdicionarAsync(nova, token);
            await unidade.SalvarAlteracoesAsync(token);
            entregue = new(execucao.Codigo, nome, nova.NumeroDaVersao, sha, conteudo.LongLength, true);
        }, null, cancellationToken: cancellationToken);
        return entregue!;
    }

    // Por que a entrega é recusada antes de qualquer gravação, ou nulo: a forma e o tipo do nome e a credencial nele (domínio),
    // o nome de arquivo protegido do host (AD-29, a mesma regra do envio pelo Telegram, para nada ser guardado com um nome que
    // depois não sai) e o conteúdo (tipo, tamanho, UTF-8 e credencial). A mensagem nunca repete o nome nem o conteúdo.
    public static string? Recusa(string nome, ReadOnlySpan<byte> conteudo)
    {
        if (Artefato.RecusaDoNome(nome) is { } doNome) return doNome;
        if (CaminhosProtegidos.Parece(nome)) return "nome protegido (credenciais ou configuração); escolha outro nome.";
        return TiposDeArtefato.Recusa(nome, conteudo);
    }

    public async Task<IReadOnlyList<ArtefatoDto>> ListarAsync(ProprietarioDaExecucao dono, string codigoDaExecucao,
        CancellationToken cancellationToken = default)
    {
        var execucao = await ExecucaoDoDonoAsync(dono, codigoDaExecucao, cancellationToken);
        var todas = await artefatos.ListarDaExecucaoAsync(execucao.Id, cancellationToken);
        return todas.Where(a => DoDono(dono, a)).GroupBy(a => a.Nome, StringComparer.Ordinal)
            .Select(g => g.MaxBy(a => a.NumeroDaVersao)!).OrderBy(a => a.Nome, StringComparer.Ordinal)
            .Select(a => Dto(execucao, a)).ToArray();
    }

    public async Task<IReadOnlyList<ArtefatoDto>> ListarVersoesAsync(ProprietarioDaExecucao dono, string codigoDaExecucao,
        string nome, CancellationToken cancellationToken = default)
    {
        var execucao = await ExecucaoDoDonoAsync(dono, codigoDaExecucao, cancellationToken);
        var versoes = (await artefatos.ListarDaExecucaoAsync(execucao.Id, cancellationToken))
            .Where(a => DoDono(dono, a) && string.Equals(a.Nome, nome?.Trim(), StringComparison.Ordinal))
            .OrderBy(a => a.NumeroDaVersao).Select(a => Dto(execucao, a)).ToArray();
        return versoes.Length == 0 ? throw new InvalidOperationException(NaoEncontrado) : versoes;
    }

    public async Task<ConteudoDoArtefatoDto> LerAsync(ProprietarioDaExecucao dono, string codigoDaExecucao, string nome,
        int? versao, CancellationToken cancellationToken = default)
    {
        var execucao = await ExecucaoDoDonoAsync(dono, codigoDaExecucao, cancellationToken);
        return await LerAsync(dono, execucao, nome, versao, cancellationToken);
    }

    public async Task<ComparacaoDeArtefatoDto> CompararAsync(ProprietarioDaExecucao dono, string codigoDaExecucao, string nome,
        int de, int para, CancellationToken cancellationToken = default)
    {
        var execucao = await ExecucaoDoDonoAsync(dono, codigoDaExecucao, cancellationToken);
        var antes = await LerAsync(dono, execucao, nome, de, cancellationToken);
        var depois = await LerAsync(dono, execucao, nome, para, cancellationToken);
        var (linhas, iguais, cortada) = Comparar(Linhas(antes.Conteudo), Linhas(depois.Conteudo));
        return new(antes.Artefato, depois.Artefato, linhas, iguais, antes.Artefato.Sha256 == depois.Artefato.Sha256, cortada);
    }

    public async Task<LimpezaDeArtefatosDto> LimparAsync(ProprietarioDaExecucao dono, DateTimeOffset anteriorA, bool aplicar,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(dono);
        // Só versões de execuções encerradas antes de anteriorA (o repositório filtra), de cada identidade ligada ao dono. A
        // prévia e a confirmação usam exatamente esta seleção.
        var versoes = new List<Artefato>();
        foreach (var identidade in dono.Identidades)
            versoes.AddRange(await artefatos.ListarParaLimpezaAsync(identidade.Canal, identidade.IdDoUsuario, anteriorA,
                cancellationToken));
        var candidatos = await conteudos.ListarAnterioresAAsync(fila.Agora - CarenciaDoConteudo, cancellationToken);
        if (!aplicar)
        {
            // Sem aplicar: os conteúdos antigos que nenhuma versão referenciaria depois de remover as listadas.
            var restantes = await artefatos.HashesEmUsoAsync(candidatos, versoes.Select(v => v.Id).ToArray(), cancellationToken);
            return new(versoes.Count, candidatos.Count(h => !restantes.Contains(h)), false);
        }
        foreach (var versao in versoes) artefatos.Remover(versao);
        if (versoes.Count > 0) await unidade.SalvarAlteracoesAsync(cancellationToken);
        var apagados = 0;
        foreach (var hash in candidatos)
        {
            // Sob a reserva do hash: uma entrega do mesmo conteúdo em curso termina (com a linha gravada) antes desta
            // conferência, ou só começa depois da remoção e grava o arquivo de novo.
            await using var reserva = await conteudos.ReservarAsync(hash, cancellationToken);
            if ((await artefatos.HashesEmUsoAsync([hash], [], cancellationToken)).Count > 0) continue;
            if (await conteudos.ApagarAsync(hash, cancellationToken)) apagados++;
        }
        return new(versoes.Count, apagados, true);
    }

    private async Task<ConteudoDoArtefatoDto> LerAsync(ProprietarioDaExecucao dono, Execucao execucao, string nome, int? versao,
        CancellationToken cancellationToken)
    {
        nome = nome?.Trim() ?? "";
        if (!Artefato.NomeValido(nome)) throw new InvalidOperationException(NaoEncontrado);
        var artefato = versao is { } numero
            ? await artefatos.ObterVersaoAsync(execucao.Id, nome, numero, cancellationToken)
            : await artefatos.ObterUltimaAsync(execucao.Id, nome, cancellationToken);
        if (artefato is null || !DoDono(dono, artefato)) throw new InvalidOperationException(NaoEncontrado);
        byte[]? bytes;
        // Link no lugar do conteúdo, ou troca durante a leitura, é conteúdo alterado.
        try { bytes = await conteudos.LerAsync(artefato.Sha256, artefato.Tamanho, cancellationToken); }
        catch (InvalidOperationException) { throw new InvalidOperationException(ConteudoAlterado); }
        if (bytes is null) throw new InvalidOperationException(ConteudoAusente);
        if (bytes.LongLength != artefato.Tamanho ||
            !CryptographicOperations.FixedTimeEquals(SHA256.HashData(bytes), Convert.FromHexString(artefato.Sha256)))
            throw new InvalidOperationException(ConteudoAlterado);
        return new(Dto(execucao, artefato), bytes);
    }

    // Execução de outro dono, ou código inválido, é tratada exatamente como inexistente.
    private async Task<Execucao> ExecucaoDoDonoAsync(ProprietarioDaExecucao dono, string codigoDaExecucao,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(dono);
        if (!Execucao.TentarInterpretarCodigo(codigoDaExecucao?.Trim(), out var numero, out var avulsa) || avulsa)
            throw new InvalidOperationException(ExecucaoNaoEncontrada);
        var execucao = await execucoes.ConsultarPorNumeroAsync(numero, cancellationToken);
        if (execucao is null || execucao.Tipo == TipoDeExecucao.Avulsa ||
            !dono.EDono(execucao.Canal, execucao.IdDoUsuarioNoCanal))
            throw new InvalidOperationException(ExecucaoNaoEncontrada);
        return execucao;
    }

    private static bool DoDono(ProprietarioDaExecucao dono, Artefato artefato) =>
        dono.EDono(artefato.CanalDoDono, artefato.IdDoDono);

    private static ArtefatoDto Dto(Execucao execucao, Artefato a) =>
        new(execucao.Codigo, a.Nome, a.NumeroDaVersao, a.TipoDeMidia, a.Tamanho, a.Sha256, a.NumeroDaSessao, a.CriadoEm);

    // Linhas do texto, com fins de linha normalizados. Só a quebra final é descartada: linhas vazias no fim são linhas.
    internal static string[] Linhas(byte[] conteudo)
    {
        var texto = Encoding.UTF8.GetString(conteudo).ReplaceLineEndings("\n");
        if (texto.Length == 0) return [];
        if (texto.EndsWith('\n')) texto = texto[..^1];
        return texto.Split('\n');
    }

    public const int ContextoDaComparacao = 3;

    // Diferença por linhas (maior subsequência comum), na ordem do texto. A igualdade é decidida sobre a diferença inteira,
    // antes de qualquer corte. Só as linhas alteradas e até ContextoDaComparacao linhas iguais em volta de cada alteração são
    // mostradas; cada trecho igual omitido vira uma linha "@ N linha(s) iguais", para nenhuma diferença ficar escondida atrás
    // de um bloco grande de linhas iguais. O corte em MaximoDeLinhasNaComparacao vem por último.
    internal static (IReadOnlyList<string> Linhas, bool Iguais, bool Cortada) Comparar(string[] antes, string[] depois)
    {
        if ((long)antes.Length * depois.Length > MaximoDeCelulasNaComparacao)
            throw new InvalidOperationException("Os textos são grandes demais para comparar aqui; envie as duas versões.");
        var n = antes.Length;
        var m = depois.Length;
        var tabela = new int[n + 1, m + 1];
        for (var i = n - 1; i >= 0; i--)
            for (var j = m - 1; j >= 0; j--)
                tabela[i, j] = antes[i] == depois[j] ? tabela[i + 1, j + 1] + 1 : Math.Max(tabela[i + 1, j], tabela[i, j + 1]);
        var diferenca = new List<string>();
        int a = 0, b = 0;
        while (a < n || b < m)
        {
            if (a < n && b < m && antes[a] == depois[b])
            {
                diferenca.Add("  " + antes[a]);
                a++;
                b++;
            }
            else if (a < n && (b == m || tabela[a + 1, b] >= tabela[a, b + 1])) diferenca.Add("- " + antes[a++]);
            else diferenca.Add("+ " + depois[b++]);
        }
        var alterada = diferenca.Select(l => !l.StartsWith("  ", StringComparison.Ordinal)).ToArray();
        var iguais = !alterada.Any(x => x);
        // Linhas iguais perto de uma alteração ficam; as demais viram o marcador do trecho omitido.
        var visivel = new bool[diferenca.Count];
        for (var i = 0; i < diferenca.Count; i++)
            if (alterada[i])
                for (var k = Math.Max(0, i - ContextoDaComparacao); k <= Math.Min(diferenca.Count - 1, i + ContextoDaComparacao); k++)
                    visivel[k] = true;
        var linhas = new List<string>();
        for (var i = 0; i < diferenca.Count;)
        {
            if (visivel[i])
            {
                linhas.Add(diferenca[i++]);
                continue;
            }
            var inicio = i;
            while (i < diferenca.Count && !visivel[i]) i++;
            linhas.Add($"@ {i - inicio} linha(s) iguais");
        }
        if (linhas.Count <= MaximoDeLinhasNaComparacao) return (linhas, iguais, false);
        return (linhas.Take(MaximoDeLinhasNaComparacao).ToArray(), iguais, true);
    }
}
