using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using Dante.Application.Execucoes;

namespace Dante.Infrastructure.Agentes.Sandbox;

// Configuração das áreas de trabalho (#414, AD-107), na seção SandboxDeSo:AreasDeTrabalho: Raiz, LimiteMiB e
// LimiteDeArquivos. Sem a seção, nenhuma área existe e a escrita sem repositório é recusada.
public sealed record OpcoesDasAreasDeTrabalho
{
    public required string Raiz { get; init; }
    public long LimiteDeBytes { get; init; } = 1024L * 1024 * 1024;
    public int LimiteDeArquivos { get; init; } = 10_000;

    // expostos: o que alguma sessão do sandbox vê do host (sistema, cache, bases de projeto). A raiz não fica sob nenhum
    // deles nem os contém: senão qualquer sessão leria as áreas e os estados pelo caminho original.
    public void Validar(string homeDoHost, string raizDoEstado, IEnumerable<string>? expostos = null)
    {
        if (string.IsNullOrWhiteSpace(Raiz) || !Path.IsPathFullyQualified(Raiz) || Path.GetFullPath(Raiz).TrimEnd('/') != Raiz)
            throw new ArgumentException("Raiz das áreas de trabalho: caminho absoluto e normalizado obrigatório.");
        if (Raiz.Count(c => c == '/') < 2 || CaminhosDoSandbox.Contem(Raiz, homeDoHost))
            throw new ArgumentException("A raiz das áreas de trabalho não pode ser um diretório de primeiro nível nem conter a home do host.");
        if (CaminhosDoSandbox.Contem(Raiz, raizDoEstado) || CaminhosDoSandbox.Contem(raizDoEstado, Raiz))
            throw new ArgumentException("A raiz das áreas de trabalho não pode se sobrepor ao estado do sandbox.");
        if (CaminhosDoSandbox.Sobreposto(Raiz, MontagemDoBubblewrap.SistemaDoHost.Concat(expostos ?? [])) is { } exposto)
            throw new ArgumentException($"A raiz das áreas de trabalho se sobrepõe a {exposto}, que o sandbox expõe a toda sessão.");
        if (LimiteDeBytes is < 1024L * 1024 or > 1024L * 1024 * 1024 * 1024)
            throw new ArgumentException("Limite de espaço da área de trabalho fora do intervalo 1 MiB–1 TiB.");
        if (LimiteDeArquivos is < 1 or > 1_000_000)
            throw new ArgumentException("Limite de arquivos da área de trabalho fora do intervalo 1–1.000.000.");
    }
}

// Sem áreas de trabalho compostas no host (o padrão, #414): toda operação recusa, e a escrita sem repositório não começa.
public sealed class AreasDeTrabalhoIndisponiveis : IAreasDeTrabalho
{
    public const string Recusa = "Áreas de trabalho não estão habilitadas neste Worker; a escrita sem repositório foi recusada.";

    public AreaDeTrabalhoDaExecucaoDto Preparar(Guid idExecucao, IReadOnlyList<Guid> entradas) => throw new InvalidOperationException(Recusa);
    public OcupacaoDaAreaDeTrabalho Ocupar(AreaDeTrabalhoDaExecucaoDto area) => throw new InvalidOperationException(Recusa);
    public bool ConfirmarContinuacao(Guid idExecucao) => throw new InvalidOperationException(Recusa);
}

