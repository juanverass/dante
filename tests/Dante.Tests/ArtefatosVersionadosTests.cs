using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Dante.Application.Artefatos;
using Dante.Application.Comum;
using Dante.Application.Execucoes;
using Dante.Domain.Artefatos;
using Dante.Domain.Execucoes;
using Dante.Infrastructure.Artefatos;
using Dante.Worker.Coordenacao;
using Dante.Worker.Telegram;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Dante.Tests;

// #425 (AD-109): artefatos versionados das execuções. Versões imutáveis com SHA-256 no ledger, conteúdo no diretório privado
// do host conferido a cada leitura, entrega só da sessão vinculada à etapa, consulta só do dono e limpeza só explícita.
public sealed class ArtefatosVersionadosTests : IDisposable
{
    private static readonly DateTimeOffset Agora = new(2026, 12, 26, 12, 0, 0, TimeSpan.Zero);
    private readonly string raiz = Directory.CreateTempSubdirectory("dante-artefatos-").FullName;
    private readonly Ledger ledger = new();
    private readonly ProprietarioDaExecucao dono = new("telegram", 42);
    // A posse do trabalho da última etapa criada pelo ledger.
    private PosseDoTrabalho posse => ledger.Posse;

    public void Dispose() => Directory.Delete(raiz, true);

    private string DiretorioDoConteudo => Path.Combine(raiz, "conteudo");

    // Um Worker: a instância do caso de uso e do diretório de conteúdo; "reiniciar" é criar outra sobre o mesmo disco e ledger.
    private ArtefatosAppService Servico(IConteudoDeArtefatos? conteudo = null) => new(ledger.Fila, ledger.Execucoes,
        ledger.Etapas, ledger.Sessoes, ledger.Artefatos, conteudo ?? new ConteudoDeArtefatosEmDisco(DiretorioDoConteudo),
        ledger.Unidade);

    private static byte[] Utf8(string texto) => Encoding.UTF8.GetBytes(texto);

    // ---- domínio e lista fechada ----

    [Theory]
    [InlineData("relatorio.pdf", "a", "tipo não aceito")]
    [InlineData("relatorio.md", "", "conteúdo vazio")]
    [InlineData("chaves.txt", "token = abcdefgh12345", "credencial")]
    [InlineData("deploy.md", "use ghp_0123456789abcdefghij0123 no CI", "credencial")]
    public void ConteudoForaDaListaVazioOuComCredencialERecusado(string nome, string conteudo, string motivo) =>
        Assert.Contains(motivo, TiposDeArtefato.Recusa(nome, Utf8(conteudo)));

    [Fact]
    public void TextoInvalidoOuAcimaDoTamanhoDoTipoERecusado()
    {
        Assert.Contains("UTF-8", TiposDeArtefato.Recusa("a.txt", [0xC3, 0x28]));
        Assert.Contains("caractere nulo", TiposDeArtefato.Recusa("a.txt", [0x61, 0x00]));
        Assert.Contains("tamanho máximo", TiposDeArtefato.Recusa("a.md", new byte[TiposDeArtefato.UmMebibyte + 1]));
        Assert.Null(TiposDeArtefato.Recusa("Planilha.CSV", Utf8("nome,valor\nA,1\n")));
        Assert.False(Artefato.NomeValido("../fora.md"));
        Assert.False(Artefato.NomeValido("dir/relatorio.md"));
        Assert.False(Artefato.NomeValido(".oculto.md"));
        Assert.False(Artefato.NomeValido("sem-extensao"));
        Assert.True(Artefato.NomeValido("proposta_v2.final.md"));
    }

    // ---- revisão 2: a estrutura do formato também é inspecionada ----

    // A regra de texto só vê atribuições dentro de uma frase; vírgula, tabulação, aspas e quebra de linha não são atribuição.
    // Nas células, vale a regra de célula do JSON (AD-145): célula que só nomeia uma credencial, como o cabeçalho, recusa.
    [Theory]
    [InlineData("contas.csv", "usuario,senha\nana,hunter2\n")]
    [InlineData("contas.csv", "usuario,\"Senha do banco\"\r\nana,hunter2\r\n")]
    [InlineData("contas.csv", "\"usuario\",\"api, key\"\nana,abc\n")]
    [InlineData("contas.csv", "id;nome;email;telefone;senha\n1;Ana;a@b.c;99;x\n")]
    [InlineData("contas.csv", "nome,obs\nAna,\"linha um\npassword: abc\"\n")]
    [InlineData("contas.tsv", "usuario\temail\tsenha\nana\ta@b.c\thunter2\n")]
    [InlineData("contas.tsv", "usuario\t\"token\"\nana\tabc")]
    public async Task PlanilhaComCelulaQueDeclaraCredencialERecusadaSemGuardarNada(string nome, string conteudo)
    {
        Assert.Contains("credencial", TiposDeArtefato.Recusa(nome, Utf8(conteudo)));
        var (_, etapa, sessao) = ledger.EtapaEmExecucao(dono);
        var recusa = await Assert.ThrowsAsync<ArgumentException>(() =>
            Servico().EntregarSobPosseAsync(posse, etapa.Id, sessao.Numero, nome, Utf8(conteudo)));
        Assert.DoesNotContain("hunter2", recusa.Message);
        Assert.False(Directory.Exists(DiretorioDoConteudo));
        Assert.Empty(ledger.Artefatos.Itens);
    }

    [Theory]
    [InlineData("vendas.csv", "produto,quantidade,\"preço, em R$\"\nCaneta,10,\"2,50\"\n\"Caderno \"\"A4\"\"\",3,\"12,00\"\n")]
    [InlineData("vendas.csv", "produto;quantidade\r\nCaneta;10\r\n")]
    [InlineData("vendas.csv", "nome,observacao\nAna,\"mora em SP\nliga à tarde\"\n")]
    [InlineData("vendas.tsv", "produto\tquantidade\nCaneta\t10\nCaderno\t3")]
    public async Task PlanilhaComumEAceitaEGuardada(string nome, string conteudo)
    {
        Assert.Null(TiposDeArtefato.Recusa(nome, Utf8(conteudo)));
        var (_, etapa, sessao) = ledger.EtapaEmExecucao(dono);
        var entregue = await Servico().EntregarSobPosseAsync(posse, etapa.Id, sessao.Numero, nome, Utf8(conteudo));
        Assert.Equal(1, entregue.Versao);
    }

    // Aspas sem fechamento ou conteúdo depois delas: a planilha não se lê, e o que não se inspeciona não é guardado.
    [Theory]
    [InlineData("a.csv", "nome,obs\nAna,\"sem fim\n")]
    [InlineData("a.csv", "nome,obs\nAna,\"x\"y\n")]
    [InlineData("a.tsv", "nome\tobs\nAna\t\"sem fim")]
    public void PlanilhaIlegivelERecusada(string nome, string conteudo) =>
        Assert.Contains("não pôde ser inspecionado", TiposDeArtefato.Recusa(nome, Utf8(conteudo)));

    [Fact]
    public async Task JsonInvalidoOuComCredencialEscapadaERecusadoEJsonValidoEAceito()
    {
        Assert.Contains("não pôde ser inspecionado", TiposDeArtefato.Recusa("dados.json", Utf8("{incompleto")));
        Assert.Contains("não pôde ser inspecionado", TiposDeArtefato.Recusa("dados.json", Utf8("[1, 2")));
        Assert.Contains("não pôde ser inspecionado", TiposDeArtefato.Recusa("dados.json", Utf8("texto solto")));
        // O nome escapado só aparece ao decodificar: "\u0073enha" é "senha".
        Assert.Contains("credencial", TiposDeArtefato.Recusa("dados.json", Utf8("{\"\\u0073enha\": \"abc\"}")));
        Assert.Contains("credencial", TiposDeArtefato.Recusa("dados.json", Utf8("{\"cols\": [\"usuario\", \"\\u0074oken\"]}")));
        Assert.Null(TiposDeArtefato.Recusa("dados.json", Utf8("{\"nome\": \"Ana\", \"itens\": [1, 2, {\"valor\": \"ok\"}]}")));
        var (_, etapa, sessao) = ledger.EtapaEmExecucao(dono);
        await Assert.ThrowsAsync<ArgumentException>(() =>
            Servico().EntregarSobPosseAsync(posse, etapa.Id, sessao.Numero, "dados.json", Utf8("{incompleto")));
        Assert.False(Directory.Exists(DiretorioDoConteudo));
        Assert.Empty(ledger.Artefatos.Itens);
    }

