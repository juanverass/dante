using Dante.Infrastructure.Agentes.Sandbox;
using Dante.Infrastructure.Validacao;

namespace Dante.Tests;

// #513 (AD-170): nenhuma montagem de nenhum bwrap (escrita, leitura, revisão, validação, servidor de ferramentas, conector) alcança a
// referência do token de longa duração. A conferência é por identidade (dispositivo e inode) da referência e dos diretórios acima
// dela, contra a origem de cada montagem e os pontos de montagem abaixo dela; referência com link físico é recusada. Sem bwrap: só
// os argumentos e o sistema de arquivos do host. Os casos de caminho e de link são os da evidência da E75.
[System.Runtime.Versioning.SupportedOSPlatform("linux")]
public sealed class AlcanceDaReferenciaTests : IDisposable
{
    private readonly string raiz = Path.Combine(Path.GetTempPath(), "dadr-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly string referencia;
    private readonly string worktree;
    private readonly string cache;

    public AlcanceDaReferenciaTests()
    {
        Directory.CreateDirectory(Path.Combine(raiz, "segredo"));
        worktree = Directory.CreateDirectory(Path.Combine(raiz, "w")).FullName;
        cache = Directory.CreateDirectory(Path.Combine(raiz, "nuget")).FullName;
        referencia = Path.Combine(raiz, "segredo", "ref.json");
        File.WriteAllText(referencia, "{\"token\":\"" + CredencialPorDescritorTests.Segredo + "\"}");
        File.SetUnixFileMode(referencia, UnixFileMode.UserRead | UnixFileMode.UserWrite);
    }

    public void Dispose() => EstadoDoSandbox.RemoverSemSeguirLinks(raiz);

    [Fact]
    public void OrigensSaoAsDeTodaMontagemAteOComandoEArgumentoForaDaFormaNaoTemOrigem()
    {
        Assert.Equal(["/usr", "/a", "/b", "/c", "/d", "/e"], AlcanceDaReferencia.Origens([
            "--unshare-all", "--ro-bind", "/usr", "/usr", "--symlink", "usr/bin", "/bin", "--bind", "/a", "/x",
            "--ro-bind-try", "/b", "/y", "--dev-bind", "/c", "/z", "--dev-bind-try", "/d", "/k", "--bind-try", "/e", "/j",
            "--perms", "0600", "--file", "5", "/home/agente/.claude/.credentials.json", "--setenv", "--ro-bind", "v",
            "--", "/usr/bin/bash", "--ro-bind", "/depois", "/do-comando"]));
        Assert.Null(AlcanceDaReferencia.Origens(["--ro-bind", "/usr"]));
        Assert.Null(AlcanceDaReferencia.Origens(["solto", "--ro-bind", "/usr", "/usr"]));
        Assert.Equal(["/usr"], AlcanceDaReferencia.Origens(["--ro-bind", "/usr", "/usr"]));
    }

    // Os três montadores reais: toda origem que eles montam entra na conferência.
    [Fact]
    public void OrigensDosMontadoresReaisIncluemRaizesBasesCacheSocketsEEstado()
    {
        var plano = new PlanoDoSandbox("/h/agente", "claude", ModoDoSandbox.Escrita, "/w/principal/E1", ["/w/outra"], ["/w/principal.git"],
            "/e/id", false, "/srv/nuget", "/run/pg", true, [new MontagemDoProjeto("/srv/base", "/base/x")]);
        var agente = AlcanceDaReferencia.Origens(MontagemDoBubblewrap.Argumentos(plano, ["--ro-bind", "/nao", "/e-origem"]))!;
        foreach (var origem in new[] { "/w/principal/E1", "/w/outra", "/w/principal.git", "/srv/nuget", "/run/pg", "/srv/base",
                     "/e/id/home", "/e/id/mcp", "/h/agente" })
            Assert.Contains(origem, agente);
        Assert.DoesNotContain("/nao", agente);

        var validacao = AlcanceDaReferencia.Origens(ValidacaoNoSandbox.Argumentos("/e/v", "/w/principal/E1", "/w/principal.git",
            [new MontagemDaValidacao("/srv/base", "/base/nuget")], new EtapaDaValidacao("testar", ["/usr/bin/true"]), true, true))!;
        foreach (var origem in new[] { "/w/principal/E1", "/w/principal.git", "/srv/base", "/e/v/home" })
            Assert.Contains(origem, validacao);

        var servidor = AlcanceDaReferencia.Origens(MontagemDoServidorDeFerramenta.Argumentos(
            new ServidorDeFerramentaDoSandbox("/usr/bin/cat", []) { Diretorios = ["/srv/mcp"], Sockets = [new SocketDaSessao("/e/id/s.sock", "/tmp/s")] }))!;
        Assert.Contains("/srv/mcp", servidor);
        Assert.Contains("/e/id/s.sock", servidor);
    }

    // A referência dentro de uma montagem, qualquer que seja o caminho que leva a ela: o diretório que a contém, um ancestral, o
    // próprio arquivo, um caminho com .. ou um link simbólico como origem (o bwrap o segue).
    [LinuxTheory]
    [InlineData("diretorio")]
    [InlineData("ancestral")]
    [InlineData("arquivo")]
    [InlineData("ponto-ponto")]
    [InlineData("link-como-origem")]
    public void ReferenciaDentroDeUmaMontagemEhRecusada(string caso)
    {
        var origem = caso switch
        {
            "diretorio" => Path.Combine(raiz, "segredo"),
            "ancestral" => raiz,
            "arquivo" => referencia,
            "ponto-ponto" => worktree + "/../segredo",
            _ => Link(Path.Combine(worktree, "atalho"), Path.Combine(raiz, "segredo"))
        };
        var motivo = AlcanceDaReferencia.Conferir([referencia], ["--ro-bind", "/usr", "/usr", "--bind", origem, "/x"], () => []);
        Assert.Equal($"a referência do token de longa duração é alcançável pela montagem {origem}", motivo);
        Assert.DoesNotContain(CredencialPorDescritorTests.Segredo, motivo);
    }

    // Um bind do host que expõe a referência abaixo de uma origem: o bwrap monta recursivamente, então o ponto de montagem conta.
    // O ponto é simulado por um link para o diretório da referência (a mesma identidade que um bind teria).
    [LinuxFact]
    public void PontoDeMontagemAbaixoDaOrigemQueExpoeAReferenciaEhRecusado()
    {
        var ponto = Link(Path.Combine(worktree, "bind-do-host"), Path.Combine(raiz, "segredo"));
        Assert.NotNull(AlcanceDaReferencia.Conferir([referencia], ["--bind", worktree, worktree], () => [ponto]));
        // Ponto de montagem fora da origem não conta.
        Assert.Null(AlcanceDaReferencia.Conferir([referencia], ["--bind", cache, cache], () => [ponto]));
    }

    // Link físico da referência no cache do NuGet, numa base ou na worktree: o mesmo conteúdo por outro nome. Referência com mais de
    // um nome é recusada em qualquer sessão, esteja o outro nome montado ou não.
    [LinuxTheory]
    [InlineData("nuget")]
    [InlineData("w")]
    [InlineData("segredo")]
    public void ReferenciaComLinkFisicoEhRecusadaOndeQuerQueEsteja(string onde)
    {
        var outro = Path.Combine(raiz, onde, "copia.json");
        Assert.Equal(0, link(referencia, outro));
        var motivo = AlcanceDaReferencia.Conferir([referencia], ["--ro-bind", cache, "/home/agente/.nuget/packages"], () => []);
        Assert.Equal("a referência do token de longa duração tem outro nome (link físico)", motivo);
        File.Delete(outro);
        Assert.Null(AlcanceDaReferencia.Conferir([referencia], ["--ro-bind", cache, "/home/agente/.nuget/packages"], () => []));
    }

    // Fora das montagens, nada a recusar: o link simbólico para a referência dentro da worktree é resolvido no namespace do sandbox,
    // onde ela não existe; sem referência configurada ou com ela ausente, a conferência não tem o que proteger.
    [LinuxFact]
    public void ReferenciaForaDasMontagensLinkSimbolicoInternoESemReferenciaPassam()
    {
        Link(Path.Combine(worktree, "link-simbolico.json"), referencia);
        var argumentos = new[] { "--ro-bind", "/usr", "/usr", "--bind", worktree, worktree, "--ro-bind", cache, "/c" };
        Assert.Null(AlcanceDaReferencia.Conferir([referencia], argumentos, () => []));
        Assert.Null(AlcanceDaReferencia.Conferir([], ["--bind", raiz, raiz]));
        Assert.Null(AlcanceDaReferencia.Conferir([Path.Combine(raiz, "ausente.json")], ["--bind", raiz, raiz], () => []));
        Assert.Equal("argumentos do bubblewrap fora da forma esperada", AlcanceDaReferencia.Conferir([referencia], ["--bind", worktree]));
    }

    // A referência é identificada pelo mesmo caminho que a leitura abre: barra final ou repetida não tira a proteção (antes, o statx
    // do caminho literal dava ENOTDIR e a worktree era montada com o segredo). A leitura e a conferência tratam o mesmo arquivo.
    [LinuxTheory]
    [InlineData("/")]
    [InlineData("//")]
    [InlineData("duplicada")]
    public void BarraFinalOuRepetidaNaReferenciaEhOMesmoArquivoNaLeituraENaConferencia(string forma)
    {
        var configurada = forma == "duplicada" ? raiz + "//segredo///ref.json" : referencia + forma;
        Assert.Equal(referencia, ReferenciaDoTokenDeLongaDuracao.Canonico(configurada));
        var diretorio = Path.Combine(raiz, "segredo");
        Assert.Equal($"a referência do token de longa duração é alcançável pela montagem {diretorio}",
            AlcanceDaReferencia.Conferir([configurada], ["--ro-bind", diretorio, "/w"], () => []));
        Assert.NotNull(AlcanceDaReferencia.Conferir([configurada], ["--ro-bind", referencia, "/r"], () => []));
        Assert.Null(AlcanceDaReferencia.Conferir([configurada], ["--ro-bind", cache, "/c"], () => []));
    }

    // Erro ao identificar a referência que não prova ausência (componente que não é diretório, ciclo de links) recusa qualquer
    // sessão, mesmo sem montagem aparente dela: sem identidade, nada garante que as montagens não a alcancem.
    [LinuxTheory]
    [InlineData("nao-diretorio")]
    [InlineData("ciclo")]
    public void ErroQueNaoProvaAusenciaDaReferenciaRecusa(string caso)
    {
        var configurada = caso == "nao-diretorio"
            ? referencia + "/x"
            : Path.Combine(Link(Path.Combine(raiz, "ciclo"), Path.Combine(raiz, "ciclo")), "ref.json");
        Assert.Equal("a referência do token de longa duração não pôde ser identificada",
            AlcanceDaReferencia.Conferir([configurada], ["--ro-bind", "/usr", "/usr"], () => []));
    }

    // A referência (ou um diretório dela) é um bind de outro caminho do host: o mesmo arquivo aparece pela origem do bind, que não é
    // ancestral do nome configurado nem tem submontagem, e o número de links continua 1. A posição no sistema de arquivos vê os dois
    // nomes. O bind é simulado na montagem devolvida para a referência (o processo de teste não cria montagens); as posições reais
    // vêm do mountinfo do host.
    [LinuxTheory]
    [InlineData("arquivo")]
    [InlineData("diretorio")]
    public void ReferenciaQueEhBindDeOutroCaminhoEhRecusadaPelaOrigemDoBind(string caso)
    {
        var pacotes = Directory.CreateDirectory(Path.Combine(cache, "pacotes")).FullName;
        var pacote = Path.Combine(pacotes, "pacote.json");
        File.WriteAllText(pacote, "{}");
        var segredo = Path.Combine(raiz, "segredo");
        var tabela = AlcanceDaReferencia.TabelaDeMontagens();
        Func<string, AlcanceDaReferencia.Montagem?> real = caminho => AlcanceDaReferencia.MontagemDe(caminho, tabela);
        var (ponto, origemDoBind) = caso == "arquivo" ? (referencia, pacote) : (segredo, pacotes);
        var posicao = AlcanceDaReferencia.PosicaoDe(origemDoBind, real)!.Value;
        var bind = new AlcanceDaReferencia.Montagem(ulong.MaxValue, posicao.Dispositivo, posicao.Caminho, ponto);
        Func<string, AlcanceDaReferencia.Montagem?> comBind = caminho => CaminhosDoSandbox.Contem(ponto, caminho) ? bind : real(caminho);

        foreach (var origem in new[] { cache, pacotes, origemDoBind })
            Assert.Equal($"a referência do token de longa duração é alcançável pela montagem {origem}",
                AlcanceDaReferencia.Conferir([referencia], ["--ro-bind", "/usr", "/usr", "--ro-bind", origem, "/home/agente/.nuget/packages"],
                    () => [], () => tabela, comBind));
        // Outra origem do mesmo sistema de arquivos, fora do bind, não alcança; sem o bind, o cache também não.
        Assert.Null(AlcanceDaReferencia.Conferir([referencia], ["--ro-bind", worktree, "/w"], () => [], () => tabela, comBind));
        Assert.Null(AlcanceDaReferencia.Conferir([referencia], ["--ro-bind", cache, "/c"], () => [], () => tabela, real));
    }

    // Uma montagem abaixo da origem cuja raiz contém a posição da referência (um bind do diretório dela sob a worktree) a expõe,
    // mesmo quando o ponto não tem a identidade de nenhum diretório da referência.
    [LinuxFact]
    public void MontagemAbaixoDaOrigemCujaRaizContemAReferenciaEhRecusada()
    {
        var tabela = AlcanceDaReferencia.TabelaDeMontagens();
        Func<string, AlcanceDaReferencia.Montagem?> real = caminho => AlcanceDaReferencia.MontagemDe(caminho, tabela);
        var posicao = AlcanceDaReferencia.PosicaoDe(raiz, real)!.Value;
        var ponto = Directory.CreateDirectory(Path.Combine(worktree, "sub")).FullName;
        IReadOnlyList<AlcanceDaReferencia.Montagem> comSubmontagem =
            [.. tabela, new AlcanceDaReferencia.Montagem(ulong.MaxValue, posicao.Dispositivo, posicao.Caminho, ponto)];
        Assert.NotNull(AlcanceDaReferencia.Conferir([referencia], ["--bind", worktree, "/w"], () => [], () => comSubmontagem, real));
        Assert.Null(AlcanceDaReferencia.Conferir([referencia], ["--bind", cache, "/c"], () => [], () => comSubmontagem, real));
        // A mesma raiz em outro dispositivo não é a referência.
        IReadOnlyList<AlcanceDaReferencia.Montagem> outroDispositivo =
            [.. tabela, new AlcanceDaReferencia.Montagem(ulong.MaxValue, "999:999", posicao.Caminho, ponto)];
        Assert.Null(AlcanceDaReferencia.Conferir([referencia], ["--bind", worktree, "/w"], () => [], () => outroDispositivo, real));
    }

    // Sem montagem identificável para a referência ou para uma origem, não há garantia: recusa.
    [LinuxFact]
    public void MontagemNaoIdentificadaRecusa()
    {
        var tabela = AlcanceDaReferencia.TabelaDeMontagens();
        Assert.Equal("a montagem da referência do token de longa duração não pôde ser identificada",
            AlcanceDaReferencia.Conferir([referencia], ["--ro-bind", "/usr", "/usr"], () => [], () => tabela, _ => null));
        Assert.Equal($"a referência do token de longa duração é alcançável pela montagem {cache}",
            AlcanceDaReferencia.Conferir([referencia], ["--ro-bind", cache, "/c"], () => [], () => tabela,
                caminho => caminho == cache ? null : AlcanceDaReferencia.MontagemDe(caminho, tabela)));
        Assert.Equal("a montagem da referência do token de longa duração não pôde ser identificada",
            AlcanceDaReferencia.Conferir([referencia], ["--ro-bind", "/usr", "/usr"], () => [], () => []));
    }

    // No host, a montagem de um caminho vem do kernel (STATX_MNT_ID) e da tabela, e a posição fica sob a raiz dela.
    [LinuxFact]
    public void PosicaoNoHostVemDaMontagemDoKernel()
    {
        var tabela = AlcanceDaReferencia.TabelaDeMontagens();
        var montagem = AlcanceDaReferencia.MontagemDe(referencia, tabela);
        Assert.NotNull(montagem);
        Assert.True(CaminhosDoSandbox.Contem(montagem!.Ponto, referencia));
        var posicao = AlcanceDaReferencia.PosicaoDe(referencia, caminho => AlcanceDaReferencia.MontagemDe(caminho, tabela))!.Value;
        Assert.Equal(montagem.Dispositivo, posicao.Dispositivo);
        Assert.EndsWith("/segredo/ref.json", posicao.Caminho, StringComparison.Ordinal);
        Assert.Equal(new AlcanceDaReferencia.Posicao("8:1", "/dados/x"), AlcanceDaReferencia.PosicaoDe("/mnt/d/x",
            _ => new AlcanceDaReferencia.Montagem(1, "8:1", "/dados", "/mnt/d")));
        Assert.Equal(new AlcanceDaReferencia.Posicao("8:1", "/mnt/d/x"), AlcanceDaReferencia.PosicaoDe("/mnt/d/x",
            _ => new AlcanceDaReferencia.Montagem(1, "8:1", "/", "/")));
        Assert.Null(AlcanceDaReferencia.PosicaoDe("/outro/x", _ => new AlcanceDaReferencia.Montagem(1, "8:1", "/", "/mnt/d")));
    }

    [LinuxFact]
    public void PontosDeMontagemDoHostVemDoMountinfoComEscapes()
    {
        Assert.Contains("/", AlcanceDaReferencia.PontosDeMontagem());
        Assert.Equal("/a b\\x", AlcanceDaReferencia.Desescapar("/a\\040b\\134x"));
        Assert.Equal("/sem", AlcanceDaReferencia.Desescapar("/sem"));
    }

    // Os campos do mountinfo são desescapados sem perdas: texto fora dos escapes (inclusive pares substitutos, como 📦) é preservado
    // e o octal vira o byte; o resultado é UTF-8 estrito. Unidade UTF-16 isolada ou byte que não é UTF-8 válido lança, não vira U+FFFD.
    [Fact]
    public void DesescaparPreservaUnicodeERecusaDecodificacaoComPerdas()
    {
        Assert.Equal("/dados/\uD83D\uDCE6 pacotes/ref.json", AlcanceDaReferencia.Desescapar("/dados/\uD83D\uDCE6\\040pacotes/ref.json"));
        Assert.Equal("/dados/\uD83D\uDCE6 pacotes/ref.json",
            AlcanceDaReferencia.Desescapar(System.Text.Encoding.UTF8.GetBytes("/dados/\uD83D\uDCE6\\040pacotes/ref.json")));
        Assert.Equal("/dados/\u00e9 x", AlcanceDaReferencia.Desescapar("/dados/\\303\\251\\040x"));
        Assert.Equal("/\uD83D\uDCE6", AlcanceDaReferencia.Desescapar("/\uD83D\uDCE6"));
        Assert.ThrowsAny<System.Text.EncoderFallbackException>(() => AlcanceDaReferencia.Desescapar("/dados/\uD83D\\040x"));
        Assert.ThrowsAny<System.Text.EncoderFallbackException>(() => AlcanceDaReferencia.Desescapar("/dados/\uDCE6"));
        Assert.ThrowsAny<System.Text.DecoderFallbackException>(() => AlcanceDaReferencia.Desescapar("/dados/\\377x"));
        Assert.ThrowsAny<System.Text.DecoderFallbackException>(() => AlcanceDaReferencia.Desescapar(new byte[] { (byte)'/', 0xF0, 0x9F }));
    }

    // A referência é um bind de um arquivo cujo caminho tem Unicode fora do BMP e espaço escapado no mountinfo
    // (/privado/ref.json montado de /dados/📦 pacotes/ref.json). A tabela passa pela leitura do mountinfo (um arquivo com a linha do
    // bind escrita como o kernel escreve: bytes UTF-8 crus e \040), e a origem que contém o arquivo é recusada. Antes, a raiz
    // recodificada com perdas não casava com a origem e o cache passava com o segredo.
    [LinuxTheory]
    [InlineData("arquivo")]
    [InlineData("diretorio")]
    public void BindComUnicodeEEscapesNoMountinfoEhRecusadoPelaOrigem(string caso)
    {
        var pacotes = Directory.CreateDirectory(Path.Combine(cache, "\uD83D\uDCE6 pacotes")).FullName;
        var pacote = Path.Combine(pacotes, "ref.json");
        File.WriteAllText(pacote, "{}");
        var segredo = Path.Combine(raiz, "segredo");
        var doHost = AlcanceDaReferencia.TabelaDeMontagens();
        Func<string, AlcanceDaReferencia.Montagem?> real = caminho => AlcanceDaReferencia.MontagemDe(caminho, doHost);
        var (ponto, origemDoBind) = caso == "arquivo" ? (referencia, pacote) : (segredo, pacotes);
        var posicao = AlcanceDaReferencia.PosicaoDe(origemDoBind, real)!.Value;

        var mountinfo = Path.Combine(raiz, "mountinfo");
        var linhas = File.ReadAllBytes("/proc/self/mountinfo").ToList();
        if (linhas.Count > 0 && linhas[^1] != (byte)'\n') linhas.Add((byte)'\n');
        linhas.AddRange(System.Text.Encoding.UTF8.GetBytes(
            $"{ulong.MaxValue} 1 {posicao.Dispositivo} {Escapar(posicao.Caminho)} {Escapar(ponto)} ro,relatime - ext4 /dev/x ro\n"));
        File.WriteAllBytes(mountinfo, [.. linhas]);
        var tabela = AlcanceDaReferencia.TabelaDeMontagens(mountinfo);
        var bind = Assert.Single(tabela, montagem => montagem.Id == ulong.MaxValue);
        Assert.Equal(posicao.Caminho, bind.Raiz);
        Assert.Equal(ponto, bind.Ponto);
        Assert.Contains(ponto, AlcanceDaReferencia.PontosDeMontagem(mountinfo));
        Func<string, AlcanceDaReferencia.Montagem?> comBind = caminho =>
            CaminhosDoSandbox.Contem(ponto, caminho) ? bind : AlcanceDaReferencia.MontagemDe(caminho, tabela);

        foreach (var origem in new[] { cache, pacotes, origemDoBind })
            Assert.Equal($"a referência do token de longa duração é alcançável pela montagem {origem}",
                AlcanceDaReferencia.Conferir([referencia], ["--ro-bind", origem, "/home/agente/.nuget/packages"], () => [], () => tabela, comBind));
        Assert.Null(AlcanceDaReferencia.Conferir([referencia], ["--ro-bind", worktree, "/w"], () => [], () => tabela, comBind));
    }

    // Um mountinfo com campo que não decodifica sem perdas (byte inválido cru ou escapado) não dá garantia: a conferência recusa,
    // em vez de comparar um caminho trocado por U+FFFD.
    [LinuxTheory]
    [InlineData("cru")]
    [InlineData("escapado")]
    public void MountinfoQueNaoDecodificaSemPerdasRecusa(string caso)
    {
        var mountinfo = Path.Combine(raiz, "mountinfo");
        var linhas = File.ReadAllBytes("/proc/self/mountinfo").ToList();
        if (linhas.Count > 0 && linhas[^1] != (byte)'\n') linhas.Add((byte)'\n');
        linhas.AddRange(System.Text.Encoding.ASCII.GetBytes($"{ulong.MaxValue} 1 8:1 /dados/"));
        if (caso == "cru") linhas.Add(0xFF); else linhas.AddRange(System.Text.Encoding.ASCII.GetBytes("\\377"));
        linhas.AddRange(System.Text.Encoding.ASCII.GetBytes(" /mnt/x ro - ext4 /dev/x ro\n"));
        File.WriteAllBytes(mountinfo, [.. linhas]);
        Assert.Equal("montagens do host ilegíveis para conferir a referência do token de longa duração",
            AlcanceDaReferencia.Conferir([referencia], ["--ro-bind", cache, "/c"], () => [],
                () => AlcanceDaReferencia.TabelaDeMontagens(mountinfo)));
    }

    // Origem com UTF-16 malformado iria ao kernel trocada por U+FFFD (outro caminho): é recusada, não tratada como ausente.
    [LinuxFact]
    public void OrigemQueNaoConverteSemPerdasRecusa()
    {
        var origem = cache + "/\uD83D";
        Assert.Equal($"a montagem {origem} não pôde ser conferida contra a referência do token de longa duração",
            AlcanceDaReferencia.Conferir([referencia], ["--ro-bind", origem, "/c"]));
    }

    private static string Escapar(string caminho) =>
        caminho.Replace("\\", "\\134", StringComparison.Ordinal).Replace(" ", "\\040", StringComparison.Ordinal)
            .Replace("\t", "\\011", StringComparison.Ordinal).Replace("\n", "\\012", StringComparison.Ordinal);

    private static string Link(string caminho, string alvo)
    {
        File.CreateSymbolicLink(caminho, alvo);
        return caminho;
    }

    [System.Runtime.InteropServices.DllImport("libc", SetLastError = true)]
    private static extern int link(string existente, string novo);
}