// Áreas de trabalho das execuções sem repositório no disco do host (#414, AD-107): <raiz>/<id da execução>/ (0700) com
// area/ (o único diretório que o sandbox monta, gravável, em /trabalho) e estado (pronta, em-uso ou interrompida), fora do
// que o agente vê. <raiz>/<id>.trava é a trava da área: exclusiva enquanto uma escrita roda, compartilhada enquanto outra
// execução a lê como entrada ou alguém lê o estado. Uma área em-uso cuja trava ninguém segura com exclusividade é de uma
// escrita que não terminou: fica preservada e interrompida até o dono confirmar. Nada é apagado aqui, além do diretório
// de criação que nunca foi entregue (<raiz>/<id>.novo).
// A raiz fica fora de qualquer repositório (nenhum ancestral com .git), do workspace geral, das worktrees, do estado do
// sandbox e do sistema do host que o sandbox monta, conferido na construção e a cada preparo. Caminho com link recusa.
[System.Runtime.Versioning.SupportedOSPlatform("linux")]
public sealed partial class AreasDeTrabalhoDasExecucoes : IAreasDeTrabalho
{
    private const UnixFileMode SoDono = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
    private const string Pronta = "pronta", EmUso = "em-uso", Interrompida = "interrompida";
    private const string Ilegivel = "a área de trabalho tem um diretório ilegível; o uso não pode ser medido";

    private readonly OpcoesDasAreasDeTrabalho opcoes;
    private readonly string[] proibidos;
    private readonly Func<int, (int Modo, long Tamanho, long Alocado)> metadados;

    // proibidos: workspace geral, checkouts dos repositórios cadastrados, raiz das worktrees e o que mais o host não deixa
    // a área tocar, nos dois sentidos (a raiz não fica dentro deles nem os contém). O sistema do host montado pelo sandbox
    // entra sempre.
    public AreasDeTrabalhoDasExecucoes(OpcoesDasAreasDeTrabalho opcoes, IEnumerable<string> proibidos)
        : this(opcoes, proibidos, null)
    {
    }

    // metadados: statx de um descritor (tipo, tamanho lógico, alocação); os testes o trocam para simular sistemas de
    // arquivos que alocam blocos para diretórios.
    internal AreasDeTrabalhoDasExecucoes(OpcoesDasAreasDeTrabalho opcoes, IEnumerable<string> proibidos,
        Func<int, (int Modo, long Tamanho, long Alocado)>? metadados)
    {
        this.metadados = metadados ?? TipoETamanho;
        ArgumentNullException.ThrowIfNull(opcoes);
        ArgumentNullException.ThrowIfNull(proibidos);
        this.opcoes = opcoes;
        this.proibidos = [.. MontagemDoBubblewrap.SistemaDoHost, .. proibidos.Where(caminho => !string.IsNullOrWhiteSpace(caminho))];
        ConferirRaiz();
    }

    public string Raiz => opcoes.Raiz;

    // A criação é serializada pela trava exclusiva da área e atômica: o diretório nasce completo em <id>.novo e só então
    // vira <id>. Quem prepara depois, ou ao mesmo tempo, vê a área como está e nunca regrava o estado dela.
    public AreaDeTrabalhoDaExecucaoDto Preparar(Guid idExecucao, IReadOnlyList<Guid> recebidas)
    {
        ArgumentNullException.ThrowIfNull(recebidas);
        // Uma só leitura da coleção recebida: as conferências e os caminhos devolvidos vêm da mesma cópia.
        var entradas = recebidas.ToArray();
        if (idExecucao == Guid.Empty) throw new ArgumentException("Execução inválida para a área de trabalho.", nameof(idExecucao));
        ConferirRaiz();
        if (entradas.Contains(idExecucao))
            throw new InvalidOperationException("A área de trabalho da execução não pode ser entrada dela mesma.");
        if (entradas.Distinct().Count() != entradas.Length)
            throw new InvalidOperationException("Entrada repetida na área de trabalho.");
        Criar(idExecucao);
        var caminhos = entradas.Select(CaminhoDaEntrada).ToArray();
        var (estado, motivo) = Estado(idExecucao);
        return new AreaDeTrabalhoDaExecucaoDto(idExecucao, Area(idExecucao), estado, caminhos, motivo);
    }