    // A leitura limitada pede no máximo o saldo até limite + 1 a cada chamada: nunca devolve mais que isso, nem na fronteira
    // do buffer interno (80 KiB), e sem limite lê tudo.
    [Theory]
    [InlineData(100, 3L, 4)]
    [InlineData(100, 0L, 1)]
    [InlineData(100, 99L, 100)]
    [InlineData(100, 100L, 100)]
    [InlineData(81920 * 2 + 5, 81919L, 81920)]
    [InlineData(81920 * 2 + 5, 81920L, 81921)]
    [InlineData(81920 * 2 + 5, 81921L, 81922)]
    [InlineData(81920 * 2 + 5, 81920L * 2, 81920 * 2 + 1)]
    [InlineData(81920 * 2 + 5, long.MaxValue, 81920 * 2 + 5)]
    public void LeituraLimitadaNuncaPassaDeUmByteAlemDoLimite(int tamanho, long limite, int esperado)
    {
        if (!OperatingSystem.IsLinux()) return;
        var area = Directory.CreateDirectory(Path.Combine(raiz, "limite")).FullName;
        var bytes = new byte[tamanho];
        Random.Shared.NextBytes(bytes);
        File.WriteAllBytes(Path.Combine(area, "grande.txt"), bytes);
        var lido = LeituraConfinadaDeArtefato.Ler(area, "grande.txt", limite);
        Assert.NotNull(lido);
        Assert.Equal(esperado, lido.Length);
        Assert.Equal(bytes.AsSpan(0, esperado).ToArray(), lido);
    }

    [Fact]
    public void MesmoConteudoDaUltimaVersaoNaoCriaVersaoEOutroCriaASeguinte()
    {
        var (execucao, etapa, sessao) = ledger.EtapaEmExecucao(dono);
        var v1 = Artefato.Entregar(execucao, etapa, etapa.IdSessaoDeAgente, sessao.Numero, sessao.Id, "r.md", 3, Hash("abc"),
            null, Agora)!;
        Assert.Equal((1, execucao.IdDemanda, execucao.IdVersaoDoAgente, "text/markdown"),
            (v1.NumeroDaVersao, v1.IdDemanda, v1.IdVersaoDoAgente, v1.TipoDeMidia));
        Assert.Null(Artefato.Entregar(execucao, etapa, etapa.IdSessaoDeAgente, sessao.Numero, sessao.Id, "r.md", 3, Hash("abc"),
            v1, Agora));
        var v2 = Artefato.Entregar(execucao, etapa, etapa.IdSessaoDeAgente, sessao.Numero, sessao.Id, "r.md", 3, Hash("abd"),
            v1, Agora)!;
        Assert.Equal(2, v2.NumeroDaVersao);
        // Outra sessão, ou etapa que não está em execução, não entrega.
        Assert.Throws<InvalidOperationException>(() => Artefato.Entregar(execucao, etapa, etapa.IdSessaoDeAgente, 9,
            Guid.NewGuid(), "r.md", 3, Hash("x"), null, Agora));
        etapa.Concluir(0, Agora);
        Assert.Throws<InvalidOperationException>(() => Artefato.Entregar(execucao, etapa, etapa.IdSessaoDeAgente, sessao.Numero,
            sessao.Id, "r.md", 3, Hash("x"), null, Agora));
    }

    // ---- caso de uso ----