    public OcupacaoDaAreaDeTrabalho Ocupar(AreaDeTrabalhoDaExecucaoDto area)
    {
        ArgumentNullException.ThrowIfNull(area);
        ConferirRaiz();
        if (area.Caminho != Area(area.IdExecucao)) throw new InvalidOperationException("Área de trabalho fora da raiz das áreas.");
        Existente(area.IdExecucao);
        var ids = area.Entradas.Select(IdDaArea).ToArray();
        if (ids.Contains(area.IdExecucao) || ids.Distinct().Count() != ids.Length)
            throw new InvalidOperationException("Entradas da área de trabalho repetidas ou iguais à própria área.");
        var trava = Travar(area.IdExecucao, exclusiva: true)
            ?? throw new InvalidOperationException("Área de trabalho em uso por outra sessão.");
        var leituras = new List<FileStream>();
        try
        {
            if (Ler(area.IdExecucao) != Pronta)
                throw new InvalidOperationException("A escrita interrompida na área de trabalho aguarda a confirmação do dono.");
            if (Medir(area.Caminho) is { } motivo) throw new InvalidOperationException(motivo);
            // Cada entrada fica segura só para leitura pela ocupação inteira: nenhuma escrita começa nela até o fim desta.
            foreach (var id in ids) leituras.Add(TravarEntrada(id));
            Gravar(area.IdExecucao, EmUso);
            // A ocupação guarda os caminhos derivados dos IDs travados, nunca a lista recebida: quem alterar depois a
            // coleção do pedido não muda o que o sandbox monta.
            var ocupada = area with { Caminho = Area(area.IdExecucao), Entradas = ids.Select(Area).ToArray() };
            return new OcupacaoNoDisco(this, ocupada, trava, leituras);
        }
        catch
        {
            foreach (var leitura in leituras) leitura.Dispose();
            trava.Dispose();
            throw;
        }
    }

    public bool ConfirmarContinuacao(Guid idExecucao)
    {
        ConferirRaiz();
        if (!Directory.Exists(Diretorio(idExecucao))) return false;
        Existente(idExecucao);
        using var trava = Travar(idExecucao, exclusiva: true);
        if (trava is null || Ler(idExecucao) == Pronta) return false;
        Gravar(idExecucao, Pronta);
        return true;
    }

    // Caminho de uma área sob a raiz configurada, no formato <raiz>/<32 hex>/area; o sandbox só monta caminhos assim.
    internal static bool CaminhoDeArea(string raiz, string caminho) =>
        Path.GetDirectoryName(caminho) is { } execucao && Path.GetFileName(caminho) == "area" &&
        Path.GetDirectoryName(execucao) == raiz.TrimEnd('/') && FormatoDoId().IsMatch(Path.GetFileName(execucao));

    // Primeiro caminho de outros que contém o caminho ou fica dentro dele.
    internal static string? Sobreposto(string caminho, IEnumerable<string> outros) => CaminhosDoSandbox.Sobreposto(caminho, outros);

    // Uso da área contado sem seguir link, mesmo com a área mudando durante a contagem: cada entrada é aberta pelo
    // descritor do diretório pai, sem resolver link nem atravessar montagem, e cada diretório é listado pelo próprio
    // descritor (getdents64). Os nomes são os bytes do diretório, nunca recodificados: um nome que não é UTF-8 é aberto
    // como está e conta como qualquer outro. Cada entrada (arquivo, diretório ou link) conta um arquivo; a raiz da área não.
    // O espaço tem dois tetos, ambos no limite: o tamanho lógico dos arquivos regulares e a alocação efetiva (stx_blocks)
    // de toda entrada e da própria raiz: um arquivo pré-alocado (fallocate com KEEP_SIZE) ocupa o disco com tamanho zero,
    // e um diretório com milhares de nomes longos ocupa blocos próprios com os filhos vazios; ambos contam pelo que alocam. Entrada que
    // sumiu no meio não conta; qualquer outra falha devolve motivo: o que não se mede não cabe no limite.
    // A memória da contagem não depende de quantos nomes um diretório tem: nenhum diretório é listado inteiro. Um único
    // buffer recebe um lote do getdents64, e cada entrada é contada assim que lida; um diretório com milhões de nomes para
    // no primeiro acima do limite. Por nível, só o descritor e a posição (d_off) da próxima entrada: ao voltar de um
    // subdiretório, o pai retoma por lseek dessa posição.
    internal string? Medir(string caminho)
    {
        // Em profundidade, com um descritor aberto por nível: nada é seguido nem reaberto pelo caminho.
        var pilha = new Stack<NivelDaMedicao>();
        try
        {
            var raiz = AbrirSemLinks(AtFdCwd, Nulo(System.Text.Encoding.UTF8.GetBytes(caminho)),
                ORdOnly | ODirectory | ONoFollow | OCloExec, SemLinks);
            if (raiz < 0) return Ilegivel;
            pilha.Push(new NivelDaMedicao(raiz));
            // A própria raiz (/trabalho) aloca blocos para os nomes que guarda, mesmo com os filhos vazios: entra no teto de
            // espaço, mas não é um arquivo da área.
            var (modoDaRaiz, _, alocadoDaRaiz) = metadados(raiz);
            if ((modoDaRaiz & Tipo) != TipoDiretorio) return Ilegivel;
            long bytes = 0, alocados = alocadoDaRaiz, arquivos = 0;
            if (alocados > opcoes.LimiteDeBytes) return AcimaDoEspaco();
            var lote = new byte[32 * 1024];
            var nome = new byte[MaiorNome + 1];
            int lidos = 0, posicao = 0;
            NivelDaMedicao? doLote = null;
            while (pilha.TryPeek(out var nivel))
            {
                if (!ReferenceEquals(doLote, nivel) || posicao >= lidos)
                {
                    // O lote é de outro nível (voltou de um subdiretório ou desceu a um novo): retoma da posição guardada.
                    if (!ReferenceEquals(doLote, nivel) && lseek(nivel.Fd, nivel.Posicao, SeekSet) < 0) return Ilegivel;
                    doLote = nivel;
                    posicao = 0;
                    lidos = (int)syscall(Getdents64, nivel.Fd, lote, (nuint)lote.Length);
                    // ENOENT: o diretório foi removido depois de aberto (e o que havia nele também); sumiu no meio, nada a contar.
                    if (lidos < 0 && Marshal.GetLastPInvokeError() != Enoent) return Ilegivel;
                    if (lidos <= 0)
                    {
                        pilha.Pop();
                        Fechar(nivel.Fd);
                        doLote = null;
                        continue;
                    }
                }
                // linux_dirent64: d_ino (8), d_off (8), d_reclen (2), d_type (1), d_name (terminado em nulo).
                var tamanhoDaEntrada = BinaryPrimitives.ReadUInt16LittleEndian(lote.AsSpan(posicao + 16));
                if (tamanhoDaEntrada < 20 || posicao + tamanhoDaEntrada > lidos) return Ilegivel;
                var nomeLido = lote.AsSpan(posicao + 19, tamanhoDaEntrada - 19);
                nivel.Posicao = BinaryPrimitives.ReadInt64LittleEndian(lote.AsSpan(posicao + 8));
                posicao += tamanhoDaEntrada;
                var fimDoNome = nomeLido.IndexOf((byte)0);
                if (fimDoNome <= 0 || fimDoNome > MaiorNome) return Ilegivel;
                nomeLido = nomeLido[..fimDoNome];
                if (nomeLido.SequenceEqual(Ponto.AsSpan(0, 1)) || nomeLido.SequenceEqual(PontoPonto)) continue;
                nomeLido.CopyTo(nome);
                nome[fimDoNome] = 0;
                var fd = AbrirSemLinks(nivel.Fd, nome, OPath | ONoFollow | OCloExec, SemLinksNemMontagem);
                if (fd == -Enoent) continue;
                if (fd < 0) return Ilegivel;
                try
                {
                    var (modo, tamanho, alocado) = metadados(fd);
                    if (++arquivos > opcoes.LimiteDeArquivos)
                        return $"a área de trabalho passou do limite de {opcoes.LimiteDeArquivos} arquivos";
                    if ((alocados += alocado) > opcoes.LimiteDeBytes) return AcimaDoEspaco();
                    if ((modo & Tipo) == TipoDiretorio)
                    {
                        // O próprio diretório já aberto, reaberto para leitura por "." relativo ao descritor: nenhum nome é
                        // resolvido de novo, nem link, nem montagem.
                        var leitura = AbrirSemLinks(fd, Ponto, ORdOnly | ODirectory | ONoFollow | OCloExec, SemLinksNemMontagem);
                        // Removido depois de aberto: sumiu no meio, sem nada dentro para contar.
                        if (leitura == -Enoent) continue;
                        if (leitura < 0) return Ilegivel;
                        pilha.Push(new NivelDaMedicao(leitura));
                    }
                    else if ((modo & Tipo) == Regular && (bytes += tamanho) > opcoes.LimiteDeBytes)
                        return AcimaDoEspaco();
                }
                finally
                {
                    Fechar(fd);
                }
            }
            return null;
        }
        catch (Exception)
        {
            // Inclusive falta de memória: o que não se mede não cabe no limite, e a escrita não segue sem medida.
            return Ilegivel;
        }
        finally
        {
            while (pilha.TryPop(out var nivel)) Fechar(nivel.Fd);
        }
    }