    [Fact]
    public async Task OArtefatoSobreviveAoReinicioEOHashEConferidoNaLeitura()
    {
        var (execucao, etapa, sessao) = ledger.EtapaEmExecucao(dono);
        var entregue = await Servico().EntregarSobPosseAsync(posse, etapa.Id, sessao.Numero, "relatorio.md", Utf8("# Relatório\n"));
        Assert.Equal((execucao.Codigo, "relatorio.md", 1, true), (entregue.Execucao, entregue.Nome, entregue.Versao, entregue.Nova));
        Assert.Equal(Hash("# Relatório\n"), entregue.Sha256);
        Assert.Equal([posse], ledger.PossesUsadas);

        // Outro processo, mesmo disco e mesmo ledger.
        var lido = await Servico().LerAsync(dono, execucao.Codigo, "relatorio.md", null);
        Assert.Equal("# Relatório\n", Encoding.UTF8.GetString(lido.Conteudo));
        Assert.Equal((1, entregue.Sha256, sessao.Numero), (lido.Artefato.Versao, lido.Artefato.Sha256, lido.Artefato.Sessao));
        var arquivo = Path.Combine(DiretorioDoConteudo, entregue.Sha256[..2], entregue.Sha256);
        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(arquivo));
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute,
                File.GetUnixFileMode(DiretorioDoConteudo));
        }

        // Alterado no disco (mesmo tamanho ou não): a leitura é recusada, sem devolver o conteúdo.
        File.WriteAllText(arquivo, "# Relatórix\n");
        var alterado = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Servico().LerAsync(dono, execucao.Codigo, "relatorio.md", 1));
        Assert.Equal(ArtefatosAppService.ConteudoAlterado, alterado.Message);
        File.WriteAllText(arquivo, "# Relatório\n e mais");
        Assert.Equal(ArtefatosAppService.ConteudoAlterado, (await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Servico().LerAsync(dono, execucao.Codigo, "relatorio.md", 1))).Message);
        File.Delete(arquivo);
        Assert.Equal(ArtefatosAppService.ConteudoAusente, (await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Servico().LerAsync(dono, execucao.Codigo, "relatorio.md", 1))).Message);
    }

    [Fact]
    public async Task LinkNoLugarDoConteudoERecusadoNaLeitura()
    {
        if (OperatingSystem.IsWindows()) return;
        var (execucao, etapa, sessao) = ledger.EtapaEmExecucao(dono);
        var entregue = await Servico().EntregarSobPosseAsync(posse, etapa.Id, sessao.Numero, "a.txt", Utf8("conteúdo"));
        var arquivo = Path.Combine(DiretorioDoConteudo, entregue.Sha256[..2], entregue.Sha256);
        var copia = Path.Combine(raiz, "copia.txt");
        File.Move(arquivo, copia);
        File.CreateSymbolicLink(arquivo, copia);
        Assert.Equal(ArtefatosAppService.ConteudoAlterado, (await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Servico().LerAsync(dono, execucao.Codigo, "a.txt", null))).Message);
    }

    [Fact]
    public async Task EntregaRepetidaNaoCriaVersaoNovaEConteudoNovoCria()
    {
        var (execucao, etapa, sessao) = ledger.EtapaEmExecucao(dono);
        var servico = Servico();
        await servico.EntregarSobPosseAsync(posse, etapa.Id, sessao.Numero, "proposta.md", Utf8("v1\n"));
        var repetida = await servico.EntregarSobPosseAsync(posse, etapa.Id, sessao.Numero, "proposta.md", Utf8("v1\n"));
        Assert.Equal((1, false), (repetida.Versao, repetida.Nova));
        Assert.Single(ledger.Artefatos.Itens);
        var segunda = await servico.EntregarSobPosseAsync(posse, etapa.Id, sessao.Numero, "proposta.md", Utf8("v1\nv2\n"));
        Assert.Equal((2, true), (segunda.Versao, segunda.Nova));
        // Voltar ao conteúdo da v1 depois da v2 é uma versão nova: só a última conta para a repetição.
        Assert.Equal(3, (await servico.EntregarSobPosseAsync(posse, etapa.Id, sessao.Numero, "proposta.md", Utf8("v1\n"))).Versao);

        Assert.Equal([1, 2, 3], (await servico.ListarVersoesAsync(dono, execucao.Codigo, "proposta.md")).Select(v => v.Versao));
        var lista = await servico.ListarAsync(dono, execucao.Codigo);
        Assert.Equal(("proposta.md", 3), (lista.Single().Nome, lista.Single().Versao));
        var comparacao = await servico.CompararAsync(dono, execucao.Codigo, "proposta.md", 1, 2);
        Assert.Equal(["  v1", "+ v2"], comparacao.Linhas);
        Assert.Equal(["  v1", "- v2"], (await servico.CompararAsync(dono, execucao.Codigo, "proposta.md", 2, 3)).Linhas);
    }

    [Fact]
    public async Task ConteudoComCredencialNomeInvalidoOuSessaoNaoVinculadaNaoGuardamNada()
    {
        var (_, etapa, sessao) = ledger.EtapaEmExecucao(dono);
        var servico = Servico();
        var credencial = await Assert.ThrowsAsync<ArgumentException>(() => servico.EntregarSobPosseAsync(posse, etapa.Id,
            sessao.Numero, "notas.md", Utf8("password: hunter2hunter2")));
        Assert.Contains("credencial", credencial.Message);
        Assert.DoesNotContain("hunter2", credencial.Message);
        await Assert.ThrowsAsync<ArgumentException>(() => servico.EntregarSobPosseAsync(posse, etapa.Id, sessao.Numero,
            "../fora.md", Utf8("x")));
        await Assert.ThrowsAsync<ArgumentException>(() => servico.EntregarSobPosseAsync(posse, etapa.Id, sessao.Numero,
            "binario.pdf", Utf8("x")));
        Assert.False(Directory.Exists(DiretorioDoConteudo));
        // Outra sessão (S… que não está vinculada à etapa) não entrega.
        var outra = ledger.Sessao(dono);
        await Assert.ThrowsAsync<InvalidOperationException>(() => servico.EntregarSobPosseAsync(posse, etapa.Id, outra.Numero,
            "a.md", Utf8("x")));
        Assert.Empty(ledger.Artefatos.Itens);
    }

    [Fact]
    public async Task OutroDonoNaoListaNemLe()
    {
        var (execucao, etapa, sessao) = ledger.EtapaEmExecucao(dono);
        var servico = Servico();
        await servico.EntregarSobPosseAsync(posse, etapa.Id, sessao.Numero, "relatorio.md", Utf8("dados do dono\n"));
        var outro = new ProprietarioDaExecucao("telegram", 7);
        foreach (var chamada in new Func<Task>[]
                 {
                     () => servico.ListarAsync(outro, execucao.Codigo),
                     () => servico.ListarVersoesAsync(outro, execucao.Codigo, "relatorio.md"),
                     () => servico.LerAsync(outro, execucao.Codigo, "relatorio.md", null),
                     () => servico.CompararAsync(outro, execucao.Codigo, "relatorio.md", 1, 1)
                 })
            Assert.Equal(ArtefatosAppService.ExecucaoNaoEncontrada,
                (await Assert.ThrowsAsync<InvalidOperationException>(chamada)).Message);
        // Mesmo número em outro canal também não é do dono.
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            servico.LerAsync(new ProprietarioDaExecucao("web", 42), execucao.Codigo, "relatorio.md", null));
        // O dono lê; nome inexistente responde como não encontrado.
        Assert.Single(await servico.ListarAsync(dono, execucao.Codigo));
        Assert.Equal(ArtefatosAppService.NaoEncontrado, (await Assert.ThrowsAsync<InvalidOperationException>(() =>
            servico.LerAsync(dono, execucao.Codigo, "outro.md", null))).Message);
    }

    [Fact]
    public async Task LimpezaSoAcontecePedidaESoAlcancaExecucoesEncerradasDoDono()
    {
        var (execucao, etapa, sessao) = ledger.EtapaEmExecucao(dono);
        var servico = Servico();
        var entregue = await servico.EntregarSobPosseAsync(posse, etapa.Id, sessao.Numero, "r.md", Utf8("antigo\n"));
        var arquivo = Path.Combine(DiretorioDoConteudo, entregue.Sha256[..2], entregue.Sha256);
        File.SetLastWriteTimeUtc(arquivo, Agora.UtcDateTime.AddDays(-30));
        // Um conteúdo sem linha, antigo (entrega desfeita), e um recente, que pode ser de uma entrega em curso.
        var orfao = Hash("órfão");
        var conteudo = new ConteudoDeArtefatosEmDisco(DiretorioDoConteudo);
        await conteudo.GravarAsync(orfao, Utf8("órfão"));
        File.SetLastWriteTimeUtc(Path.Combine(DiretorioDoConteudo, orfao[..2], orfao), Agora.UtcDateTime.AddDays(-30));
        var recente = Hash("recente");
        await conteudo.GravarAsync(recente, Utf8("recente"));
        File.SetLastWriteTimeUtc(Path.Combine(DiretorioDoConteudo, recente[..2], recente), Agora.UtcDateTime);

        // Execução ainda ativa: a versão fica.
        Assert.Equal((0, 1, false), Tupla(await servico.LimparAsync(dono, Agora.AddDays(1), aplicar: false)));
        etapa.Concluir(0, Agora);
        execucao.Concluir(Agora);
        // Sem aplicar, só conta; nada some.
        Assert.Equal((1, 2, false), Tupla(await servico.LimparAsync(dono, Agora.AddDays(1), aplicar: false)));
        Assert.Single(ledger.Artefatos.Itens);
        Assert.True(File.Exists(arquivo));
        // Outro dono não alcança as versões deste.
        Assert.Equal(0, (await servico.LimparAsync(new ProprietarioDaExecucao("telegram", 7), Agora.AddDays(1), false)).Versoes);
        Assert.Equal((1, 2, true), Tupla(await servico.LimparAsync(dono, Agora.AddDays(1), aplicar: true)));
        Assert.Empty(ledger.Artefatos.Itens);
        Assert.False(File.Exists(arquivo));
        Assert.True(File.Exists(Path.Combine(DiretorioDoConteudo, recente[..2], recente)));
    }

    private static (int, int, bool) Tupla(LimpezaDeArtefatosDto l) => (l.Versoes, l.Conteudos, l.Aplicada);

    [Fact]
    public async Task ConteudoAlteradoNoDiscoESubstituidoNaEntregaSeguinte()
    {
        var conteudo = new ConteudoDeArtefatosEmDisco(DiretorioDoConteudo);
        var hash = Hash("certo");
        await conteudo.GravarAsync(hash, Utf8("certo"));
        File.WriteAllText(Path.Combine(DiretorioDoConteudo, hash[..2], hash), "errado");
        await conteudo.GravarAsync(hash, Utf8("certo"));
        Assert.Equal("certo", Encoding.UTF8.GetString((await conteudo.LerAsync(hash, 100))!));
        Assert.DoesNotContain(Directory.EnumerateFiles(DiretorioDoConteudo, "*", SearchOption.AllDirectories),
            f => f.EndsWith(".part", StringComparison.Ordinal));
        // Criar a instância não toca no disco.
        _ = new ConteudoDeArtefatosEmDisco(Path.Combine(raiz, "nunca"));
        Assert.False(Directory.Exists(Path.Combine(raiz, "nunca")));
    }

    // ---- arquivo da área da execução ----

    [Fact]
    public void ArquivoForaDaAreaOcultoOuPorLinkERecusado()
    {
        var area = Directory.CreateDirectory(Path.Combine(raiz, "area")).FullName;
        var fora = Directory.CreateDirectory(Path.Combine(raiz, "fora")).FullName;
        File.WriteAllText(Path.Combine(area, "relatorio.md"), "ok\n");
        Directory.CreateDirectory(Path.Combine(area, "docs"));
        File.WriteAllText(Path.Combine(area, "docs", "proposta.md"), "proposta\n");
        File.WriteAllText(Path.Combine(fora, "segredo.md"), "x");
        Directory.CreateDirectory(Path.Combine(area, ".git"));
        File.WriteAllText(Path.Combine(area, ".git", "config.md"), "x");

        Assert.Equal("ok\n", Encoding.UTF8.GetString(ArquivoDaAreaDaExecucao.Ler("relatorio.md", [area])));
        Assert.Equal("proposta\n", Encoding.UTF8.GetString(ArquivoDaAreaDaExecucao.Ler(
            Path.Combine(area, "docs", "proposta.md"), [area])));
        Assert.Contains("fora da área", Assert.Throws<ArgumentException>(() =>
            ArquivoDaAreaDaExecucao.Ler("../fora/segredo.md", [area])).Message);
        Assert.Contains("fora da área", Assert.Throws<ArgumentException>(() =>
            ArquivoDaAreaDaExecucao.Ler(Path.Combine(fora, "segredo.md"), [area])).Message);
        Assert.Contains("ocultos", Assert.Throws<ArgumentException>(() =>
            ArquivoDaAreaDaExecucao.Ler(".git/config.md", [area])).Message);
        Assert.Contains("área de arquivos", Assert.Throws<ArgumentException>(() =>
            ArquivoDaAreaDaExecucao.Ler("relatorio.md", [])).Message);
        Assert.Throws<ArgumentException>(() => ArquivoDaAreaDaExecucao.Ler("nao-existe.md", [area]));
        Assert.Throws<ArgumentException>(() => ArquivoDaAreaDaExecucao.Ler("docs", [area]));
        if (OperatingSystem.IsWindows()) return;
        File.CreateSymbolicLink(Path.Combine(area, "atalho.md"), Path.Combine(fora, "segredo.md"));
        Directory.CreateSymbolicLink(Path.Combine(area, "pasta"), fora);
        File.CreateSymbolicLink(Path.Combine(area, "interno.md"), Path.Combine(area, "relatorio.md"));
        foreach (var link in new[] { "atalho.md", "pasta/segredo.md", "interno.md" })
            Assert.Contains("Links", Assert.Throws<ArgumentException>(() => ArquivoDaAreaDaExecucao.Ler(link, [area])).Message);
    }

    // ---- revisão 1: nomes e origens protegidos ----

    [Theory]
    [InlineData("credentials.json", "protegido")]
    [InlineData("id_rsa.txt", "protegido")]
    [InlineData("id_ed25519.md", "protegido")]
    [InlineData("ghp_0123456789abcdefghij0123.md", "credencial")]
    [InlineData("AKIA0123456789ABCDEF.txt", "credencial")]
    public async Task NomeProtegidoOuComCredencialERecusadoAntesDeGuardar(string nome, string motivo)
    {
        var recusa = ArtefatosAppService.Recusa(nome, Utf8("{}"));
        Assert.Contains(motivo, recusa);
        Assert.DoesNotContain(nome[..8], recusa);
        var (_, etapa, sessao) = ledger.EtapaEmExecucao(dono);
        Assert.Contains(motivo, (await Assert.ThrowsAsync<ArgumentException>(() =>
            Servico().EntregarSobPosseAsync(posse, etapa.Id, sessao.Numero, nome, Utf8("{}")))).Message);
        Assert.False(Directory.Exists(DiretorioDoConteudo));
        Assert.Empty(ledger.Artefatos.Itens);
    }

    [Fact]
    public void ONomeAceitoComoVersaoEAceitoNoEnvioPelaMesmaPoliticaDaAd29()
    {
        // O envio (ArtifactStore) e a versão usam a mesma regra: nenhum nome aceito aqui é recusado lá como protegido.
        foreach (var nome in new[] { "relatorio.md", "credenciais-do-cliente.md", "chaves.csv", "proposta.json" })
        {
            Assert.True(Artefato.NomeValido(nome), nome);
            Assert.False(CaminhosProtegidos.Parece(nome), nome);
        }
        var store = new Dante.Worker.Artifacts.ArtifactStore(Path.Combine(raiz, "envio"), Path.Combine(raiz, "gerados"));
        var origem = Directory.CreateDirectory(Path.Combine(raiz, "origem")).FullName;
        File.WriteAllText(Path.Combine(origem, "credentials.json"), "{}");
        Assert.Contains("protegido", Assert.Throws<Dante.Worker.Artifacts.ArtifactRejectedException>(() =>
            store.Capture(1, "credentials.json", origem)).Message);
    }

    [Fact]
    public void ArquivoProtegidoNaOrigemERecusadoQualquerQueSejaONomeFinal()
    {
        var area = Directory.CreateDirectory(Path.Combine(raiz, "area")).FullName;
        Directory.CreateDirectory(Path.Combine(area, "docs"));
        File.WriteAllText(Path.Combine(area, "credentials.json"), "{\"a\":1}");
        File.WriteAllText(Path.Combine(area, "docs", "id_rsa.txt"), "x");
        File.WriteAllText(Path.Combine(area, "docs", "servidor.pem"), "x");
        foreach (var caminho in new[] { "credentials.json", "docs/id_rsa.txt", "docs/servidor.pem" })
            Assert.Contains("protegido", Assert.Throws<ArgumentException>(() =>
                ArquivoDaAreaDaExecucao.Ler(caminho, [area])).Message);
    }

    [Fact]
    public void LinkAcimaDaRaizDaAreaEAceitoELinkNaPropriaRaizNao()
    {
        if (!OperatingSystem.IsLinux()) return;
        // A raiz vem do host: um diretório acima dela que é link (um /home ligado a outro disco) não impede a leitura.
        var area = Directory.CreateDirectory(Path.Combine(raiz, "real", "area")).FullName;
        File.WriteAllText(Path.Combine(area, "relatorio.md"), "ok\n");
        Directory.CreateSymbolicLink(Path.Combine(raiz, "atalho"), Path.Combine(raiz, "real"));
        Assert.Equal("ok\n", Encoding.UTF8.GetString(ArquivoDaAreaDaExecucao.Ler("relatorio.md",
            [Path.Combine(raiz, "atalho", "area")])));
        // A própria raiz como link, não.
        Directory.CreateSymbolicLink(Path.Combine(raiz, "area-link"), area);
        Assert.Contains("Links", Assert.Throws<ArgumentException>(() =>
            ArquivoDaAreaDaExecucao.Ler("relatorio.md", [Path.Combine(raiz, "area-link")])).Message);
    }

    [Fact]
    public async Task HardLinkEFifoNaAreaSaoRecusadosSemBloquear()
    {
        if (!OperatingSystem.IsLinux()) return;
        var area = Directory.CreateDirectory(Path.Combine(raiz, "area")).FullName;
        var fora = Directory.CreateDirectory(Path.Combine(raiz, "fora")).FullName;
        File.WriteAllText(Path.Combine(fora, "segredo.md"), "de fora\n");
        File.WriteAllText(Path.Combine(area, "proprio.md"), "da área\n");
        Executar("ln", Path.Combine(fora, "segredo.md"), Path.Combine(area, "duplo.md"));
        Executar("ln", Path.Combine(area, "proprio.md"), Path.Combine(area, "outro-nome.md"));
        Executar("mkfifo", Path.Combine(area, "fila.md"));
        foreach (var caminho in new[] { "duplo.md", "outro-nome.md", "proprio.md" })
            Assert.Contains("link físico", Assert.Throws<ArgumentException>(() => ArquivoDaAreaDaExecucao.Ler(caminho, [area])).Message);
        // Um FIFO sem escritor bloquearia uma abertura comum para sempre: aqui a recusa vem na hora.
        var fifo = Task.Run(() => Assert.Throws<ArgumentException>(() => ArquivoDaAreaDaExecucao.Ler("fila.md", [area])));
        Assert.Contains("arquivos comuns", (await fifo.WaitAsync(TimeSpan.FromSeconds(10))).Message);
    }

    [Fact]
    public async Task FifoOuHardLinkNoLugarDoConteudoSaoRecusadosNaLeituraSemBloquear()
    {
        if (!OperatingSystem.IsLinux()) return;
        var (execucao, etapa, sessao) = ledger.EtapaEmExecucao(dono);
        var entregue = await Servico().EntregarSobPosseAsync(posse, etapa.Id, sessao.Numero, "a.txt", Utf8("conteúdo"));
        var arquivo = Path.Combine(DiretorioDoConteudo, entregue.Sha256[..2], entregue.Sha256);
        Executar("ln", arquivo, Path.Combine(raiz, "outro-link"));
        Assert.Equal(ArtefatosAppService.ConteudoAlterado, (await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Servico().LerAsync(dono, execucao.Codigo, "a.txt", null))).Message);
        File.Delete(arquivo);
        Executar("mkfifo", arquivo);
        var leitura = Task.Run(() => Assert.ThrowsAsync<InvalidOperationException>(() =>
            Servico().LerAsync(dono, execucao.Codigo, "a.txt", null)));
        Assert.Equal(ArtefatosAppService.ConteudoAlterado, (await leitura.WaitAsync(TimeSpan.FromSeconds(10))).Message);
        // A entrega seguinte do mesmo conteúdo troca a entrada especial pelo conteúdo certo.
        await Servico().EntregarSobPosseAsync(posse, etapa.Id, sessao.Numero, "a.txt", Utf8("conteúdo"));
        Assert.Equal("conteúdo", Encoding.UTF8.GetString((await Servico().LerAsync(dono, execucao.Codigo, "a.txt", null)).Conteudo));
    }

    // ---- revisão 1: nada é gravado sem o vínculo trabalho, etapa e sessão ----

    [Fact]
    public async Task PosseDeOutraEtapaPosseePerdidaOuSessaoErradaNaoDeixamArquivoNemLinha()
    {
        var (_, etapa, sessao) = ledger.EtapaEmExecucao(dono);
        var posseDaEtapa = posse;
        var outra = ledger.Sessao(dono);
        var servico = Servico();
        Assert.Equal(ArtefatosAppService.SessaoNaoVinculada, (await Assert.ThrowsAsync<InvalidOperationException>(() =>
            servico.EntregarSobPosseAsync(posseDaEtapa, etapa.Id, outra.Numero, "a.md", Utf8("x")))).Message);
        // A posse de um trabalho de outra execução não grava nesta etapa, mesmo com a sessão certa.
        ledger.EtapaEmExecucao(dono);
        var posseDeOutraEtapa = posse;
        Assert.Equal(ArtefatosAppService.PosseDeOutraEtapa, (await Assert.ThrowsAsync<InvalidOperationException>(() =>
            servico.EntregarSobPosseAsync(posseDeOutraEtapa, etapa.Id, sessao.Numero, "a.md", Utf8("x")))).Message);
        // Posse sem trabalho conhecido também não.
        Assert.Equal(ArtefatosAppService.PosseDeOutraEtapa, (await Assert.ThrowsAsync<InvalidOperationException>(() =>
            servico.EntregarSobPosseAsync(new PosseDoTrabalho(Guid.NewGuid(), 1, "worker", Guid.NewGuid()), etapa.Id,
                sessao.Numero, "a.md", Utf8("x")))).Message);
        ledger.PossesPerdidas.Add(posseDaEtapa);
        await Assert.ThrowsAsync<PosseDoTrabalhoPerdidaException>(() =>
            servico.EntregarSobPosseAsync(posseDaEtapa, etapa.Id, sessao.Numero, "a.md", Utf8("x")));
        Assert.False(Directory.Exists(DiretorioDoConteudo));
        Assert.Empty(ledger.Artefatos.Itens);
        // Com o vínculo certo, a mesma entrega grava.
        ledger.PossesPerdidas.Clear();
        Assert.True((await servico.EntregarSobPosseAsync(posseDaEtapa, etapa.Id, sessao.Numero, "a.md", Utf8("x"))).Nova);
    }

    // ---- revisão 1: limpeza e entrega do mesmo conteúdo ----

    [Fact]
    public async Task LimpezaEsperaOCommitDaEntregaDoMesmoConteudoENaoApagaOArquivoDaVersaoNova()
    {
        var (antiga, etapaAntiga, sessaoAntiga) = ledger.EtapaEmExecucao(dono);
        var entregue = await Servico().EntregarSobPosseAsync(posse, etapaAntiga.Id, sessaoAntiga.Numero, "r.md", Utf8("comum\n"));
        var arquivo = Path.Combine(DiretorioDoConteudo, entregue.Sha256[..2], entregue.Sha256);
        etapaAntiga.Concluir(0, Agora.AddDays(-10));
        antiga.Concluir(Agora.AddDays(-10));
        File.SetLastWriteTimeUtc(arquivo, Agora.UtcDateTime.AddDays(-30));
        var (nova, etapaNova, sessaoNova) = ledger.EtapaEmExecucao(dono);
        var posseNova = posse;

        // A limpeza já escolheu o conteúdo antigo (sem referência depois de remover a versão da execução encerrada) e para
        // antes de conferir; a entrega da outra execução, com o mesmo conteúdo, grava o arquivo e, antes do commit, solta a
        // limpeza, que precisa esperar a reserva do hash.
        var listou = new TaskCompletionSource();
        var soltar = new TaskCompletionSource();
        var conteudoDaLimpeza = new ConteudoComPausa(new ConteudoDeArtefatosEmDisco(DiretorioDoConteudo), async () =>
        {
            listou.SetResult();
            await soltar.Task;
        });
        var limpeza = Task.Run(() => Servico(conteudoDaLimpeza).LimparAsync(dono, Agora, aplicar: true));
        await listou.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var esperou = false;
        ledger.AntesDoCommit = async () =>
        {
            soltar.SetResult();
            await Task.Delay(300);
            esperou = !limpeza.IsCompleted;
        };
        var segunda = await Servico().EntregarSobPosseAsync(posseNova, etapaNova.Id, sessaoNova.Numero, "r.md", Utf8("comum\n"));
        ledger.AntesDoCommit = null;
        var resultado = await limpeza.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.True(esperou);
        Assert.Equal((1, 0, true), Tupla(resultado));
        Assert.Equal(entregue.Sha256, segunda.Sha256);
        Assert.True(File.Exists(arquivo));
        Assert.Equal("comum\n", Encoding.UTF8.GetString((await Servico().LerAsync(dono, nova.Codigo, "r.md", null)).Conteudo));
        // O arquivo reaproveitado ganhou data nova: fica fora da carência da próxima limpeza.
        Assert.True(File.GetLastWriteTimeUtc(arquivo) > DateTime.UtcNow.AddMinutes(-5));
    }

    [Fact]
    public async Task LimpezaSelecionaPelaDataDeEncerramentoDaExecucaoNaPreviaENaConfirmacao()
    {
        // Versão de 100 dias numa execução encerrada hoje: fica. Versão de 100 dias numa execução encerrada há 95: sai.
        ledger.Relogio = Agora.AddDays(-100);
        var (hoje, etapaDeHoje, sessaoDeHoje) = ledger.EtapaEmExecucao(dono);
        await Servico().EntregarSobPosseAsync(posse, etapaDeHoje.Id, sessaoDeHoje.Numero, "a.md", Utf8("a\n"));
        var (antiga, etapaAntiga, sessaoAntiga) = ledger.EtapaEmExecucao(dono);
        await Servico().EntregarSobPosseAsync(posse, etapaAntiga.Id, sessaoAntiga.Numero, "b.md", Utf8("b\n"));
        ledger.Relogio = Agora;
        Assert.All(ledger.Artefatos.Itens, a => Assert.Equal(Agora.AddDays(-100), a.CriadoEm));
        etapaDeHoje.Concluir(0, Agora);
        hoje.Concluir(Agora);
        etapaAntiga.Concluir(0, Agora.AddDays(-95));
        antiga.Concluir(Agora.AddDays(-95));

        var previa = await Servico().LimparAsync(dono, Agora.AddDays(-90), aplicar: false);
        var feita = await Servico().LimparAsync(dono, Agora.AddDays(-90), aplicar: true);
        Assert.Equal((1, 1), (previa.Versoes, feita.Versoes));
        Assert.Equal("a.md", Assert.Single(ledger.Artefatos.Itens).Nome);
    }

    // ---- revisão 1: comparação ----

    [Fact]
    public async Task ComparacaoDecideAIgualdadeAntesDoCorteEPreservaLinhasVaziasFinais()
    {
        var (execucao, etapa, sessao) = ledger.EtapaEmExecucao(dono);
        var servico = Servico();
        var iguais = string.Concat(Enumerable.Range(1, 400).Select(i => $"linha {i}\n"));
        async Task Entregar(string texto) =>
            await servico.EntregarSobPosseAsync(posse, etapa.Id, sessao.Numero, "t.txt", Utf8(texto));
        await Entregar(iguais + "original\n");
        await Entregar(iguais + "alterada\n");
        await Entregar(iguais + "alterada\n\n");
        await Entregar((iguais + "alterada\n\n").ReplaceLineEndings("\r\n"));

        // A 401ª linha mudou depois de 400 iguais: aparece, e o trecho igual vira um marcador.
        var depoisDoLimite = await servico.CompararAsync(dono, execucao.Codigo, "t.txt", 1, 2);
        Assert.False(depoisDoLimite.Iguais);
        Assert.Equal(["@ 397 linha(s) iguais", "  linha 398", "  linha 399", "  linha 400", "- original", "+ alterada"],
            depoisDoLimite.Linhas);
        // Uma linha vazia acrescentada no fim é uma linha.
        var vazia = await servico.CompararAsync(dono, execucao.Codigo, "t.txt", 2, 3);
        Assert.False(vazia.Iguais);
        Assert.Equal("+ ", vazia.Linhas[^1]);
        // Só os fins de linha mudaram: sem diferença nas linhas, mas não é o mesmo conteúdo.
        var fins = await servico.CompararAsync(dono, execucao.Codigo, "t.txt", 3, 4);
        Assert.Equal((true, false), (fins.Iguais, fins.MesmoConteudo));
        var mesma = await servico.CompararAsync(dono, execucao.Codigo, "t.txt", 2, 2);
        Assert.Equal((true, true), (mesma.Iguais, mesma.MesmoConteudo));

        await using var provider = new ServiceCollection().AddScoped<IArtefatosAppService>(_ => Servico()).BuildServiceProvider();
        var telegram = new TelegramArtefatos(provider.GetRequiredService<IServiceScopeFactory>(),
            NullLogger<TelegramArtefatos>.Instance);
        var texto = (await telegram.AtenderAsync(42, $"comparar {execucao.Codigo} t.txt 1 2", default)).Texto!;
        Assert.Contains("+ alterada", texto);
        Assert.DoesNotContain("sem diferenças", texto);
        Assert.Contains("fins de linha", (await telegram.AtenderAsync(42, $"comparar {execucao.Codigo} t.txt 3 4", default)).Texto);
        Assert.EndsWith("(sem diferenças)", (await telegram.AtenderAsync(42, $"comparar {execucao.Codigo} t.txt 2 2", default)).Texto);
    }

    [Fact]
    public void ComparacaoCortadaContinuaDiferente()
    {
        var antes = Enumerable.Range(0, 900).Select(i => $"a{i}").ToArray();
        var depois = Enumerable.Range(0, 900).Select(i => $"b{i}").ToArray();
        var (linhas, iguais, cortada) = ArtefatosAppService.Comparar(antes, depois);
        Assert.Equal((false, true, ArtefatosAppService.MaximoDeLinhasNaComparacao), (iguais, cortada, linhas.Count));
        Assert.Equal(["a", "b"], ArtefatosAppService.Linhas(Utf8("a\nb\n")));
        Assert.Equal(["a", "b", "", ""], ArtefatosAppService.Linhas(Utf8("a\r\nb\r\n\r\n\r\n")));
        Assert.Empty(ArtefatosAppService.Linhas([]));
    }

    // ---- revisão 1: só o chat privado do dono ----

    [Fact]
    public async Task ArtefatosSoRespondemEEnviamNoChatPrivadoDoDono()
    {
        var (execucao, etapa, sessao) = ledger.EtapaEmExecucao(dono);
        await Servico().EntregarSobPosseAsync(posse, etapa.Id, sessao.Numero, "relatorio.md", Utf8("um\n"));
        var consultas = 0;
        await using var provider = new ServiceCollection().AddScoped<IArtefatosAppService>(_ =>
        {
            consultas++;
            return Servico();
        }).BuildServiceProvider();
        var api = new BotDeTeste();
        var options = Microsoft.Extensions.Options.Options.Create(new TelegramOptions
        {
            BotToken = "test", AllowedUserIds = "42", AgentWorkingDirectory = raiz
        });
        var store = new Dante.Worker.Artifacts.ArtifactStore(Path.Combine(raiz, "envio"), Path.Combine(raiz, "gerados"));
        var delivery = new TelegramDeliveryService(api, NullLogger<TelegramDeliveryService>.Instance, store);
        var runner = new SemAgente();
        using var servico = new TelegramPollingService(api, options, new TelegramUserAuthorizer(options), runner, runner,
            new Dante.Worker.Jobs.JobRegistry(), NullLogger<TelegramPollingService>.Instance, delivery: delivery, artifacts: store,
            artefatosVersionados: new TelegramArtefatos(provider.GetRequiredService<IServiceScopeFactory>(),
                NullLogger<TelegramArtefatos>.Instance));
        await servico.StartAsync(CancellationToken.None);
        try
        {
            // Num grupo, o dono autorizado não recebe lista, comparação nem arquivo, nem no grupo nem no privado.
            foreach (var pedido in new[] { execucao.Codigo, $"enviar {execucao.Codigo} relatorio.md",
                         $"comparar {execucao.Codigo} relatorio.md 1 1" })
            {
                api.Enviar(-1001, 42, "/artefatos " + pedido);
                Assert.Equal((-1001L, TelegramArtefatos.SoNoPrivado), await api.ProximaAsync());
            }
            Assert.Equal(0, consultas);

            // No privado (o chat do próprio dono), o texto e o documento vão para ele.
            api.Enviar(42, 42, $"/artefatos enviar {execucao.Codigo} relatorio.md");
            var (chat, texto) = await api.ProximaAsync();
            Assert.Equal(42L, chat);
            Assert.StartsWith("Enviando relatorio.md v1", texto);
            for (var i = 0; i < 200 && api.Envios.IsEmpty; i++) await Task.Delay(50);
            Assert.Equal((42L, "relatorio.md"), Assert.Single(api.Envios));
        }
        finally
        {
            await servico.StopAsync(CancellationToken.None);
        }
    }

    private static void Executar(string programa, params string[] argumentos)
    {
        var inicio = new System.Diagnostics.ProcessStartInfo(programa) { RedirectStandardError = true };
        foreach (var argumento in argumentos) inicio.ArgumentList.Add(argumento);
        using var processo = System.Diagnostics.Process.Start(inicio)!;
        processo.WaitForExit();
        Assert.Equal(0, processo.ExitCode);
    }

    // O diretório de conteúdo real, com uma pausa depois de listar os candidatos da limpeza.
    private sealed class ConteudoComPausa(IConteudoDeArtefatos real, Func<Task> depoisDeListar) : IConteudoDeArtefatos
    {
        public Task GravarAsync(string sha256, ReadOnlyMemory<byte> conteudo, CancellationToken cancellationToken = default) =>
            real.GravarAsync(sha256, conteudo, cancellationToken);
        public Task<byte[]?> LerAsync(string sha256, long tamanhoMaximo, CancellationToken cancellationToken = default) =>
            real.LerAsync(sha256, tamanhoMaximo, cancellationToken);
        public async Task<IReadOnlyList<string>> ListarAnterioresAAsync(DateTimeOffset instante,
            CancellationToken cancellationToken = default)
        {
            var lista = await real.ListarAnterioresAAsync(instante, cancellationToken);
            await depoisDeListar();
            return lista;
        }
        public Task<bool> ApagarAsync(string sha256, CancellationToken cancellationToken = default) =>
            real.ApagarAsync(sha256, cancellationToken);
        public Task<IAsyncDisposable> ReservarAsync(string sha256, CancellationToken cancellationToken = default) =>
            real.ReservarAsync(sha256, cancellationToken);
    }

    private sealed class BotDeTeste : ITelegramBotApi
    {
        private readonly System.Threading.Channels.Channel<TelegramUpdate> updates =
            System.Threading.Channels.Channel.CreateUnbounded<TelegramUpdate>();
        private readonly System.Threading.Channels.Channel<(long, string)> mensagens =
            System.Threading.Channels.Channel.CreateUnbounded<(long, string)>();
        private long proximo;

        public System.Collections.Concurrent.ConcurrentQueue<(long Chat, string Nome)> Envios { get; } = new();

        public void Enviar(long chat, long usuario, string texto) => updates.Writer.TryWrite(new TelegramUpdate(
            Interlocked.Increment(ref proximo), new TelegramMessage(new TelegramChat(chat), texto, new TelegramUser(usuario), proximo)));

        public async Task<(long Chat, string Texto)> ProximaAsync() =>
            await mensagens.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));

        public async Task<IReadOnlyList<TelegramUpdate>> GetUpdatesAsync(long offset, CancellationToken cancellationToken) =>
            [await updates.Reader.ReadAsync(cancellationToken)];

        public Task SendMessageAsync(long chatId, string text, CancellationToken cancellationToken)
        {
            mensagens.Writer.TryWrite((chatId, text));
            return Task.CompletedTask;
        }

        public Task SendFileAsync(long chatId, TelegramFileUpload upload, CancellationToken cancellationToken)
        {
            Envios.Enqueue((chatId, upload.FileName));
            return Task.CompletedTask;
        }
    }

    private sealed class SemAgente : Dante.Application.Agentes.ICodexRunner, Dante.Application.Agentes.IClaudeRunner
    {
        public Task<Dante.Application.Agentes.AgentProcessResult> RunAsync(string prompt, string workingDirectory,
            CancellationToken cancellationToken = default, bool generalMode = false,
            IReadOnlyDictionary<string, string>? environment = null, string? model = null, string? effort = null,
            IReadOnlyList<Dante.Application.Anexos.Attachment>? attachments = null, IReadOnlyList<string>? additionalDirectories = null) =>
            throw new InvalidOperationException("Nenhum agente deve rodar nestes testes.");
    }

    // ---- adaptador do Telegram: transporte e formatação, sem regra ----

    [Fact]
    public async Task ComandoDoTelegramSoAlcancaODonoEEnviaSoOConteudoConferido()
    {
        var (execucao, etapa, sessao) = ledger.EtapaEmExecucao(dono);
        await Servico().EntregarSobPosseAsync(posse, etapa.Id, sessao.Numero, "relatorio.md", Utf8("um\n"));
        await Servico().EntregarSobPosseAsync(posse, etapa.Id, sessao.Numero, "relatorio.md", Utf8("um\ndois\n"));
        await using var provider = new ServiceCollection().AddScoped<IArtefatosAppService>(_ => Servico()).BuildServiceProvider();
        var telegram = new TelegramArtefatos(provider.GetRequiredService<IServiceScopeFactory>(),
            NullLogger<TelegramArtefatos>.Instance);

        Assert.Contains("relatorio.md v2", (await telegram.AtenderAsync(42, execucao.Codigo, default)).Texto);
        Assert.Contains("v1 ·", (await telegram.AtenderAsync(42, $"{execucao.Codigo} relatorio.md", default)).Texto);
        var enviado = await telegram.AtenderAsync(42, $"enviar {execucao.Codigo} relatorio.md v1", default);
        Assert.Equal(("um\n", 1), (Encoding.UTF8.GetString(enviado.Arquivo!.Conteudo), enviado.Arquivo.Artefato.Versao));
        Assert.Contains("+ dois", (await telegram.AtenderAsync(42, $"comparar {execucao.Codigo} relatorio.md 1 2", default)).Texto);
        // Outro usuário recebe o mesmo que para uma execução inexistente, e nada para enviar.
        var outro = await telegram.AtenderAsync(7, $"enviar {execucao.Codigo} relatorio.md", default);
        Assert.Equal((ArtefatosAppService.ExecucaoNaoEncontrada, null), (outro.Texto, outro.Arquivo));
        // Limpeza só com dias válidos, e só conta sem confirmar.
        Assert.Equal(TelegramArtefatos.Uso, (await telegram.AtenderAsync(42, "limpar 0", default)).Texto);
        Assert.StartsWith("A limpeza apagaria 0", (await telegram.AtenderAsync(42, "limpar 30", default)).Texto);
        Assert.Single(ledger.Artefatos.Itens.Where(a => a.NumeroDaVersao == 1));
    }

    // ---- catálogo do dante_coordenacao ----

    [Fact]
    public void EntregarArtefatoSoNaOrigemENaSubordinadaComPoliticaNuncaESemCampoDeIdentidade()
    {
        Assert.Contains(ServidorMcpDeCoordenacao.EntregarArtefato, Nomes(PerfilDeCoordenacao.Origem));
        Assert.Contains(ServidorMcpDeCoordenacao.EntregarArtefato, Nomes(PerfilDeCoordenacao.Delegacao));
        foreach (var perfil in new[] { PerfilDeCoordenacao.Revisao, PerfilDeCoordenacao.Planejamento, PerfilDeCoordenacao.Sintese })
            Assert.DoesNotContain(ServidorMcpDeCoordenacao.EntregarArtefato, Nomes(perfil));
        Assert.Equal(PoliticaDeAprovacao.Nunca, CatalogoDeAcoes.Obter("dante_coordenacao.entregar_artefato")!.Politica);
        var schema = ServidorMcpDeCoordenacao.Lista(PerfilDeCoordenacao.Delegacao)["tools"]!.AsArray()
            .Single(f => (string?)f!["name"] == ServidorMcpDeCoordenacao.EntregarArtefato)!["inputSchema"]!;
        Assert.Equal(["nome", "conteudo", "caminho"], schema["properties"]!.AsObject().Select(p => p.Key));
        Assert.False((bool)schema["additionalProperties"]!);
        Assert.Throws<ArgumentException>(() => ServidorMcpDeCoordenacao.Validar(ServidorMcpDeCoordenacao.EntregarArtefato,
            JsonSerializer.SerializeToElement(new { nome = "a.md", conteudo = "x", execucao = "E1" }), PerfilDeCoordenacao.Origem));
    }

    private static IReadOnlyList<string> Nomes(PerfilDeCoordenacao perfil) =>
        ServidorMcpDeCoordenacao.Catalogo(perfil).Select(f => f.Nome).ToArray();

    private static string Hash(string texto) => Convert.ToHexStringLower(SHA256.HashData(Utf8(texto)));

    // ---- ledger em memória: só o que o caso de uso usa; o resto falha alto ----

    private sealed class Ledger
    {
        public List<Execucao> ListaDeExecucoes { get; } = [];
        public List<EtapaDaExecucao> ListaDeEtapas { get; } = [];
        public List<SessaoDeAgente> ListaDeSessoes { get; } = [];
        public List<PosseDoTrabalho> PossesUsadas { get; } = [];
        public HashSet<PosseDoTrabalho> PossesPerdidas { get; } = [];
        public Dictionary<Guid, TrabalhoDaFila> Trabalhos { get; } = [];
        public ArtefatosEmMemoria Artefatos { get; }
        public IFilaDeTrabalho Fila { get; }
        public IExecucaoRepository Execucoes { get; }
        public IEtapaDaExecucaoRepository Etapas { get; }
        public ISessaoDeAgenteRepository Sessoes { get; }
        public IUnitOfWorkDaOrquestracao Unidade { get; }
        public PosseDoTrabalho Posse { get; private set; } = new(Guid.NewGuid(), 1, "worker", Guid.NewGuid());
        // O relógio da fila; os testes da limpeza o movem.
        public DateTimeOffset Relogio { get; set; } = Agora;
        // Chamado depois da gravação sob posse e antes do commit, com a reserva da entrega ainda mantida.
        public Func<Task>? AntesDoCommit { get; set; }
        // As linhas gravadas dentro de uma posse só ficam visíveis no commit, como na transação real.
        public AsyncLocal<List<Artefato>?> Transacao { get; } = new();
        private long numero;

        public Ledger()
        {
            Artefatos = new ArtefatosEmMemoria(this);
            Fila = Stub<IFilaDeTrabalho>(new()
            {
                ["get_Agora"] = _ => Relogio,
                ["GravarComPosseAsync"] = a => GravarComPosseAsync((PosseDoTrabalho)a[0]!, (Func<CancellationToken, Task>)a[1]!),
                ["ObterPorIdAsync"] = a => Task.FromResult(Trabalhos.GetValueOrDefault((Guid)a[0]!))
            });
            Execucoes = Stub<IExecucaoRepository>(new()
            {
                ["ObterPorIdAsync"] = a => Task.FromResult(ListaDeExecucoes.SingleOrDefault(e => e.Id == (Guid)a[0]!)),
                ["ConsultarPorNumeroAsync"] = a => Task.FromResult(ListaDeExecucoes.SingleOrDefault(e => e.Numero == (long)a[0]!))
            });
            Etapas = Stub<IEtapaDaExecucaoRepository>(new()
            {
                ["ObterPorIdAsync"] = a => Task.FromResult(ListaDeEtapas.SingleOrDefault(e => e.Id == (Guid)a[0]!))
            });
            Sessoes = Stub<ISessaoDeAgenteRepository>(new()
            {
                ["ObterPorNumeroAsync"] = a => Task.FromResult(ListaDeSessoes.SingleOrDefault(s => s.Numero == (long)a[0]!))
            });
            Unidade = Stub<IUnitOfWorkDaOrquestracao>(new() { ["SalvarAlteracoesAsync"] = _ => Artefatos.Salvar() });
        }

        // Posse perdida recusa antes da gravação, como a fila real (FOR UPDATE com a posse conferida).
        private async Task GravarComPosseAsync(PosseDoTrabalho posse, Func<CancellationToken, Task> gravacao)
        {
            if (PossesPerdidas.Contains(posse)) throw new PosseDoTrabalhoPerdidaException();
            PossesUsadas.Add(posse);
            var transacao = new List<Artefato>();
            Transacao.Value = transacao;
            try
            {
                await gravacao(CancellationToken.None);
                if (AntesDoCommit is { } antes) await antes();
            }
            finally
            {
                Transacao.Value = null;
            }
            Artefatos.Confirmar(transacao);
        }

        public SessaoDeAgente Sessao(ProprietarioDaExecucao dono)
        {
            var sessao = new SessaoDeAgente(++numero, AgentKind.Claude, dono.Canal, dono.IdDoUsuario, "{}",
                AgentPermissionProfile.Plan, Agora);
            ListaDeSessoes.Add(sessao);
            return sessao;
        }

        public (Execucao, EtapaDaExecucao, SessaoDeAgente) EtapaEmExecucao(ProprietarioDaExecucao dono)
        {
            var execucao = new Execucao(++numero, TipoDeExecucao.Tarefa, dono.Canal, dono.IdDoUsuario, "{}", "objetivo", Agora,
                idVersaoDoAgente: Guid.NewGuid());
            execucao.Iniciar(Agora);
            var etapa = new EtapaDaExecucao(execucao, 1, TipoDeEtapa.TurnoDeAgente, false, PoliticaDeRetomada.Automatica, Agora,
                AgentKind.Claude);
            etapa.TornarPronta([]);
            etapa.Iniciar(Agora);
            var sessao = Sessao(dono);
            etapa.VincularSessao(sessao, null);
            ListaDeExecucoes.Add(execucao);
            ListaDeEtapas.Add(etapa);
            // O trabalho reivindicado desta etapa, e a posse dele.
            Posse = new PosseDoTrabalho(Guid.NewGuid(), 1, "worker", Guid.NewGuid());
            Trabalhos[Posse.IdTrabalho] = TrabalhoDaFila.AvancarExecucao(execucao, etapa, "avancar:" + execucao.Codigo, Agora);
            return (execucao, etapa, sessao);
        }
    }

    // Gravação só no SalvarAlteracoesAsync, como a unidade de trabalho real, e, dentro de uma posse, só no commit dela; a
    // chave única de versão é conferida.
    private sealed class ArtefatosEmMemoria(Ledger ledger) : IArtefatoRepository
    {
        private readonly List<Artefato> pendentes = [];
        private readonly List<Artefato> removidos = [];
        public List<Artefato> Itens { get; } = [];

        public Task Salvar()
        {
            if (ledger.Transacao.Value is { } transacao)
            {
                transacao.AddRange(pendentes);
                pendentes.Clear();
                return Task.CompletedTask;
            }
            Confirmar([.. pendentes]);
            pendentes.Clear();
            Itens.RemoveAll(removidos.Contains);
            removidos.Clear();
            return Task.CompletedTask;
        }

        public void Confirmar(IReadOnlyList<Artefato> novos)
        {
            lock (Itens)
            {
                foreach (var novo in novos)
                    if (Itens.Any(a => a.IdExecucao == novo.IdExecucao && a.Nome == novo.Nome && a.NumeroDaVersao == novo.NumeroDaVersao))
                        throw new ConflitoDeConcorrenciaException();
                Itens.AddRange(novos);
            }
        }

        public Task<Artefato?> ObterPorIdAsync(Guid id, CancellationToken cancellationToken = default) =>
            Task.FromResult(Itens.SingleOrDefault(a => a.Id == id));
        public Task AdicionarAsync(Artefato entidade, CancellationToken cancellationToken = default)
        {
            pendentes.Add(entidade);
            return Task.CompletedTask;
        }
        public void Atualizar(Artefato entidade) => throw new NotSupportedException("Versão de artefato é imutável.");
        public void Remover(Artefato entidade) => removidos.Add(entidade);

        public Task<Artefato?> ObterUltimaAsync(Guid idExecucao, string nome, CancellationToken cancellationToken = default) =>
            Task.FromResult(Itens.Where(a => a.IdExecucao == idExecucao && a.Nome == nome).MaxBy(a => a.NumeroDaVersao));
        public Task<Artefato?> ObterVersaoAsync(Guid idExecucao, string nome, int numeroDaVersao,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(Itens.SingleOrDefault(a => a.IdExecucao == idExecucao && a.Nome == nome && a.NumeroDaVersao == numeroDaVersao));
        public Task<IReadOnlyList<Artefato>> ListarDaExecucaoAsync(Guid idExecucao, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<Artefato>>(Itens.Where(a => a.IdExecucao == idExecucao).ToArray());
        public Task<IReadOnlyList<Artefato>> ListarParaLimpezaAsync(string canal, long idDoDono, DateTimeOffset anteriorA,
            CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<Artefato>>(Itens.Where(a => a.MesmoDono(canal, idDoDono) &&
                ledger.ListaDeExecucoes.Single(e => e.Id == a.IdExecucao) is { Terminal: true, EncerradaEm: { } encerrada } &&
                encerrada < anteriorA).ToArray());
        public Task<IReadOnlySet<string>> HashesEmUsoAsync(IReadOnlyCollection<string> hashes, IReadOnlyCollection<Guid> exceto,
            CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlySet<string>>(Itens.Where(a => hashes.Contains(a.Sha256) && !exceto.Contains(a.Id))
                .Select(a => a.Sha256).ToHashSet());
    }

    private static T Stub<T>(Dictionary<string, Func<object?[], object?>> metodos) where T : class
    {
        var proxy = DispatchProxy.Create<T, Proxy>();
        ((Proxy)(object)proxy).Metodos = metodos;
        return proxy;
    }

    public class Proxy : DispatchProxy
    {
        internal Dictionary<string, Func<object?[], object?>> Metodos { get; set; } = [];

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) =>
            Metodos.TryGetValue(targetMethod!.Name, out var metodo)
                ? metodo(args ?? [])
                : throw new NotSupportedException($"{targetMethod.DeclaringType?.Name}.{targetMethod.Name} não é usado aqui.");
    }
}