    // Um diretório em contagem: o descritor de leitura e a posição (d_off) da próxima entrada a ler.
    private sealed class NivelDaMedicao(int fd)
    {
        public int Fd { get; } = fd;
        public long Posicao { get; set; }
    }

    private const int MaiorNome = 255; // NAME_MAX do Linux

    private string AcimaDoEspaco() =>
        $"a área de trabalho passou do limite de espaço ({opcoes.LimiteDeBytes / (1024 * 1024)} MiB)";

    private static byte[] Nulo(byte[] nome)
    {
        var comNulo = new byte[nome.Length + 1];
        nome.CopyTo(comNulo, 0);
        return comNulo;
    }

    private (EstadoDaAreaDeTrabalho, string?) Estado(Guid idExecucao)
    {
        Existente(idExecucao);
        // Compartilhada: quem só lê o estado não impede outra leitura, e a escrita em curso (exclusiva) aparece em uso.
        using var trava = Travar(idExecucao, exclusiva: false);
        if (trava is null) return (EstadoDaAreaDeTrabalho.EmUso, null);
        if (Ler(idExecucao) != Pronta) return (EstadoDaAreaDeTrabalho.Interrompida, null);
        return Medir(Area(idExecucao)) is { } motivo ? (EstadoDaAreaDeTrabalho.AcimaDoLimite, motivo) : (EstadoDaAreaDeTrabalho.Pronta, null);
    }

    private string CaminhoDaEntrada(Guid idEntrada)
    {
        if (!Directory.Exists(Diretorio(idEntrada)))
            throw new InvalidOperationException("Entrada declarada sem área de trabalho.");
        if (Estado(idEntrada).Item1 != EstadoDaAreaDeTrabalho.Pronta)
            throw new InvalidOperationException("Entrada declarada em uso, interrompida ou acima do limite; nada foi montado.");
        return Area(idEntrada);
    }

    // Trava de leitura de uma entrada, conferida pronta e dentro do limite já sob a trava.
    private FileStream TravarEntrada(Guid idEntrada)
    {
        if (!Directory.Exists(Diretorio(idEntrada)))
            throw new InvalidOperationException("Entrada declarada sem área de trabalho.");
        Existente(idEntrada);
        var leitura = Travar(idEntrada, exclusiva: false)
            ?? throw new InvalidOperationException("Entrada declarada em uso por uma escrita; nada foi montado.");
        try
        {
            if (Ler(idEntrada) != Pronta || Medir(Area(idEntrada)) is not null)
                throw new InvalidOperationException("Entrada declarada interrompida ou acima do limite; nada foi montado.");
            return leitura;
        }
        catch
        {
            leitura.Dispose();
            throw;
        }
    }

    // Cria <raiz>/<id> completo sob a trava exclusiva, ou nada. Sem a trava e sem a área, outro preparo está criando.
    private void Criar(Guid idExecucao)
    {
        var diretorio = Diretorio(idExecucao);
        if (Directory.Exists(diretorio) || new FileInfo(diretorio).LinkTarget is not null) return;
        using var trava = Travar(idExecucao, exclusiva: true);
        if (trava is null)
        {
            if (Directory.Exists(diretorio)) return;
            throw new InvalidOperationException("A área de trabalho da execução está sendo criada por outra sessão; tente de novo.");
        }
        // Revalidado sob a trava: quem chegou antes já criou, e a área como está não é tocada.
        if (Directory.Exists(diretorio) || new FileInfo(diretorio).Exists || new FileInfo(diretorio).LinkTarget is not null) return;
        var novo = diretorio + ".novo";
        // Um .novo só sobra de uma criação que caiu antes do rename: nunca foi entregue a ninguém.
        if (Directory.Exists(novo) || new FileInfo(novo).Exists || new FileInfo(novo).LinkTarget is not null)
            EstadoDoSandbox.RemoverSemSeguirLinks(novo);
        Directory.CreateDirectory(novo, SoDono);
        Directory.CreateDirectory(Path.Combine(novo, "area"), SoDono);
        EstadoDoSandbox.Escrever(Path.Combine(novo, "estado"), Pronta + "\n");
        Directory.Move(novo, diretorio);
    }

    private Guid IdDaArea(string caminho) =>
        CaminhoDeArea(opcoes.Raiz, caminho) && Guid.TryParseExact(Path.GetFileName(Path.GetDirectoryName(caminho)), "N", out var id)
            ? id : throw new InvalidOperationException("Entrada fora da raiz das áreas de trabalho.");

    private string Diretorio(Guid idExecucao) => Path.Combine(opcoes.Raiz, idExecucao.ToString("N"));
    private string Area(Guid idExecucao) => Path.Combine(Diretorio(idExecucao), "area");

    // Diretório, área e estado reais, sem link: o agente só alcança area/, mas nada aqui segue o que estiver no caminho.
    private void Existente(Guid idExecucao)
    {
        try
        {
            CaminhosDoSandbox.DiretorioReal(Diretorio(idExecucao), "Área de trabalho");
            CaminhosDoSandbox.DiretorioReal(Area(idExecucao), "Área de trabalho");
        }
        catch (AgentProcessStartException falha)
        {
            throw new InvalidOperationException(falha.Message, falha);
        }
        var estado = new FileInfo(Path.Combine(Diretorio(idExecucao), "estado"));
        if (!estado.Exists || estado.LinkTarget is not null)
            throw new InvalidOperationException("Área de trabalho sem estado legível; nada foi montado.");
    }

    // Exclusiva (flock LOCK_EX) ou compartilhada (LOCK_SH), sem esperar. Nulo: alguém segura uma trava incompatível.
    private FileStream? Travar(Guid idExecucao, bool exclusiva)
    {
        var caminho = Path.Combine(opcoes.Raiz, idExecucao.ToString("N") + ".trava");
        if (new FileInfo(caminho).LinkTarget is not null) throw new InvalidOperationException("Trava da área de trabalho é um link.");
        try
        {
            return new FileStream(caminho, new FileStreamOptions
            {
                Mode = FileMode.OpenOrCreate, Access = exclusiva ? FileAccess.ReadWrite : FileAccess.Read,
                Share = exclusiva ? FileShare.None : FileShare.Read,
                UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite
            });
        }
        catch (IOException)
        {
            return null;
        }
    }

    // Valor desconhecido conta como interrompida: na dúvida, só o dono libera.
    private string Ler(Guid idExecucao)
    {
        var valor = File.ReadAllText(Path.Combine(Diretorio(idExecucao), "estado")).Trim();
        return valor is Pronta or EmUso ? valor : Interrompida;
    }

    private void Gravar(Guid idExecucao, string valor)
    {
        var temporario = Path.Combine(Diretorio(idExecucao), "estado.novo");
        File.Delete(temporario);
        EstadoDoSandbox.Escrever(temporario, valor + "\n");
        File.Move(temporario, Path.Combine(Diretorio(idExecucao), "estado"), overwrite: true);
    }

    private void ConferirRaiz()
    {
        var raiz = opcoes.Raiz;
        if (!Path.IsPathFullyQualified(raiz) || Path.GetFullPath(raiz).TrimEnd('/') != raiz)
            throw new InvalidOperationException("Raiz das áreas de trabalho inválida.");
        var real = CaminhosDoSandbox.CaminhoResolvido(raiz)
            ?? throw new InvalidOperationException("Raiz das áreas de trabalho ilegível.");
        foreach (var proibido in proibidos)
            foreach (var outro in new[] { proibido, CaminhosDoSandbox.CaminhoResolvido(proibido) }.OfType<string>())
                if (Sobreposto(raiz, [outro]) is not null || Sobreposto(real, [outro]) is not null)
                    throw new InvalidOperationException(
                        "A raiz das áreas de trabalho se sobrepõe a um repositório, ao workspace geral, às worktrees ou ao " +
                        "sistema do host que o sandbox expõe.");
        for (var ancestral = real; ancestral is not null; ancestral = Path.GetDirectoryName(ancestral))
        {
            var git = Path.Combine(ancestral, ".git");
            if (Directory.Exists(git) || File.Exists(git))
                throw new InvalidOperationException("A raiz das áreas de trabalho fica dentro de um repositório Git.");
        }
        var pai = Path.GetDirectoryName(raiz) ?? throw new InvalidOperationException("Raiz das áreas de trabalho inválida.");
        try
        {
            CaminhosDoSandbox.SemLinks(pai, "Raiz das áreas de trabalho");
            Directory.CreateDirectory(raiz, SoDono);
            CaminhosDoSandbox.DiretorioReal(raiz, "Raiz das áreas de trabalho");
        }
        catch (AgentProcessStartException falha)
        {
            throw new InvalidOperationException(falha.Message, falha);
        }
        if ((new DirectoryInfo(raiz).UnixFileMode & ~SoDono) != 0) File.SetUnixFileMode(raiz, SoDono);
    }

    // A ocupação real de uma área desta raiz: a única que o sandbox aceita montar (SandboxDeSo confere o tipo e a raiz).
    internal sealed class OcupacaoNoDisco : OcupacaoDaAreaDeTrabalho
    {
        private readonly AreasDeTrabalhoDasExecucoes areas;
        private readonly object gate = new();
        private FileStream? trava;
        private List<FileStream>? leituras;

        internal OcupacaoNoDisco(AreasDeTrabalhoDasExecucoes areas, AreaDeTrabalhoDaExecucaoDto area, FileStream trava,
            List<FileStream> leituras) : base(area)
        {
            this.areas = areas;
            this.trava = trava;
            this.leituras = leituras;
        }

        internal string Raiz => areas.Raiz;

        // Ativa e ainda segurando a trava: a conferência do sandbox antes de montar.
        internal bool Segura
        {
            get { lock (gate) return trava is not null && Ativa; }
        }

        public override string? LimiteExcedido() => areas.Medir(Area.Caminho);

        protected override void Gravar(bool concluida)
        {
            lock (gate)
            {
                if (trava is null) return;
                areas.Gravar(Area.IdExecucao, concluida ? Pronta : Interrompida);
            }
        }

        protected override void Soltar()
        {
            lock (gate)
            {
                foreach (var leitura in leituras ?? []) leitura.Dispose();
                leituras = null;
                trava?.Dispose();
                trava = null;
            }
        }
    }

    // ---- travessia sem links (Linux 5.6+, x86_64 ou arm64), como LeitorDeDiretorioDeSkill.

    private const int AtFdCwd = -100;
    private static readonly bool Arm64 = RuntimeInformation.ProcessArchitecture == Architecture.Arm64;
    private const ulong OPath = 0x200000, OCloExec = 0x80000, ORdOnly = 0;
    private static readonly ulong ONoFollow = Arm64 ? 0x8000UL : 0x20000UL, ODirectory = Arm64 ? 0x4000UL : 0x10000UL;
    private const ulong SemLinks = 0x02 | 0x04; // NO_MAGICLINKS | NO_SYMLINKS
    private const ulong SemLinksNemMontagem = 0x01 | SemLinks; // e NO_XDEV
    private const int AtEmptyPath = 0x1000, AtSymlinkNoFollow = 0x100, StatxTipoETamanho = 0x1 | 0x200 | 0x400; // TYPE | SIZE | BLOCKS
    private const int Enoent = 2;
    private const int Tipo = 0xF000, Regular = 0x8000, TipoDiretorio = 0x4000;
    private const long Openat2 = 437;
    private static readonly long Getdents64 = Arm64 ? 61 : 217;
    private static readonly byte[] Ponto = [(byte)'.', 0], PontoPonto = [(byte)'.', (byte)'.'];

    // struct statx: stx_mask (0), stx_mode (28), stx_size (40), stx_blocks (48, em unidades de 512 bytes). Sem algum dos
    // campos pedidos na máscara devolvida, a medição é ambígua e falha.
    internal static (int Modo, long Tamanho, long Alocado) TipoETamanho(int fd)
    {
        var estado = new byte[256];
        if (statx(fd, "", AtEmptyPath | AtSymlinkNoFollow, StatxTipoETamanho, estado) != 0)
            throw new IOException("statx da área de trabalho falhou.");
        if ((BinaryPrimitives.ReadUInt32LittleEndian(estado) & StatxTipoETamanho) != StatxTipoETamanho)
            throw new IOException("statx da área de trabalho não informou tipo, tamanho e alocação.");
        var tamanho = BinaryPrimitives.ReadUInt64LittleEndian(estado.AsSpan(40));
        var blocos = BinaryPrimitives.ReadUInt64LittleEndian(estado.AsSpan(48));
        if (tamanho > long.MaxValue || blocos > long.MaxValue / 512) throw new IOException("statx da área de trabalho fora do intervalo.");
        return (BinaryPrimitives.ReadUInt16LittleEndian(estado.AsSpan(28)), (long)tamanho, (long)blocos * 512);
    }

    // Devolve o descritor, ou -errno. caminho: bytes terminados em nulo, passados ao kernel como estão.
    private static int AbrirSemLinks(int diretorio, byte[] caminho, ulong flags, ulong resolucao)
    {
        var como = new OpenHow { Flags = flags, Mode = 0, Resolve = resolucao };
        var resultado = syscall(Openat2, diretorio, caminho, ref como, (nuint)Marshal.SizeOf<OpenHow>());
        return resultado >= 0 ? (int)resultado : -Marshal.GetLastPInvokeError();
    }

    private static void Fechar(int fd)
    {
        if (fd >= 0) close(fd);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct OpenHow
    {
        public ulong Flags;
        public ulong Mode;
        public ulong Resolve;
    }

    [DllImport("libc", SetLastError = true)]
    private static extern long syscall(long numero, int diretorio, byte[] caminho, ref OpenHow como, nuint tamanho);

    [DllImport("libc", SetLastError = true)]
    private static extern long syscall(long numero, int diretorio, byte[] buffer, nuint tamanho);

    [DllImport("libc", SetLastError = true)]
    private static extern int statx(int diretorio, [MarshalAs(UnmanagedType.LPUTF8Str)] string caminho, int flags, int mascara,
        byte[] estado);

    [DllImport("libc", SetLastError = true)]
    private static extern int close(int fd);

    [DllImport("libc", SetLastError = true)]
    private static extern long lseek(int fd, long posicao, int origem);

    private const int SeekSet = 0;

    [GeneratedRegex("^[0-9a-f]{32}$", RegexOptions.CultureInvariant)]
    private static partial Regex FormatoDoId();
}
