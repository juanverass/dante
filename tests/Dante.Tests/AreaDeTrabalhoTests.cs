using System.Diagnostics;
using Dante.Application.Agentes;
using Dante.Application.Contextos;
using Dante.Application.Execucoes;
using Dante.Domain.Agentes;
using Dante.Domain.Execucoes;
using Dante.Infrastructure.Agentes;
using Dante.Infrastructure.Agentes.Sandbox;
using Dante.Worker.Brain;
using Dante.Worker.Sessions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

namespace Dante.Tests;

// #414 (AD-107) sem bubblewrap: guarda de escrita com a área de trabalho, áreas no disco (fora de repositório, exclusivas,
// preservadas na interrupção e liberadas só pelo dono), limite que encerra a etapa, montagem e recusas do sandbox, driver
// e registro das sessões. A evidência com o sandbox real está em AreaDeTrabalhoSandboxRealTests (DANTE_TEST_OS_SANDBOX=1).
[System.Runtime.Versioning.SupportedOSPlatform("linux")]
public sealed class AreaDeTrabalhoTests : IDisposable
{
    private readonly string raiz = Path.Combine(Path.GetTempPath(), "dat-" + Guid.NewGuid().ToString("N")[..8]);

    public AreaDeTrabalhoTests() => Directory.CreateDirectory(raiz);

    public void Dispose() => EstadoDoSandbox.RemoverSemSeguirLinks(raiz);

    private string Areas => Path.Combine(raiz, "areas");

    private AreasDeTrabalhoDasExecucoes Store(long bytes = 1024L * 1024, int arquivos = 100) =>
        new(new OpcoesDasAreasDeTrabalho { Raiz = Areas, LimiteDeBytes = bytes, LimiteDeArquivos = arquivos },
            [Path.Combine(raiz, "workspace"), Path.Combine(raiz, "repos", "dante")]);

    // ---- guarda de escrita

    [Fact]
    public void GuardaAceitaAreaProntaDaPropriaExecucaoESemNenhumaRecusa()
    {
        var (execucao, etapa) = EscritaEmWorktreeTests.Tarefa();
        var area = new AreaDeTrabalhoDaExecucaoDto(execucao.Id, "/areas/x/area", EstadoDaAreaDeTrabalho.Pronta, []);
        GuardaDeEscrita.Exigir(execucao, etapa, AgentPermissionProfile.Auto, area: area);

        // Sem worktree nem área, a recusa de sempre.
        Assert.Throws<EscritaSemWorktreeException>(() => GuardaDeEscrita.Exigir(execucao, etapa, AgentPermissionProfile.Auto));
        Assert.Throws<EscritaSemWorktreeException>(() => GuardaDeEscrita.Exigir(execucao, etapa, AgentPermissionProfile.Auto, []));
        Assert.Contains("outra execução", Assert.Throws<EscritaSemWorktreeException>(() => GuardaDeEscrita.Exigir(execucao, etapa,
            AgentPermissionProfile.Auto, area: area with { IdExecucao = Guid.NewGuid() })).Message);
        Assert.Contains("confirmação do dono", Assert.Throws<EscritaSemWorktreeException>(() => GuardaDeEscrita.Exigir(execucao,
            etapa, AgentPermissionProfile.Auto, area: area with { Estado = EstadoDaAreaDeTrabalho.Interrompida })).Message);
        Assert.Contains("em uso", Assert.Throws<EscritaSemWorktreeException>(() => GuardaDeEscrita.Exigir(execucao, etapa,
            AgentPermissionProfile.Auto, area: area with { Estado = EstadoDaAreaDeTrabalho.EmUso })).Message);
        Assert.Contains("limite de 3 arquivos", Assert.Throws<EscritaSemWorktreeException>(() => GuardaDeEscrita.Exigir(execucao,
            etapa, AgentPermissionProfile.Auto, area: area with
            {
                Estado = EstadoDaAreaDeTrabalho.AcimaDoLimite, Motivo = "a área de trabalho passou do limite de 3 arquivos"
            })).Message);
        // Nunca junto com worktrees, e nunca em plan.
        var worktree = new WorktreeDaExecucaoDto(Guid.NewGuid(), execucao.Id, "@dante", true, "/w/dante/E1", "/repos/dante",
            "dante/dev/e1", "0123456789abcdef0123456789abcdef01234567", EstadoDaReservaDeWorktree.Pronta, null);
        Assert.Throws<EscritaSemWorktreeException>(() => GuardaDeEscrita.Exigir(execucao, etapa, AgentPermissionProfile.Auto,
            [worktree], area));
        Assert.Throws<InvalidOperationException>(() => GuardaDeEscrita.Exigir(execucao, etapa, AgentPermissionProfile.Plan, area: area));
    }

    // ---- áreas no disco

    [Fact]
    public void CadaExecucaoTemAreaPropriaForaDoQueOSandboxMontaSoDoDono()
    {
        var areas = Store();
        var (a, b) = (Guid.NewGuid(), Guid.NewGuid());
        var primeira = areas.Preparar(a, []);
        var segunda = areas.Preparar(b, []);
        Assert.Equal((EstadoDaAreaDeTrabalho.Pronta, EstadoDaAreaDeTrabalho.Pronta), (primeira.Estado, segunda.Estado));
        Assert.Equal(Path.Combine(Areas, a.ToString("N"), "area"), primeira.Caminho);
        Assert.NotEqual(primeira.Caminho, segunda.Caminho);
        Assert.False(CaminhosDoSandbox.Contem(primeira.Caminho, segunda.Caminho) || CaminhosDoSandbox.Contem(segunda.Caminho, primeira.Caminho));
        Assert.Empty(primeira.Entradas);
        // O estado fica fora de area/, que é o único diretório montado; raiz e área só do dono.
        Assert.False(File.Exists(Path.Combine(primeira.Caminho, "estado")));
        Assert.True(File.Exists(Path.Combine(Areas, a.ToString("N"), "estado")));
        foreach (var diretorio in new[] { Areas, Path.Combine(Areas, a.ToString("N")), primeira.Caminho })
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute, new DirectoryInfo(diretorio).UnixFileMode);
        Assert.True(AreasDeTrabalhoDasExecucoes.CaminhoDeArea(Areas, primeira.Caminho));
        Assert.False(AreasDeTrabalhoDasExecucoes.CaminhoDeArea(Areas, Path.Combine(Areas, a.ToString("N"))));
        Assert.False(AreasDeTrabalhoDasExecucoes.CaminhoDeArea(Areas, Path.Combine(raiz, "outra", a.ToString("N"), "area")));

        // Reabrir não apaga o que a escrita deixou.
        File.WriteAllText(Path.Combine(primeira.Caminho, "relatorio.md"), "feito");
        Assert.Equal("feito", File.ReadAllText(Path.Combine(areas.Preparar(a, []).Caminho, "relatorio.md")));
    }

    [Fact]
    public void RaizDentroDeRepositorioDoWorkspaceOuComLinkRecusa()
    {
        var repositorio = Path.Combine(raiz, "repos", "outro");
        Directory.CreateDirectory(Path.Combine(repositorio, ".git"));
        Assert.Contains("repositório Git", Assert.Throws<InvalidOperationException>(() =>
            new AreasDeTrabalhoDasExecucoes(new OpcoesDasAreasDeTrabalho { Raiz = Path.Combine(repositorio, "areas") }, [])).Message);
        // Um checkout com .git em arquivo (worktree) também conta.
        var worktree = Path.Combine(raiz, "w", "E1");
        Directory.CreateDirectory(worktree);
        File.WriteAllText(Path.Combine(worktree, ".git"), "gitdir: /x\n");
        Assert.Throws<InvalidOperationException>(() =>
            new AreasDeTrabalhoDasExecucoes(new OpcoesDasAreasDeTrabalho { Raiz = Path.Combine(worktree, "areas") }, []));
        // Workspace geral e repositórios cadastrados, nos dois sentidos.
        var workspace = Path.Combine(raiz, "workspace");
        Assert.Throws<InvalidOperationException>(() =>
            new AreasDeTrabalhoDasExecucoes(new OpcoesDasAreasDeTrabalho { Raiz = Path.Combine(workspace, "areas") }, [workspace]));
        Assert.Throws<InvalidOperationException>(() =>
            new AreasDeTrabalhoDasExecucoes(new OpcoesDasAreasDeTrabalho { Raiz = raiz }, [workspace]));
        // Link no caminho da raiz.
        Directory.CreateDirectory(Path.Combine(raiz, "real"));
        Directory.CreateSymbolicLink(Path.Combine(raiz, "link"), Path.Combine(raiz, "real"));
        Assert.Throws<InvalidOperationException>(() =>
            new AreasDeTrabalhoDasExecucoes(new OpcoesDasAreasDeTrabalho { Raiz = Path.Combine(raiz, "link", "areas") }, []));
        Assert.False(Directory.Exists(Path.Combine(raiz, "real", "areas")));
    }

    [Fact]
    public void OcupacaoEExclusivaEInterrupcaoFicaPreservadaAteODonoConfirmar()
    {
        var areas = Store();
        var id = Guid.NewGuid();
        var area = areas.Preparar(id, []);
        using (var ocupacao = areas.Ocupar(area))
        {
            File.WriteAllText(Path.Combine(area.Caminho, "parcial.txt"), "metade");
            Assert.Equal(EstadoDaAreaDeTrabalho.EmUso, areas.Preparar(id, []).Estado);
            Assert.Contains("em uso", Assert.Throws<InvalidOperationException>(() => areas.Ocupar(area)).Message);
            Assert.False(areas.ConfirmarContinuacao(id));
            // Descartada sem Liberar: como o Worker que cai no meio da escrita.
        }
        var interrompida = areas.Preparar(id, []);
        Assert.Equal(EstadoDaAreaDeTrabalho.Interrompida, interrompida.Estado);
        Assert.Equal("metade", File.ReadAllText(Path.Combine(interrompida.Caminho, "parcial.txt")));
        Assert.Throws<InvalidOperationException>(() => areas.Ocupar(interrompida));
        // Um Worker novo vê o mesmo estado: nada fica em memória.
        Assert.Equal(EstadoDaAreaDeTrabalho.Interrompida, Store().Preparar(id, []).Estado);

        Assert.True(areas.ConfirmarContinuacao(id));
        Assert.False(areas.ConfirmarContinuacao(id));
        var pronta = areas.Preparar(id, []);
        Assert.Equal(EstadoDaAreaDeTrabalho.Pronta, pronta.Estado);
        Assert.Equal("metade", File.ReadAllText(Path.Combine(pronta.Caminho, "parcial.txt")));

        using (var ocupacao = areas.Ocupar(pronta)) Liberar(ocupacao, concluida: false);
        Assert.Equal(EstadoDaAreaDeTrabalho.Interrompida, areas.Preparar(id, []).Estado);
        Assert.True(areas.ConfirmarContinuacao(id));
        using (var ocupacao = areas.Ocupar(areas.Preparar(id, []))) Liberar(ocupacao, concluida: true);
        Assert.Equal(EstadoDaAreaDeTrabalho.Pronta, areas.Preparar(id, []).Estado);
        Assert.False(areas.ConfirmarContinuacao(Guid.NewGuid()));
    }

    [Fact]
    public void EntradasSoDeExecucoesAnterioresProntasELivres()
    {
        var areas = Store();
        var (anterior, atual, emAndamento) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        using (var ocupacao = areas.Ocupar(areas.Preparar(anterior, []))) Liberar(ocupacao, concluida: true);
        var area = areas.Preparar(atual, [anterior]);
        Assert.Equal([Path.Combine(Areas, anterior.ToString("N"), "area")], area.Entradas);

        Assert.Throws<InvalidOperationException>(() => areas.Preparar(atual, [atual]));
        Assert.Throws<InvalidOperationException>(() => areas.Preparar(atual, [anterior, anterior]));
        Assert.Throws<InvalidOperationException>(() => areas.Preparar(atual, [Guid.NewGuid()]));
        var outra = areas.Preparar(emAndamento, []);
        using (areas.Ocupar(outra))
        {
            // Em uso por outra execução agora: nunca entra, nem depois de preparada.
            Assert.Throws<InvalidOperationException>(() => areas.Preparar(atual, [emAndamento]));
        }
        Assert.Throws<InvalidOperationException>(() => areas.Preparar(atual, [emAndamento]));
        var comEntrada = areas.Preparar(atual, [anterior]);
        areas.ConfirmarContinuacao(emAndamento);
        using (var ocupacao = areas.Ocupar(areas.Preparar(emAndamento, [])))
            Assert.Throws<InvalidOperationException>(() => areas.Ocupar(comEntrada with { Entradas = [outra.Caminho] }));
    }

    [Fact]
    public void LimiteDeArquivosEDeEspacoContaSemSeguirLink()
    {
        var areas = Store(bytes: 1024L * 1024, arquivos: 3);
        var id = Guid.NewGuid();
        var area = areas.Preparar(id, []);
        File.WriteAllText(Path.Combine(area.Caminho, "a"), "1");
        // Um link para fora conta como uma entrada, e o conteúdo dele não é lido.
        File.CreateSymbolicLink(Path.Combine(area.Caminho, "fora"), "/usr");
        Assert.Null(areas.Medir(area.Caminho));
        Directory.CreateDirectory(Path.Combine(area.Caminho, "d"));
        File.WriteAllText(Path.Combine(area.Caminho, "d", "b"), "2");
        var acima = areas.Preparar(id, []);
        Assert.Equal(EstadoDaAreaDeTrabalho.AcimaDoLimite, acima.Estado);
        Assert.Equal("a área de trabalho passou do limite de 3 arquivos", acima.Motivo);
        Assert.Throws<InvalidOperationException>(() => areas.Ocupar(acima));

        var espaco = Store(bytes: 1024L * 1024, arquivos: 100);
        var outra = espaco.Preparar(Guid.NewGuid(), []);
        File.WriteAllBytes(Path.Combine(outra.Caminho, "grande"), new byte[1024 * 1024 + 1]);
        Assert.Equal("a área de trabalho passou do limite de espaço (1 MiB)", espaco.Medir(outra.Caminho));
    }

    [Fact]
    public async Task NomeQueNaoEUtf8ContaNoLimiteDeEspacoEDeArquivosInclusiveNaMedicaoFinal()
    {
        // Nomes Linux com bytes inválidos em UTF-8: o .NET os recodificaria, e o nome alterado não abriria (ENOENT).
        byte[] Nome(string diretorio, params byte[] bytes) => [.. System.Text.Encoding.UTF8.GetBytes(diretorio + "/"), .. bytes];
        var criados = new List<byte[]>();
        void Criar(byte[] caminho, long tamanho)
        {
            var fd = NomesCrus.Criar(caminho, tamanho);
            Assert.True(fd, "não criou o arquivo com nome não UTF-8");
            criados.Add(caminho);
        }
        try
        {
            var espaco = Store(bytes: 1024L * 1024, arquivos: 100);
            var grande = espaco.Preparar(Guid.NewGuid(), []);
            Criar(Nome(grande.Caminho, 0x66, 0xff, 0xfe), 2 * 1024 * 1024);
            Assert.Equal("a área de trabalho passou do limite de espaço (1 MiB)", espaco.Medir(grande.Caminho));
            Assert.Equal(EstadoDaAreaDeTrabalho.AcimaDoLimite, espaco.Preparar(grande.IdExecucao, []).Estado);
            Assert.Throws<InvalidOperationException>(() => espaco.Ocupar(grande));

            // Num subdiretório com nome também inválido, e contando arquivos.
            var arquivos = Store(bytes: 1024L * 1024, arquivos: 3);
            var muitos = arquivos.Preparar(Guid.NewGuid(), []);
            var sub = Nome(muitos.Caminho, 0xc3, 0x28);
            Assert.True(NomesCrus.CriarDiretorio(sub));
            criados.Add(sub);
            for (byte i = 0; i < 3; i++) Criar([.. sub, (byte)'/', 0x80, (byte)('a' + i)], 1);
            Assert.Equal("a área de trabalho passou do limite de 3 arquivos", arquivos.Medir(muitos.Caminho));

            // A medição final da escrita vê o arquivo que o agente gravou com nome não UTF-8 e encerra a etapa com motivo.
            var final = espaco.Preparar(Guid.NewGuid(), []);
            var resultado = await new EscritaNaAreaDeTrabalho(espaco, TimeSpan.FromHours(1)).ExecutarAsync(final, (ocupacao, _) =>
            {
                Criar(Nome(ocupacao.Area.Caminho, 0xed, 0xa0, 0x80), 2 * 1024 * 1024);
                return Task.FromResult(new ResultadoDaEtapaDto(EstadoDaEtapa.Concluida));
            }, CancellationToken.None);
            Assert.Equal((EstadoDaEtapa.Falhou, "a área de trabalho passou do limite de espaço (1 MiB)"),
                (resultado.EstadoFinal, resultado.Erro));
            Assert.Equal(EstadoDaAreaDeTrabalho.Interrompida, espaco.Preparar(final.IdExecucao, []).Estado);
        }
        finally
        {
            // A limpeza do teste é pelo .NET, que não alcança esses nomes.
            for (var i = criados.Count - 1; i >= 0; i--) NomesCrus.Remover(criados[i]);
        }
    }

    [Fact]
    public async Task PreAlocacaoAcimaDoTetoComTamanhoLogicoAbaixoDeleFalhaComMotivoEPreservaAArea()
    {
        var espaco = Store(bytes: 1024L * 1024, arquivos: 100);
        // fallocate com KEEP_SIZE: 3 MiB alocados no disco, tamanho lógico zero.
        var parada = espaco.Preparar(Guid.NewGuid(), []);
        var reservado = Path.Combine(parada.Caminho, "reservado");
        Assert.True(NomesCrus.PreAlocar(reservado, 3 * 1024 * 1024), "fallocate KEEP_SIZE indisponível no disco do teste");
        Assert.Equal(0, new FileInfo(reservado).Length);
        Assert.Equal("a área de trabalho passou do limite de espaço (1 MiB)", espaco.Medir(parada.Caminho));
        Assert.Equal(EstadoDaAreaDeTrabalho.AcimaDoLimite, espaco.Preparar(parada.IdExecucao, []).Estado);
        Assert.Throws<InvalidOperationException>(() => espaco.Ocupar(parada));

        // Dentro do teto alocado, o tamanho lógico continua contando (arquivo esparso, quase nada alocado).
        var esparsa = espaco.Preparar(Guid.NewGuid(), []);
        Assert.True(NomesCrus.Criar(System.Text.Encoding.UTF8.GetBytes(Path.Combine(esparsa.Caminho, "esparso")), 2 * 1024 * 1024));
        Assert.Equal("a área de trabalho passou do limite de espaço (1 MiB)", espaco.Medir(esparsa.Caminho));

        // Na escrita: a medição final vê a pré-alocação, a etapa falha com motivo e a área fica interrompida e preservada.
        var final = espaco.Preparar(Guid.NewGuid(), []);
        var resultado = await new EscritaNaAreaDeTrabalho(espaco, TimeSpan.FromHours(1)).ExecutarAsync(final, (ocupacao, _) =>
        {
            Assert.True(NomesCrus.PreAlocar(Path.Combine(ocupacao.Area.Caminho, "reservado"), 3 * 1024 * 1024));
            return Task.FromResult(new ResultadoDaEtapaDto(EstadoDaEtapa.Concluida));
        }, CancellationToken.None);
        Assert.Equal((EstadoDaEtapa.Falhou, "a área de trabalho passou do limite de espaço (1 MiB)"),
            (resultado.EstadoFinal, resultado.Erro));
        Assert.Equal(EstadoDaAreaDeTrabalho.Interrompida, espaco.Preparar(final.IdExecucao, []).Estado);
        Assert.True(File.Exists(Path.Combine(final.Caminho, "reservado")));

        // Também pela vigia, durante a escrita.
        var vigiada = espaco.Preparar(Guid.NewGuid(), []);
        var cancelada = false;
        var vigia = await new EscritaNaAreaDeTrabalho(espaco, TimeSpan.FromMilliseconds(20)).ExecutarAsync(vigiada, async (ocupacao, token) =>
        {
            Assert.True(NomesCrus.PreAlocar(Path.Combine(ocupacao.Area.Caminho, "reservado"), 3 * 1024 * 1024));
            try { await Task.Delay(TimeSpan.FromSeconds(30), token); }
            catch (OperationCanceledException) { cancelada = true; throw; }
            return new ResultadoDaEtapaDto(EstadoDaEtapa.Concluida);
        }, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(20));
        Assert.True(cancelada);
        Assert.Equal((EstadoDaEtapa.Falhou, "a área de trabalho passou do limite de espaço (1 MiB)"), (vigia.EstadoFinal, vigia.Erro));
        Assert.Equal(EstadoDaAreaDeTrabalho.Interrompida, espaco.Preparar(vigiada.IdExecucao, []).Estado);
    }

    [Fact]
    public async Task AlocacaoDaPropriaRaizDaAreaContaNoTetoDeEspacoSemContarComoArquivoEEncerraAEtapaComMotivo()
    {
        // Simula o ext4 com milhares de nomes longos em /trabalho: a raiz aloca blocos próprios, os filhos ficam vazios.
        long alocadoPelaRaiz = 0;
        var espaco = new AreasDeTrabalhoDasExecucoes(
            new OpcoesDasAreasDeTrabalho { Raiz = Areas, LimiteDeBytes = 1024L * 1024, LimiteDeArquivos = 1 },
            [Path.Combine(raiz, "workspace")], fd =>
            {
                var real = AreasDeTrabalhoDasExecucoes.TipoETamanho(fd);
                return (real.Modo & 0xF000) == 0x4000 ? real with { Alocado = Volatile.Read(ref alocadoPelaRaiz) } : real;
            });
        var area = espaco.Preparar(Guid.NewGuid(), []);
        File.WriteAllText(Path.Combine(area.Caminho, "vazio"), "");
        // A raiz não é arquivo: um arquivo com limite de um passa, e a raiz dentro do teto também.
        Volatile.Write(ref alocadoPelaRaiz, 512 * 1024);
        Assert.Null(espaco.Medir(area.Caminho));
        Volatile.Write(ref alocadoPelaRaiz, 2 * 1024 * 1024);
        Assert.Equal("a área de trabalho passou do limite de espaço (1 MiB)", espaco.Medir(area.Caminho));
        Assert.Equal(EstadoDaAreaDeTrabalho.AcimaDoLimite, espaco.Preparar(area.IdExecucao, []).Estado);
        Assert.Throws<InvalidOperationException>(() => espaco.Ocupar(area));

        // Na escrita, até a medição final vê a alocação da raiz: a etapa falha com motivo e a área fica interrompida.
        Volatile.Write(ref alocadoPelaRaiz, 0);
        var final = espaco.Preparar(Guid.NewGuid(), []);
        var resultado = await new EscritaNaAreaDeTrabalho(espaco, TimeSpan.FromHours(1)).ExecutarAsync(final, (ocupacao, _) =>
        {
            File.WriteAllText(Path.Combine(ocupacao.Area.Caminho, "vazio"), "");
            Volatile.Write(ref alocadoPelaRaiz, 2 * 1024 * 1024);
            return Task.FromResult(new ResultadoDaEtapaDto(EstadoDaEtapa.Concluida));
        }, CancellationToken.None);
        Assert.Equal((EstadoDaEtapa.Falhou, "a área de trabalho passou do limite de espaço (1 MiB)"),
            (resultado.EstadoFinal, resultado.Erro));
        Volatile.Write(ref alocadoPelaRaiz, 0);
        Assert.Equal(EstadoDaAreaDeTrabalho.Interrompida, espaco.Preparar(final.IdExecucao, []).Estado);
        Assert.True(File.Exists(Path.Combine(final.Caminho, "vazio")));

        // E pela vigia, durante a escrita.
        var vigiada = espaco.Preparar(Guid.NewGuid(), []);
        var cancelada = false;
        var vigia = await new EscritaNaAreaDeTrabalho(espaco, TimeSpan.FromMilliseconds(20)).ExecutarAsync(vigiada, async (_, token) =>
        {
            Volatile.Write(ref alocadoPelaRaiz, 2 * 1024 * 1024);
            try { await Task.Delay(TimeSpan.FromSeconds(30), token); }
            catch (OperationCanceledException) { cancelada = true; throw; }
            return new ResultadoDaEtapaDto(EstadoDaEtapa.Concluida);
        }, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(20));
        Assert.True(cancelada);
        Assert.Equal((EstadoDaEtapa.Falhou, "a área de trabalho passou do limite de espaço (1 MiB)"), (vigia.EstadoFinal, vigia.Erro));
        Volatile.Write(ref alocadoPelaRaiz, 0);
        Assert.Equal(EstadoDaAreaDeTrabalho.Interrompida, espaco.Preparar(vigiada.IdExecucao, []).Estado);
    }

    // O mesmo caso no disco real: 6.000 arquivos vazios com nomes de 240 bytes na raiz da área. Só num sistema de arquivos
    // que aloca blocos para diretórios (ext4, não tmpfs): DANTE_TEST_DISCO=<diretório fora de repositório nesse disco>.
    [DiscoRealFact]
    public async Task NomesLongosQueOcupamARaizNoDiscoRealEncerramAEtapaComMotivo()
    {
        var base_ = Path.Combine(Environment.GetEnvironmentVariable("DANTE_TEST_DISCO")!, "dat-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(base_);
        try
        {
            var espaco = new AreasDeTrabalhoDasExecucoes(
                new OpcoesDasAreasDeTrabalho { Raiz = Path.Combine(base_, "areas"), LimiteDeBytes = 1024L * 1024 }, []);
            var area = espaco.Preparar(Guid.NewGuid(), []);
            var resultado = await new EscritaNaAreaDeTrabalho(espaco, TimeSpan.FromHours(1)).ExecutarAsync(area, (ocupacao, _) =>
            {
                for (var i = 0; i < 6000; i++) File.WriteAllText(Path.Combine(ocupacao.Area.Caminho, i.ToString("D240")), "");
                return Task.FromResult(new ResultadoDaEtapaDto(EstadoDaEtapa.Concluida));
            }, CancellationToken.None);
            Assert.Equal((EstadoDaEtapa.Falhou, "a área de trabalho passou do limite de espaço (1 MiB)"),
                (resultado.EstadoFinal, resultado.Erro));
            Assert.Equal(EstadoDaAreaDeTrabalho.Interrompida, espaco.Preparar(area.IdExecucao, []).Estado);
            Assert.Equal(6000, Directory.EnumerateFiles(area.Caminho).Count());
        }
        finally
        {
            EstadoDoSandbox.RemoverSemSeguirLinks(base_);
        }
    }

    // Uma pasta com muito mais nomes do que o teto: a contagem para no primeiro acima do limite, sem listar o resto nem
    // guardar os nomes (memória de um lote, não da pasta), e a escrita encerra a etapa com motivo e a área interrompida.
    [Fact]
    public async Task PastaMuitoAcimaDoTetoDeArquivosParaAContagemCedoEEncerraAEtapaComMotivo()
    {
        var abertos = 0;
        var areas = new AreasDeTrabalhoDasExecucoes(
            new OpcoesDasAreasDeTrabalho { Raiz = Areas, LimiteDeBytes = 1024L * 1024 * 1024, LimiteDeArquivos = 20 },
            [Path.Combine(raiz, "workspace")], fd =>
            {
                Interlocked.Increment(ref abertos);
                return AreasDeTrabalhoDasExecucoes.TipoETamanho(fd);
            });
        var area = areas.Preparar(Guid.NewGuid(), []);
        var pasta = Path.Combine(area.Caminho, "pasta");
        Directory.CreateDirectory(pasta);
        const int Nomes = 20_000;
        for (var i = 0; i < Nomes; i++) File.WriteAllBytes(Path.Combine(pasta, i.ToString("D200")), []);

        areas.Medir(area.Caminho); // aquece o código antes de medir a alocação
        abertos = 0;
        var antes = GC.GetAllocatedBytesForCurrentThread();
        Assert.Equal("a área de trabalho passou do limite de 20 arquivos", areas.Medir(area.Caminho));
        var alocado = GC.GetAllocatedBytesForCurrentThread() - antes;
        // A raiz, a pasta e no máximo o lote até o 21º arquivo: nem a pasta inteira foi aberta.
        Assert.InRange(abertos, 1, 22);
        // Guardar os 20.000 nomes de 200 bytes custaria mais de 4 MiB; a contagem fica num lote de 32 KiB.
        Assert.InRange(alocado, 0, 256 * 1024);

        // Na escrita, a vigia vê o excesso, cancela e a etapa falha com o motivo; a área fica interrompida e preservada.
        var cancelada = false;
        var resultado = await new EscritaNaAreaDeTrabalho(areas, TimeSpan.FromMilliseconds(20)).ExecutarAsync(
            areas.Preparar(Guid.NewGuid(), []) is var vigiada ? vigiada : null!, async (ocupacao, token) =>
            {
                var muitos = Path.Combine(ocupacao.Area.Caminho, "muitos");
                Directory.CreateDirectory(muitos);
                for (var i = 0; i < Nomes; i++) File.WriteAllBytes(Path.Combine(muitos, i.ToString("D200")), []);
                try { await Task.Delay(TimeSpan.FromSeconds(30), token); }
                catch (OperationCanceledException) { cancelada = true; throw; }
                return new ResultadoDaEtapaDto(EstadoDaEtapa.Concluida);
            }, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(60));
        Assert.True(cancelada);
        Assert.Equal((EstadoDaEtapa.Falhou, "a área de trabalho passou do limite de 20 arquivos"), (resultado.EstadoFinal, resultado.Erro));
        Assert.Equal(EstadoDaAreaDeTrabalho.Interrompida, areas.Preparar(vigiada.IdExecucao, []).Estado);
        Assert.Equal(Nomes, Directory.EnumerateFiles(Path.Combine(vigiada.Caminho, "muitos")).Count());
    }

    // A contagem retoma cada diretório pela posição depois de voltar de um subdiretório: árvores com mais nomes do que cabem
    // num lote, em vários níveis, contam cada entrada uma vez.
    [Fact]
    public void ContagemEmLotesRetomaOPaiDepoisDeCadaSubdiretorioSemPerderNemRepetirEntradas()
    {
        var area = Store().Preparar(Guid.NewGuid(), []);
        var esperados = 0;
        for (var d = 0; d < 3; d++)
        {
            var sub = Path.Combine(area.Caminho, $"d{d}");
            Directory.CreateDirectory(sub);
            esperados++;
            for (var i = 0; i < 400; i++, esperados++) File.WriteAllBytes(Path.Combine(sub, i.ToString("D200")), []);
            for (var i = 0; i < 400; i++, esperados++) File.WriteAllBytes(Path.Combine(area.Caminho, $"{d}-" + i.ToString("D200")), []);
        }
        // Exatamente no teto passa; um a menos no teto, recusa.
        Assert.Null(new AreasDeTrabalhoDasExecucoes(new OpcoesDasAreasDeTrabalho { Raiz = Areas, LimiteDeArquivos = esperados },
            [Path.Combine(raiz, "workspace")]).Medir(area.Caminho));
        Assert.Equal($"a área de trabalho passou do limite de {esperados - 1} arquivos",
            new AreasDeTrabalhoDasExecucoes(new OpcoesDasAreasDeTrabalho { Raiz = Areas, LimiteDeArquivos = esperados - 1 },
                [Path.Combine(raiz, "workspace")]).Medir(area.Caminho));
    }

    [Fact]
    public void DiretorioIlegivelNaAreaNaoCabeNoLimite()
    {
        var areas = Store();
        var area = areas.Preparar(Guid.NewGuid(), []);
        var trancado = Path.Combine(area.Caminho, "trancado");
        Directory.CreateDirectory(trancado);
        File.SetUnixFileMode(trancado, UnixFileMode.None);
        try
        {
            Assert.Contains("ilegível", areas.Medir(area.Caminho));
        }
        finally
        {
            File.SetUnixFileMode(trancado, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    // ---- etapa de escrita na área: a vigia do limite encerra com motivo

    [Fact]
    public async Task PassarDoLimiteDuranteAEscritaCancelaEEncerraAEtapaComMotivo()
    {
        var areas = Store(bytes: 1024L * 1024, arquivos: 5);
        var id = Guid.NewGuid();
        var area = areas.Preparar(id, []);
        var escrita = new EscritaNaAreaDeTrabalho(areas, TimeSpan.FromMilliseconds(20));
        var cancelada = false;
        var resultado = await escrita.ExecutarAsync(area, async (_, token) =>
        {
            for (var i = 0; i < 50; i++) File.WriteAllText(Path.Combine(area.Caminho, $"f{i}"), "x");
            try { await Task.Delay(TimeSpan.FromSeconds(30), token); }
            catch (OperationCanceledException) { cancelada = true; throw; }
            return new ResultadoDaEtapaDto(EstadoDaEtapa.Concluida);
        }, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(20));

        Assert.True(cancelada);
        Assert.Equal(EstadoDaEtapa.Falhou, resultado.EstadoFinal);
        Assert.Equal("a área de trabalho passou do limite de 5 arquivos", resultado.Erro);
        // O conteúdo fica preservado; a área não continua sem o dono.
        Assert.Equal(EstadoDaAreaDeTrabalho.Interrompida, areas.Preparar(id, []).Estado);
        Assert.True(File.Exists(Path.Combine(area.Caminho, "f49")));
    }

    [Fact]
    public async Task EscritaQueTerminaAcimaDoLimiteFalhaEAConcluidaDentroDeleVoltaAPronta()
    {
        var areas = Store(bytes: 1024L * 1024, arquivos: 2);
        var escrita = new EscritaNaAreaDeTrabalho(areas, TimeSpan.FromHours(1));
        var id = Guid.NewGuid();
        var area = areas.Preparar(id, []);
        var ok = await escrita.ExecutarAsync(area, (_, _) =>
        {
            File.WriteAllText(Path.Combine(area.Caminho, "resultado.md"), "ok");
            return Task.FromResult(new ResultadoDaEtapaDto(EstadoDaEtapa.Concluida));
        }, CancellationToken.None);
        Assert.Equal(EstadoDaEtapa.Concluida, ok.EstadoFinal);
        Assert.Equal(EstadoDaAreaDeTrabalho.Pronta, areas.Preparar(id, []).Estado);

        // Gravado depois da última volta da vigia: a medição do fim pega.
        var acima = await escrita.ExecutarAsync(areas.Preparar(id, []), (_, _) =>
        {
            for (var i = 0; i < 3; i++) File.WriteAllText(Path.Combine(area.Caminho, $"x{i}"), "x");
            return Task.FromResult(new ResultadoDaEtapaDto(EstadoDaEtapa.Concluida));
        }, CancellationToken.None);
        Assert.Equal((EstadoDaEtapa.Falhou, "a área de trabalho passou do limite de 2 arquivos"), (acima.EstadoFinal, acima.Erro));
        Assert.Equal(EstadoDaAreaDeTrabalho.Interrompida, areas.Preparar(id, []).Estado);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task GravacaoDoDesfechoQueFalhaSoltaAAreaEAsEntradasPreservaAInterrupcaoEOMotivo(bool acimaDoLimite)
    {
        var areas = Store(bytes: 1024L * 1024, arquivos: 3);
        var (id, idEntrada) = (Guid.NewGuid(), Guid.NewGuid());
        areas.Preparar(idEntrada, []);
        var area = areas.Preparar(id, [idEntrada]);
        // Um diretório não vazio no lugar do estado.novo: a gravação do desfecho falha como num disco cheio.
        var bloqueio = Path.Combine(Areas, id.ToString("N"), "estado.novo");
        OcupacaoDaAreaDeTrabalho? ocupada = null;
        var resultado = await new EscritaNaAreaDeTrabalho(areas, TimeSpan.FromHours(1)).ExecutarAsync(area, (ocupacao, _) =>
        {
            ocupada = ocupacao;
            Directory.CreateDirectory(Path.Combine(bloqueio, "cheio"));
            for (var i = 0; i < (acimaDoLimite ? 5 : 1); i++) File.WriteAllText(Path.Combine(area.Caminho, $"f{i}"), "x");
            return Task.FromResult(new ResultadoDaEtapaDto(EstadoDaEtapa.Concluida));
        }, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(20));

        // O motivo do limite continua sendo o desfecho; a concluída cujo estado não voltou a pronto falha com motivo.
        Assert.Equal(EstadoDaEtapa.Falhou, resultado.EstadoFinal);
        Assert.Equal(acimaDoLimite ? "a área de trabalho passou do limite de 3 arquivos" : EscritaNaAreaDeTrabalho.DesfechoNaoGravado,
            resultado.Erro);
        // Ainda referenciada, a ocupação soltou as travas: a entrada volta a ser ocupável e a área aparece interrompida.
        Assert.NotNull(ocupada);
        Assert.False(ocupada!.Ativa || ocupada.Presa);
        using (var daEntrada = areas.Ocupar(areas.Preparar(idEntrada, []))) await daEntrada.LiberarAsync(concluida: true);
        Assert.Equal(EstadoDaAreaDeTrabalho.Interrompida, areas.Preparar(id, []).Estado);
        Assert.Contains("confirmação do dono", Assert.Throws<InvalidOperationException>(() => areas.Ocupar(area)).Message);
        GC.KeepAlive(ocupada);

        // Só o dono libera, com o estado gravável de novo; o conteúdo ficou preservado.
        Directory.Delete(bloqueio, recursive: true);
        Assert.True(File.Exists(Path.Combine(area.Caminho, "f0")));
        Assert.True(areas.ConfirmarContinuacao(id));
    }

    [Fact]
    public async Task LiberacaoQueNaoGravaODesfechoSoltaAPosseUmaVezEComunicaAFalha()
    {
        var areas = Store();
        var (id, idEntrada) = (Guid.NewGuid(), Guid.NewGuid());
        areas.Preparar(idEntrada, []);
        var ocupacao = areas.Ocupar(areas.Preparar(id, [idEntrada]));
        var bloqueio = Path.Combine(Areas, id.ToString("N"), "estado.novo");
        Directory.CreateDirectory(Path.Combine(bloqueio, "cheio"));

        await Assert.ThrowsAsync<OcupacaoDaAreaDeTrabalho.DesfechoNaoGravadoException>(() => ocupacao.LiberarAsync(concluida: true));
        Assert.False(ocupacao.Presa);
        // Uma vez só: nova liberação e o descarte não gravam nem soltam de novo.
        await ocupacao.LiberarAsync(concluida: true);
        ocupacao.Dispose();
        using (var daEntrada = areas.Ocupar(areas.Preparar(idEntrada, []))) await daEntrada.LiberarAsync(concluida: true);
        Directory.Delete(bloqueio, recursive: true);
        Assert.Equal(EstadoDaAreaDeTrabalho.Interrompida, areas.Preparar(id, []).Estado);
        GC.KeepAlive(ocupacao);
    }

    [Fact]
    public async Task FalhaOuCancelamentoDeQuemChamaDeixamAAreaInterrompida()
    {
        var areas = Store();
        var escrita = new EscritaNaAreaDeTrabalho(areas, TimeSpan.FromHours(1));
        var id = Guid.NewGuid();
        var falhou = await escrita.ExecutarAsync(areas.Preparar(id, []),
            (_, _) => Task.FromResult(new ResultadoDaEtapaDto(EstadoDaEtapa.Falhou, Erro: "o turno do agente não terminou")),
            CancellationToken.None);
        Assert.Equal("o turno do agente não terminou", falhou.Erro);
        Assert.Equal(EstadoDaAreaDeTrabalho.Interrompida, areas.Preparar(id, []).Estado);

        Assert.True(areas.ConfirmarContinuacao(id));
        using var cancelamento = new CancellationTokenSource();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => escrita.ExecutarAsync(areas.Preparar(id, []), async (_, token) =>
        {
            await cancelamento.CancelAsync();
            await Task.Delay(Timeout.Infinite, token);
            return new ResultadoDaEtapaDto(EstadoDaEtapa.Concluida);
        }, cancelamento.Token));
        Assert.Equal(EstadoDaAreaDeTrabalho.Interrompida, areas.Preparar(id, []).Estado);
    }

    // A escrita que lança antes de a vigia medir pela primeira vez ainda passa pela medição do fim, depois da parada dos
    // vinculados: acima do limite, a etapa falha com o motivo; dentro dele, a exceção original segue; com o cancelamento de
    // quem chama, o cancelamento segue. Em todos os casos a área fica interrompida e preservada.
    [Theory]
    [InlineData(4, false)]
    [InlineData(1, false)]
    [InlineData(4, true)]
    public async Task EscritaQueLancaAntesDaPrimeiraMedicaoAindaMedeNoFimDepoisDaParada(int arquivos, bool cancelar)
    {
        var areas = Store(bytes: 1024L * 1024, arquivos: 3);
        var id = Guid.NewGuid();
        var area = areas.Preparar(id, []);
        var parados = 0;
        using var cancelamento = new CancellationTokenSource();
        var execucao = new EscritaNaAreaDeTrabalho(areas, TimeSpan.FromHours(1)).ExecutarAsync(area, async (ocupacao, _) =>
        {
            using (var lancamento = ocupacao.IniciarLancamento())
                lancamento.Vincular(_ => { Interlocked.Increment(ref parados); return Task.CompletedTask; });
            for (var i = 0; i < arquivos; i++) File.WriteAllText(Path.Combine(area.Caminho, $"f{i}"), "x");
            if (cancelar) await cancelamento.CancelAsync();
            await Task.Yield();
            throw new IOException("falha da escrita");
        }, cancelamento.Token).WaitAsync(TimeSpan.FromSeconds(20));

        if (arquivos > 3 && !cancelar)
        {
            var resultado = await execucao;
            Assert.Equal((EstadoDaEtapa.Falhou, "a área de trabalho passou do limite de 3 arquivos"),
                (resultado.EstadoFinal, resultado.Erro));
        }
        else Assert.Equal("falha da escrita", (await Assert.ThrowsAsync<IOException>(() => execucao)).Message);
        Assert.Equal(1, parados);
        Assert.Equal(EstadoDaAreaDeTrabalho.Interrompida, areas.Preparar(id, []).Estado);
        Assert.True(File.Exists(Path.Combine(area.Caminho, "f0")));
    }

    // O cancelamento de quem chama que chega durante a parada vinculada, depois de a escrita devolver concluída, não devolve a
    // área a pronta: ela fica interrompida e preservada, e nenhuma nova ocupação entra antes da confirmação do dono.
    [Fact]
    public async Task CancelamentoDeQuemChamaDuranteAParadaDepoisDaConcluidaDeixaAAreaInterrompida()
    {
        var areas = Store();
        var id = Guid.NewGuid();
        var area = areas.Preparar(id, []);
        using var cancelamento = new CancellationTokenSource();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => new EscritaNaAreaDeTrabalho(areas, TimeSpan.FromHours(1))
            .ExecutarAsync(area, (ocupacao, _) =>
            {
                File.WriteAllText(Path.Combine(area.Caminho, "resultado.md"), "ok");
                using (var lancamento = ocupacao.IniciarLancamento())
                    lancamento.Vincular(_ => cancelamento.CancelAsync());
                return Task.FromResult(new ResultadoDaEtapaDto(EstadoDaEtapa.Concluida));
            }, cancelamento.Token).WaitAsync(TimeSpan.FromSeconds(20)));

        Assert.Equal(EstadoDaAreaDeTrabalho.Interrompida, areas.Preparar(id, []).Estado);
        Assert.Equal("ok", File.ReadAllText(Path.Combine(area.Caminho, "resultado.md")));
        Assert.Contains("confirmação do dono",
            Assert.Throws<InvalidOperationException>(() => areas.Ocupar(areas.Preparar(id, []))).Message);
        Assert.True(areas.ConfirmarContinuacao(id));
        using (var retomada = areas.Ocupar(areas.Preparar(id, []))) await retomada.LiberarAsync(concluida: true);
        Assert.Equal(EstadoDaAreaDeTrabalho.Pronta, areas.Preparar(id, []).Estado);
    }

    // ---- concorrência: preparo, entradas e medição

    [Fact]
    public async Task PreparosConcorrentesDoMesmoIdCriamUmaAreaENuncaApagamAInterrupcao()
    {
        var areas = Store();
        var id = Guid.NewGuid();
        async Task<IReadOnlyList<object>> EmParalelo()
        {
            using var largada = new ManualResetEventSlim();
            var tarefas = Enumerable.Range(0, 16).Select(_ => Task.Run<object>(() =>
            {
                largada.Wait();
                try { return areas.Preparar(id, []); }
                catch (InvalidOperationException recusa) { return recusa; }
            })).ToArray();
            largada.Set();
            return await Task.WhenAll(tarefas);
        }

        var primeiros = await EmParalelo();
        // Cada um vê a área pronta ou recusa enquanto outro cria; nenhum falha de outro jeito, e só uma área existe.
        Assert.All(primeiros, r => Assert.True(r is AreaDeTrabalhoDaExecucaoDto { Estado: EstadoDaAreaDeTrabalho.Pronta } ||
            r is InvalidOperationException { Message: var m } && m.Contains("sendo criada"), r.ToString()));
        Assert.Contains(primeiros, r => r is AreaDeTrabalhoDaExecucaoDto);
        Assert.Equal([id.ToString("N"), id.ToString("N") + ".trava"],
            Directory.EnumerateFileSystemEntries(Areas).Select(Path.GetFileName).Order(StringComparer.Ordinal));

        // A área ocupada e interrompida: nenhum preparo concorrente regrava pronta.
        var area = areas.Preparar(id, []);
        using (areas.Ocupar(area)) File.WriteAllText(Path.Combine(area.Caminho, "parcial"), "x");
        Assert.All(await EmParalelo(), r => Assert.Equal(EstadoDaAreaDeTrabalho.Interrompida,
            Assert.IsType<AreaDeTrabalhoDaExecucaoDto>(r).Estado));
        Assert.Throws<InvalidOperationException>(() => areas.Ocupar(area));
        Assert.Equal("x", File.ReadAllText(Path.Combine(area.Caminho, "parcial")));
    }

    [Fact]
    public void PreparoSobTravaDeOutroNaoCriaNadaESobraDeCriacaoQueCaiuEDescartada()
    {
        var areas = Store();
        var id = Guid.NewGuid();
        // Outro processo segura a trava exclusiva de uma área que ainda não existe: está criando.
        using (new FileStream(Path.Combine(Areas, id.ToString("N") + ".trava"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
        {
            Assert.Contains("sendo criada", Assert.Throws<InvalidOperationException>(() => areas.Preparar(id, [])).Message);
            Assert.False(Directory.Exists(Path.Combine(Areas, id.ToString("N"))));
        }
        // Uma criação que caiu antes do rename deixa só <id>.novo, nunca entregue: o próximo preparo descarta e cria do zero.
        var sobra = Path.Combine(Areas, id.ToString("N") + ".novo");
        Directory.CreateDirectory(Path.Combine(sobra, "area"));
        File.WriteAllText(Path.Combine(sobra, "area", "lixo"), "x");
        var area = areas.Preparar(id, []);
        Assert.Equal(EstadoDaAreaDeTrabalho.Pronta, area.Estado);
        Assert.Empty(Directory.EnumerateFileSystemEntries(area.Caminho));
        Assert.False(Directory.Exists(sobra));
    }

    [Fact]
    public void EntradaFicaSeguraParaLeituraPelaOcupacaoInteiraEmQualquerOrdem()
    {
        var areas = Store();
        var (a, b, c) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        var areaA = areas.Preparar(a, []);
        File.WriteAllText(Path.Combine(areaA.Caminho, "entrada.txt"), "estavel");
        var areaB = areas.Preparar(b, [a]);
        var areaC = areas.Preparar(c, [a]);

        // B ocupa com A como entrada: A segue legível (pronta), mas não começa a escrever até B terminar.
        using (var ocupacaoB = areas.Ocupar(areaB))
        {
            Assert.Contains("em uso", Assert.Throws<InvalidOperationException>(() => areas.Ocupar(areaA)).Message);
            Assert.Contains("em uso", Assert.Throws<InvalidOperationException>(() => areas.Ocupar(areas.Preparar(a, []))).Message);
            Assert.False(areas.ConfirmarContinuacao(a));
            // Outra leitura da mesma entrada convive com esta.
            using (areas.Ocupar(areaC)) Assert.Throws<InvalidOperationException>(() => areas.Ocupar(areaA));
            Assert.Throws<InvalidOperationException>(() => areas.Ocupar(areaA));
            Liberar(ocupacaoB, concluida: true);
        }
        // Terminadas as leituras, A escreve; enquanto escreve, ninguém a ocupa como entrada.
        using (var ocupacaoA = areas.Ocupar(areaA))
        {
            Assert.Contains("em uso", Assert.Throws<InvalidOperationException>(() => areas.Ocupar(areas.Preparar(b, []) with
            {
                Entradas = [areaA.Caminho]
            })).Message);
            Assert.Throws<InvalidOperationException>(() => areas.Preparar(b, [a]));
            Liberar(ocupacaoA, concluida: true);
        }
        // Entrada que passou do limite depois do preparo também não entra.
        var pequena = Store(arquivos: 1);
        File.WriteAllText(Path.Combine(areaA.Caminho, "segundo.txt"), "x");
        Assert.Throws<InvalidOperationException>(() => pequena.Ocupar(areaB with { Estado = EstadoDaAreaDeTrabalho.Pronta }));
        Assert.Equal(EstadoDaAreaDeTrabalho.Pronta, pequena.Preparar(b, []).Estado);
    }

    // A ocupação fixa as entradas travadas: trocar depois um elemento da lista do pedido (aqui pelo caminho de C, que está
    // em escrita) não muda o que a ocupação mostra nem o que o sandbox montaria. A trava continua em A, e C segue livre
    // para a própria escrita, nunca montada como entrada de B.
    [Fact]
    public void AlterarAListaDoPedidoDepoisDeOcuparNaoMudaAsEntradasMontadas()
    {
        var areas = Store();
        var (a, b, c) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        var areaA = areas.Preparar(a, []);
        var areaC = areas.Preparar(c, []);
        var preparada = areas.Preparar(b, [a]);
        var lista = preparada.Entradas.ToArray();
        var pedidoB = preparada with { Entradas = lista };

        using var ocupacaoC = areas.Ocupar(areaC);
        using var ocupacaoB = areas.Ocupar(pedidoB);
        lista[0] = areaC.Caminho;

        Assert.Equal([areaA.Caminho], ocupacaoB.Area.Entradas);
        Assert.Equal(Path.Combine(Areas, b.ToString("N"), "area"), ocupacaoB.Area.Caminho);
        Assert.IsNotType<string[]>(ocupacaoB.Area.Entradas);
        Assert.Throws<NotSupportedException>(() => ((IList<string>)ocupacaoB.Area.Entradas)[0] = areaC.Caminho);
        // A trava de leitura segue em A e C continua só com a própria escrita.
        Assert.Contains("em uso", Assert.Throws<InvalidOperationException>(() => areas.Ocupar(areaA)).Message);
        Assert.True(ocupacaoC.Ativa);

        // O mesmo vale para qualquer ocupação: a base guarda uma cópia imutável da lista recebida.
        var outra = new[] { areaA.Caminho };
        using var deTeste = new OcupacaoDeTeste(preparada with { Entradas = outra });
        outra[0] = areaC.Caminho;
        Assert.Equal([areaA.Caminho], deTeste.Area.Entradas);
        Liberar(ocupacaoB, concluida: true);
        Liberar(ocupacaoC, concluida: true);
    }

    [Fact]
    public async Task MedicaoNaoSegueLinkMesmoComAAreaMudandoDuranteAContagem()
    {
        var areas = Store(bytes: 1024L * 1024, arquivos: 50);
        var area = areas.Preparar(Guid.NewGuid(), []);
        // Fora da área: muitos arquivos e um arquivo grande. Se a medição atravessasse um link, passaria do limite.
        var fora = Path.Combine(raiz, "fora");
        Directory.CreateDirectory(fora);
        for (var i = 0; i < 200; i++) File.WriteAllText(Path.Combine(fora, $"f{i}"), "x");
        var grande = Path.Combine(raiz, "grande");
        File.WriteAllBytes(grande, new byte[2 * 1024 * 1024]);
        var (dir, arq) = (Path.Combine(area.Caminho, "d"), Path.Combine(area.Caminho, "f"));
        using var fim = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        var troca = Task.Run(() =>
        {
            // Diretório real ↔ link para fora, arquivo pequeno ↔ link para o grande, sem parar.
            while (!fim.IsCancellationRequested)
            {
                try
                {
                    Directory.CreateDirectory(dir);
                    File.WriteAllText(Path.Combine(dir, "x"), "1");
                    File.WriteAllText(arq, "1");
                    EstadoDoSandbox.RemoverSemSeguirLinks(dir);
                    File.Delete(arq);
                    Directory.CreateSymbolicLink(dir, fora);
                    File.CreateSymbolicLink(arq, grande);
                    File.Delete(dir);
                    File.Delete(arq);
                }
                catch (Exception falha) when (falha is IOException or UnauthorizedAccessException) { }
            }
        });
        var medicoes = 0;
        while (!fim.IsCancellationRequested)
        {
            Assert.Null(areas.Medir(area.Caminho));
            medicoes++;
        }
        await troca;
        Assert.True(medicoes > 10, $"poucas medições: {medicoes}");
        // A própria área virar link para fora também não é seguida.
        var outra = areas.Preparar(Guid.NewGuid(), []);
        Directory.Delete(outra.Caminho);
        Directory.CreateSymbolicLink(outra.Caminho, fora);
        Assert.Contains("ilegível", areas.Medir(outra.Caminho));
    }

    [Fact]
    public async Task FalhaDaMedicaoDuranteOuNoFimDaEscritaEncerraAEtapaComMotivo()
    {
        var area = new AreaDeTrabalhoDaExecucaoDto(Guid.NewGuid(), "/areas/a/area", EstadoDaAreaDeTrabalho.Pronta, []);
        // Na vigia: a escrita que só terminaria sozinha é cancelada.
        var naVigia = new AreasQueFalhamAoMedir(area, depoisDe: 0);
        var cancelada = false;
        var resultado = await new EscritaNaAreaDeTrabalho(naVigia, TimeSpan.FromMilliseconds(10)).ExecutarAsync(area,
            async (_, token) =>
            {
                try { await Task.Delay(TimeSpan.FromSeconds(30), token); }
                catch (OperationCanceledException) { cancelada = true; throw; }
                return new ResultadoDaEtapaDto(EstadoDaEtapa.Concluida);
            }, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(20));
        Assert.True(cancelada);
        Assert.Equal((EstadoDaEtapa.Falhou, EscritaNaAreaDeTrabalho.MedicaoFalhou), (resultado.EstadoFinal, resultado.Erro));
        Assert.Equal([false], naVigia.Ocupacao!.Desfechos);

        // No fim: a escrita concluída sem medida não volta a pronta.
        var noFim = new AreasQueFalhamAoMedir(area, depoisDe: 0);
        var concluida = await new EscritaNaAreaDeTrabalho(noFim, TimeSpan.FromHours(1)).ExecutarAsync(area,
            (_, _) => Task.FromResult(new ResultadoDaEtapaDto(EstadoDaEtapa.Concluida)), CancellationToken.None);
        Assert.Equal((EstadoDaEtapa.Falhou, EscritaNaAreaDeTrabalho.MedicaoFalhou), (concluida.EstadoFinal, concluida.Erro));
        Assert.Equal([false], noFim.Ocupacao!.Desfechos);
    }

    // A escrita que espera o processo sair e ignora o token: só a parada vinculada a faz retornar. A vigia, no limite ou com a
    // medição falhando, começa essa parada sozinha; a etapa falha com o motivo e a área fica interrompida, sem ser solta antes.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NoLimiteOuSemMedidaAVigiaParaOProcessoVinculadoSemDependerDoToken(bool medicaoFalha)
    {
        const string motivo = "a área de trabalho passou do limite de arquivos (1)";
        var area = new AreaDeTrabalhoDaExecucaoDto(Guid.NewGuid(), "/areas/a/area", EstadoDaAreaDeTrabalho.Pronta, []);
        var medicoes = 0;
        var areas = medicaoFalha
            ? (IAreasDeTrabalho)new AreasQueFalhamAoMedir(area, depoisDe: 2)
            : new AreasComMedida(area, () => Interlocked.Increment(ref medicoes) > 2 ? motivo : null);
        var parado = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var soltasAntesDaSaida = -1;
        OcupacaoDeTeste? ocupada = null;
        var resultado = await new EscritaNaAreaDeTrabalho(areas, TimeSpan.FromMilliseconds(10)).ExecutarAsync(area,
            async (ocupacao, _) =>
            {
                ocupada = (OcupacaoDeTeste)ocupacao;
                using (var lancamento = ocupacao.IniciarLancamento())
                    lancamento.Vincular(_ => { parado.TrySetResult(); return Task.CompletedTask; });
                await parado.Task; // o "processo" só sai quando a parada vinculada roda, nunca pelo token
                soltasAntesDaSaida = ocupada.Soltas;
                return new ResultadoDaEtapaDto(EstadoDaEtapa.Concluida);
            }, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(20));

        Assert.Equal((EstadoDaEtapa.Falhou, medicaoFalha ? EscritaNaAreaDeTrabalho.MedicaoFalhou : motivo),
            (resultado.EstadoFinal, resultado.Erro));
        Assert.Equal(0, soltasAntesDaSaida);
        Assert.Equal([false], ocupada!.Desfechos);
        Assert.Equal(1, ocupada.Soltas);
        Assert.False(ocupada.Ativa);
    }

    // Áreas com a medida dada por uma função.
    private sealed class AreasComMedida(AreaDeTrabalhoDaExecucaoDto area, Func<string?> medir) : IAreasDeTrabalho
    {
        public AreaDeTrabalhoDaExecucaoDto Preparar(Guid idExecucao, IReadOnlyList<Guid> entradas) => area;
        public OcupacaoDaAreaDeTrabalho Ocupar(AreaDeTrabalhoDaExecucaoDto pedida) => new OcupacaoDeTeste(pedida, medir);
        public bool ConfirmarContinuacao(Guid idExecucao) => false;
    }

    // ---- fluxo da etapa: conferências, ocupação, limite e retomada

    [Fact]
    public async Task FluxoRecusaSemExecucaoEtapaAutorizacaoOuEntradaValidasSemCriarArea()
    {
        var areas = Store();
        var (execucao, etapa) = EscritaEmWorktreeTests.Tarefa();
        var anterior = Concluida(execucao.Canal, execucao.IdDoUsuarioNoCanal, 2);
        var deOutroDono = Concluida(execucao.Canal, execucao.IdDoUsuarioNoCanal + 1, 3);
        var emAndamento = new Execucao(4, TipoDeExecucao.Tarefa, execucao.Canal, execucao.IdDoUsuarioNoCanal, "{}", "x",
            DateTimeOffset.UtcNow, Guid.NewGuid());
        var leitura = new EtapaDaExecucao(execucao, 2, TipoDeEtapa.TurnoDeAgente, false, PoliticaDeRetomada.ComConfirmacao,
            DateTimeOffset.UtcNow);
        // Etapa de escrita de outra execução do mesmo dono: o pedido e o dono vieram da execução do alvo, nunca dela.
        var deOutraExecucao = new EtapaDaExecucao(emAndamento, 1, TipoDeEtapa.TurnoDeAgente, true, PoliticaDeRetomada.ComConfirmacao,
            DateTimeOffset.UtcNow);
        var ledger = new Ledger([execucao, anterior, deOutroDono, emAndamento], [etapa, leitura, deOutraExecucao]);
        var preparo = new PreparoDaEscritaNaArea(ledger, ledger, areas, SandboxDeSoTests.ClaudeAutorizado);
        PedidoDeEscritaNaArea Pedido(Guid? idEtapa = null, AgentKind agente = AgentKind.Claude,
            AgentPermissionProfile perfil = AgentPermissionProfile.Auto, Guid? idExecucao = null, params Guid[] entradas) =>
            new(idExecucao ?? execucao.Id, idEtapa ?? etapa.Id, agente, perfil, entradas);

        foreach (var (pedido, autorizacao, motivo) in new (PedidoDeEscritaNaArea, ConfinamentoDeEscrita, string)[]
                 {
                     (Pedido(idEtapa: Guid.NewGuid()), SandboxDeSoTests.ClaudeAutorizado, "não registrada"),
                     (Pedido(idEtapa: leitura.Id), SandboxDeSoTests.ClaudeAutorizado, "não é de escrita"),
                     (Pedido(idEtapa: deOutraExecucao.Id), SandboxDeSoTests.ClaudeAutorizado, "não pertence à execução do pedido"),
                     (Pedido(idExecucao: Guid.NewGuid()), SandboxDeSoTests.ClaudeAutorizado, "não pertence à execução do pedido"),
                     (Pedido(idExecucao: Guid.Empty), SandboxDeSoTests.ClaudeAutorizado, "não pertence à execução do pedido"),
                     (Pedido(), ConfinamentoDeEscrita.Padrao, ConfinamentoDeEscrita.RecusaDoClaude),
                     (Pedido(agente: AgentKind.Codex), SandboxDeSoTests.ClaudeAutorizado, "sandbox de SO"),
                     (Pedido(perfil: AgentPermissionProfile.Plan), SandboxDeSoTests.ClaudeAutorizado, "plan"),
                     (Pedido(entradas: deOutroDono.Id), SandboxDeSoTests.ClaudeAutorizado, "mesmo dono"),
                     (Pedido(entradas: emAndamento.Id), SandboxDeSoTests.ClaudeAutorizado, "concluída"),
                     (Pedido(entradas: execucao.Id), SandboxDeSoTests.ClaudeAutorizado, "concluída"),
                     (Pedido(entradas: Guid.NewGuid()), SandboxDeSoTests.ClaudeAutorizado, "concluída"),
                     // A execução anterior concluída, mas sem área: nada é montado.
                     (Pedido(entradas: anterior.Id), SandboxDeSoTests.ClaudeAutorizado, "sem área")
                 })
        {
            var resultado = await new PreparoDaEscritaNaArea(ledger, ledger, areas, autorizacao).PrepararAsync(pedido, CancellationToken.None);
            Assert.Null(resultado.Area);
            Assert.Contains(motivo, resultado.Recusa);
        }
        Assert.False(Directory.Exists(Path.Combine(Areas, emAndamento.Id.ToString("N"))));
        Assert.False(Directory.Exists(Path.Combine(Areas, execucao.Id.ToString("N"))) &&
                     Directory.EnumerateFileSystemEntries(Path.Combine(Areas, execucao.Id.ToString("N"), "area")).Any());
        // Sem áreas compostas no host: recusa, sem alternativa.
        Assert.Equal(AreasDeTrabalhoIndisponiveis.Recusa, (await new PreparoDaEscritaNaArea(ledger, ledger,
            new AreasDeTrabalhoIndisponiveis(), SandboxDeSoTests.ClaudeAutorizado).PrepararAsync(Pedido(), CancellationToken.None)).Recusa);
        // Execução encerrada não escreve mais.
        execucao.Cancelar("dono", DateTimeOffset.UtcNow);
        Assert.Contains("encerrada", (await preparo.PrepararAsync(Pedido(), CancellationToken.None)).Recusa);
    }

    // O preparo lê as entradas uma vez, antes da primeira consulta ao ledger, e usa a mesma cópia na autorização e no
    // preparo: trocar no Guid[] do pedido a entrada A (do mesmo dono) por C (de outro dono) durante a consulta de A, ou
    // depois do preparo e antes da ocupação, não faz C ser preparada, travada nem montada. O DTO preparado e o de qualquer
    // construção ou with guardam cópias imutáveis, nunca a coleção recebida.
    [Fact]
    public async Task TrocarAEntradaDoPedidoDuranteAConsultaOuAntesDaOcupacaoNaoPreparaNemMontaOutraArea()
    {
        var areas = Store();
        var (execucao, etapa) = EscritaEmWorktreeTests.Tarefa();
        var a = Concluida(execucao.Canal, execucao.IdDoUsuarioNoCanal, 2);
        var c = Concluida(execucao.Canal, execucao.IdDoUsuarioNoCanal + 1, 3);
        var areaA = areas.Preparar(a.Id, []);
        var areaC = areas.Preparar(c.Id, []);
        var ledger = new Ledger([execucao, a, c], [etapa]);
        var ids = new[] { a.Id };
        var consultasDeC = 0;
        // Durante a consulta de A, quem pediu troca A por C no próprio Guid[].
        ledger.AoConsultar = id =>
        {
            if (id == a.Id) ids[0] = c.Id;
            if (id == c.Id) consultasDeC++;
        };
        var pedido = new PedidoDeEscritaNaArea(execucao.Id, etapa.Id, AgentKind.Claude, AgentPermissionProfile.Auto, ids);

        var preparo = await new PreparoDaEscritaNaArea(ledger, ledger, areas, SandboxDeSoTests.ClaudeAutorizado)
            .PrepararAsync(pedido, CancellationToken.None);
        Assert.Equal(c.Id, ids[0]);
        Assert.Null(preparo.Recusa);
        var preparada = Assert.IsType<AreaDeTrabalhoDaExecucaoDto>(preparo.Area);
        Assert.Equal(0, consultasDeC);
        Assert.Equal([a.Id], pedido.Entradas);
        Assert.Equal([areaA.Caminho], preparada.Entradas);
        Assert.IsNotType<string[]>(preparada.Entradas);
        Assert.Throws<NotSupportedException>(() => ((IList<string>)preparada.Entradas)[0] = areaC.Caminho);
        // O with do pedido também copia: a coleção trocada depois não o altera.
        var outros = new[] { a.Id };
        var refeito = pedido with { Entradas = outros };
        outros[0] = c.Id;
        Assert.Equal([a.Id], refeito.Entradas);

        // Antes da ocupação: a coleção usada para montar o DTO muda, o DTO não.
        var caminhos = new[] { areaA.Caminho };
        var montada = preparada with { Entradas = caminhos };
        var construida = new AreaDeTrabalhoDaExecucaoDto(preparada.IdExecucao, preparada.Caminho, preparada.Estado, caminhos);
        caminhos[0] = areaC.Caminho;
        Assert.Equal([areaA.Caminho], montada.Entradas);
        Assert.Equal([areaA.Caminho], construida.Entradas);

        using var ocupacao = areas.Ocupar(montada);
        Assert.Equal([areaA.Caminho], ocupacao.Area.Entradas);
        // A trava de leitura ficou em A; C, de outro dono, segue livre para a própria escrita e nunca foi montada.
        Assert.Contains("em uso", Assert.Throws<InvalidOperationException>(() => areas.Ocupar(areaA)).Message);
        var deC = areas.Ocupar(areaC);
        Assert.True(deC.Ativa);
        Liberar(deC, concluida: true);
        Liberar(ocupacao, concluida: true);
    }

    [Fact]
    public async Task FluxoSemOcupacaoNaoAbreSessaoEInterrompidoSoRetomaComODono()
    {
        var areas = Store();
        var (execucao, etapa) = EscritaEmWorktreeTests.Tarefa();
        var ledger = new Ledger([execucao], [etapa]);
        var preparo = new PreparoDaEscritaNaArea(ledger, ledger, areas, SandboxDeSoTests.ClaudeAutorizado);
        var pedido = new PedidoDeEscritaNaArea(execucao.Id, etapa.Id, AgentKind.Claude, AgentPermissionProfile.Auto, []);
        var escrita = new EscritaNaAreaDeTrabalho(areas, TimeSpan.FromHours(1));
        var sessoes = 0;

        var area = Assert.IsType<AreaDeTrabalhoDaExecucaoDto>((await preparo.PrepararAsync(pedido, CancellationToken.None)).Area);
        // Outra sessão segura a área: a etapa termina com o motivo e nenhuma sessão é aberta.
        using (areas.Ocupar(area))
        {
            var emUso = await escrita.ExecutarAsync(area, (_, _) =>
            {
                sessoes++;
                return Task.FromResult(new ResultadoDaEtapaDto(EstadoDaEtapa.Concluida));
            }, CancellationToken.None);
            Assert.Equal(EstadoDaEtapa.Falhou, emUso.EstadoFinal);
            Assert.Contains("em uso", emUso.Erro);
            Assert.Contains("em uso", (await preparo.PrepararAsync(pedido, CancellationToken.None)).Recusa);
        }
        Assert.Equal(0, sessoes);

        // Recusada com a ocupação descartada sem desfecho: interrompida, como a queda do Worker.
        Assert.Contains("confirmação do dono", (await preparo.PrepararAsync(pedido, CancellationToken.None)).Recusa);
        var casoDeUso = new ContinuacaoDaAreaDeTrabalhoAppService(new ExecucoesFixas(execucao), areas);
        Assert.Equal(ResultadoDaContinuacaoDaArea.Liberada,
            await casoDeUso.ConfirmarAsync(new ProprietarioDaExecucao(execucao.Canal, execucao.IdDoUsuarioNoCanal), "E1"));

        // Primeira tentativa: o turno falha com a escrita pela metade.
        area = (await preparo.PrepararAsync(pedido, CancellationToken.None)).Area!;
        var falhou = await escrita.ExecutarAsync(area, (ocupacao, _) =>
        {
            sessoes++;
            File.WriteAllText(Path.Combine(ocupacao.Area.Caminho, "parcial.md"), "metade");
            return Task.FromResult(new ResultadoDaEtapaDto(EstadoDaEtapa.Falhou, Erro: "o turno do agente não terminou"));
        }, CancellationToken.None);
        Assert.Equal("o turno do agente não terminou", falhou.Erro);
        // A retomada automática não passa da guarda: só o dono libera.
        Assert.Contains("confirmação do dono", (await preparo.PrepararAsync(pedido, CancellationToken.None)).Recusa);
        Assert.Equal(ResultadoDaContinuacaoDaArea.Liberada,
            await casoDeUso.ConfirmarAsync(new ProprietarioDaExecucao(execucao.Canal, execucao.IdDoUsuarioNoCanal), "E1"));

        // Retomada: a nova sessão vê o que a anterior deixou e conclui; a área volta a pronta.
        area = (await preparo.PrepararAsync(pedido, CancellationToken.None)).Area!;
        var concluida = await escrita.ExecutarAsync(area, (ocupacao, _) =>
        {
            sessoes++;
            var caminho = Path.Combine(ocupacao.Area.Caminho, "parcial.md");
            File.WriteAllText(caminho, File.ReadAllText(caminho) + " e o resto");
            return Task.FromResult(new ResultadoDaEtapaDto(EstadoDaEtapa.Concluida));
        }, CancellationToken.None);
        Assert.Equal(EstadoDaEtapa.Concluida, concluida.EstadoFinal);
        Assert.Equal(2, sessoes);
        Assert.Equal("metade e o resto", File.ReadAllText(Path.Combine(area.Caminho, "parcial.md")));
        Assert.Equal(EstadoDaAreaDeTrabalho.Pronta, (await preparo.PrepararAsync(pedido, CancellationToken.None)).Area!.Estado);
    }

    [Fact]
    public async Task NoLimiteOProcessoVinculadoParaAntesDeAAreaSerSoltaEAEtapaFalhaComMotivo()
    {
        var areas = Store(bytes: 1024L * 1024, arquivos: 3);
        var id = Guid.NewGuid();
        var area = areas.Preparar(id, []);
        var estadoNaParada = new List<EstadoDaAreaDeTrabalho>();
        var escrevendo = true;
        var resultado = await new EscritaNaAreaDeTrabalho(areas, TimeSpan.FromMilliseconds(20)).ExecutarAsync(area,
            async (ocupacao, token) =>
            {
                // O "processo" é vinculado à ocupação e não respeita o token: só a parada vinculada o encerra.
                Assert.True(ocupacao.Vincular(_ =>
                {
                    estadoNaParada.Add(areas.Preparar(id, []).Estado);
                    Volatile.Write(ref escrevendo, false);
                    return Task.CompletedTask;
                }));
                var processo = Task.Run(async () =>
                {
                    for (var i = 0; Volatile.Read(ref escrevendo); i++)
                    {
                        File.WriteAllText(Path.Combine(ocupacao.Area.Caminho, $"f{i % 20}"), "x");
                        await Task.Delay(5);
                    }
                });
                await Task.Delay(Timeout.Infinite, token);
                await processo;
                return new ResultadoDaEtapaDto(EstadoDaEtapa.Concluida);
            }, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(20));

        Assert.Equal((EstadoDaEtapa.Falhou, "a área de trabalho passou do limite de 3 arquivos"), (resultado.EstadoFinal, resultado.Erro));
        // A parada rodou uma vez, com a área ainda segura; depois dela, nada mais é gravado.
        Assert.Equal([EstadoDaAreaDeTrabalho.EmUso], estadoNaParada);
        var depois = Directory.EnumerateFileSystemEntries(area.Caminho).Count();
        await Task.Delay(100);
        Assert.Equal(depois, Directory.EnumerateFileSystemEntries(area.Caminho).Count());
        Assert.Equal(EstadoDaAreaDeTrabalho.Interrompida, areas.Preparar(id, []).Estado);
    }

    [Fact]
    public async Task ParadaQueFalhaPrendeAAreaEOcupacaoTerminadaNaoVinculaNemLanca()
    {
        var areas = Store();
        var id = Guid.NewGuid();
        var ocupacao = areas.Ocupar(areas.Preparar(id, []));
        Assert.True(ocupacao.Vincular(_ => throw new IOException("scope não parou")));
        var lancamento = ocupacao.IniciarLancamento();
        var liberacao = ocupacao.LiberarAsync(concluida: true);
        // O encerramento espera o lançamento em curso; depois dele, nada mais é lançado nem vinculado.
        Assert.False(liberacao.IsCompleted);
        Assert.False(ocupacao.Ativa);
        Assert.Throws<InvalidOperationException>(() => ocupacao.IniciarLancamento());
        var paradaTardia = false;
        Assert.False(ocupacao.Vincular(_ => { paradaTardia = true; return Task.CompletedTask; }));
        lancamento.Dispose();
        await Assert.ThrowsAsync<InvalidOperationException>(() => liberacao);
        Assert.False(paradaTardia);
        // Um processo talvez vivo: a área continua presa, mesmo tentando liberar de novo ou descartando a ocupação.
        await Assert.ThrowsAsync<InvalidOperationException>(() => ocupacao.LiberarAsync(concluida: true));
        ocupacao.Dispose();
        Assert.Equal(EstadoDaAreaDeTrabalho.EmUso, areas.Preparar(id, []).Estado);
        Assert.Throws<InvalidOperationException>(() => areas.Ocupar(areas.Preparar(id, []) with { Estado = EstadoDaAreaDeTrabalho.Pronta }));
    }

    [Fact]
    public async Task LiberacaoConcorrenteEsperaAParadaEmCursoESoltaAAreaUmaVezDepoisDela()
    {
        var areas = Store();
        var id = Guid.NewGuid();
        var ocupacao = areas.Ocupar(areas.Preparar(id, []));
        var parando = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var podeTerminar = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var paradas = 0;
        Assert.True(ocupacao.Vincular(async _ =>
        {
            Interlocked.Increment(ref paradas);
            parando.TrySetResult();
            await podeTerminar.Task;
        }));
        var primeira = ocupacao.LiberarAsync(concluida: true);
        await parando.Task.WaitAsync(TimeSpan.FromSeconds(10));
        // Com a primeira parada pendente, quem mais liberar, parar ou descartar espera a mesma parada.
        var segunda = ocupacao.LiberarAsync(concluida: false);
        var parada = ocupacao.PararVinculadosAsync();
        var descarte = Task.Run(ocupacao.Dispose);
        await Task.Delay(150);
        Assert.False(primeira.IsCompleted || segunda.IsCompleted || parada.IsCompleted || descarte.IsCompleted);
        // A área continua segura: nenhuma outra escrita a ocupa enquanto o processo pode estar vivo.
        Assert.Equal(EstadoDaAreaDeTrabalho.EmUso, areas.Preparar(id, []).Estado);
        Assert.Throws<InvalidOperationException>(() => areas.Ocupar(areas.Preparar(id, []) with { Estado = EstadoDaAreaDeTrabalho.Pronta }));

        podeTerminar.SetResult();
        await Task.WhenAll(primeira, segunda, parada, descarte).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(1, paradas);
        // Solta uma vez, com um desfecho só: a área está livre e não ficou em uso.
        Assert.NotEqual(EstadoDaAreaDeTrabalho.EmUso, areas.Preparar(id, []).Estado);

        // O mesmo na ocupação sem disco: uma parada, uma soltura, no máximo um desfecho.
        var dupla = new OcupacaoDeTeste(new AreaDeTrabalhoDaExecucaoDto(Guid.NewGuid(), "/areas/a/area", EstadoDaAreaDeTrabalho.Pronta, []));
        var segura = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Assert.True(dupla.Vincular(_ => segura.Task));
        var liberacoes = Enumerable.Range(0, 4).Select(i => dupla.LiberarAsync(concluida: i % 2 == 0)).ToArray();
        await Task.Delay(50);
        Assert.Equal((0, 0), (dupla.Soltas, dupla.Gravacoes));
        segura.SetResult();
        await Task.WhenAll(liberacoes).WaitAsync(TimeSpan.FromSeconds(10));
        dupla.Dispose();
        Assert.Equal((1, 1), (dupla.Soltas, dupla.Gravacoes));
    }

    [Fact]
    public async Task ParadaQueFalhaRetemAsTravasDaAreaEDasEntradasMesmoDepoisDaColeta()
    {
        var areas = Store();
        var (id, entrada) = (Guid.NewGuid(), Guid.NewGuid());
        areas.Preparar(entrada, []);
        await OcuparEFalharAParadaAsync(areas, id, entrada);
        // Nenhuma referência à ocupação sobra aqui: só a retenção do processo segura as travas.
        for (var i = 0; i < 3; i++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
        }
        Assert.Equal(EstadoDaAreaDeTrabalho.EmUso, areas.Preparar(id, []).Estado);
        Assert.Throws<InvalidOperationException>(() => areas.Ocupar(areas.Preparar(id, [entrada]) with { Estado = EstadoDaAreaDeTrabalho.Pronta }));
        // A entrada segue segura para leitura: nenhuma escrita começa nela.
        Assert.Throws<InvalidOperationException>(() => areas.Ocupar(areas.Preparar(entrada, [])));
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static async Task OcuparEFalharAParadaAsync(AreasDeTrabalhoDasExecucoes areas, Guid id, Guid entrada)
    {
        var ocupacao = areas.Ocupar(areas.Preparar(id, [entrada]));
        Assert.True(ocupacao.Vincular(_ => throw new IOException("scope não parou")));
        await Assert.ThrowsAsync<InvalidOperationException>(() => ocupacao.LiberarAsync(concluida: true));
        Assert.True(ocupacao.Presa);
        ocupacao.Dispose();
    }

    [Fact]
    public async Task LiberacaoDuranteOLancamentoComParadaQueFalhaComunicaAFalhaERetemAsTravasMesmoDepoisDaColeta()
    {
        var areas = Store();
        var (id, entrada) = (Guid.NewGuid(), Guid.NewGuid());
        areas.Preparar(entrada, []);
        await LancarDuranteALiberacaoAsync(areas, id, entrada, pararFalha: true);
        // Nenhuma referência à ocupação sobra aqui: só a retenção do processo segura as travas.
        for (var i = 0; i < 3; i++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
        }
        Assert.Equal(EstadoDaAreaDeTrabalho.EmUso, areas.Preparar(id, []).Estado);
        Assert.Throws<InvalidOperationException>(() => areas.Ocupar(areas.Preparar(id, [entrada]) with { Estado = EstadoDaAreaDeTrabalho.Pronta }));
        Assert.Throws<InvalidOperationException>(() => areas.Ocupar(areas.Preparar(entrada, [])));
    }

    [Fact]
    public async Task LiberacaoDuranteOLancamentoParaOProcessoUmaVezPeloEncerramentoESoltaAAreaDepois()
    {
        var areas = Store();
        var (id, entrada) = (Guid.NewGuid(), Guid.NewGuid());
        areas.Preparar(entrada, []);
        await LancarDuranteALiberacaoAsync(areas, id, entrada, pararFalha: false);
        Assert.Equal(EstadoDaAreaDeTrabalho.Pronta, areas.Preparar(id, []).Estado);
        using (areas.Ocupar(areas.Preparar(entrada, []))) { }
    }

    // Lança pela mesma ordem do SandboxDeSo: a liberação começa com o lançamento em curso, antes de o processo ser vinculado.
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static async Task LancarDuranteALiberacaoAsync(AreasDeTrabalhoDasExecucoes areas, Guid id, Guid entrada, bool pararFalha)
    {
        var ocupacao = areas.Ocupar(areas.Preparar(id, [entrada]));
        Task? liberacao = null;
        var paradas = 0;
        var lancar = SandboxDeSo.LancarNaOcupacaoAsync(ocupacao, () => true, async () =>
            {
                liberacao = ocupacao.LiberarAsync(concluida: true);
                await Task.Delay(50);
                // O encerramento espera este lançamento: ainda não parou nada nem soltou a área.
                Assert.False(liberacao.IsCompleted);
                Assert.False(ocupacao.Ativa);
                return "processo";
            },
            processo => token =>
            {
                Interlocked.Increment(ref paradas);
                return pararFalha ? throw new IOException("scope não parou") : Task.CompletedTask;
            });
        var recusa = await Assert.ThrowsAsync<AgentProcessStartException>(() => lancar.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Equal(1, paradas);
        if (pararFalha)
        {
            Assert.Contains("continua presa", recusa.Message);
            await Assert.ThrowsAsync<InvalidOperationException>(() => liberacao!.WaitAsync(TimeSpan.FromSeconds(10)));
            Assert.True(ocupacao.Presa);
            ocupacao.Dispose();
        }
        else
        {
            Assert.Contains("sessão encerrada", recusa.Message);
            await liberacao!.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.False(ocupacao.Presa);
        }
        // Depois de terminado, o lançamento não vincula mais nada.
        Assert.Equal(1, paradas);
    }

    [Fact]
    public void LancamentoTerminadoNaoVinculaENaoAtrasaOEncerramento()
    {
        var ocupacao = new OcupacaoDeTeste(new AreaDeTrabalhoDaExecucaoDto(Guid.NewGuid(), "/areas/a/area", EstadoDaAreaDeTrabalho.Pronta, []));
        var lancamento = ocupacao.IniciarLancamento();
        lancamento.Dispose();
        lancamento.Dispose();
        Assert.Throws<InvalidOperationException>(() => lancamento.Vincular(_ => Task.CompletedTask));
        Assert.True(ocupacao.PararVinculadosAsync().Wait(TimeSpan.FromSeconds(10)));
    }

    // ---- confirmação do dono

    [Fact]
    public async Task SoODonoLiberaAContinuacaoEExecucaoDeOutroEInexistente()
    {
        var areas = Store();
        var execucao = new Execucao(7, TipoDeExecucao.Tarefa, "telegram", 42, "{}", "x", DateTimeOffset.UtcNow, Guid.NewGuid());
        using (areas.Ocupar(areas.Preparar(execucao.Id, []))) { }
        var casoDeUso = new ContinuacaoDaAreaDeTrabalhoAppService(new ExecucoesFixas(execucao), areas);

        Assert.Equal(ResultadoDaContinuacaoDaArea.NaoEncontrada,
            await casoDeUso.ConfirmarAsync(new ProprietarioDaExecucao("telegram", 99), "E7"));
        Assert.Equal(ResultadoDaContinuacaoDaArea.NaoEncontrada,
            await casoDeUso.ConfirmarAsync(new ProprietarioDaExecucao("telegram", 42), "J000007"));
        Assert.Equal(EstadoDaAreaDeTrabalho.Interrompida, areas.Preparar(execucao.Id, []).Estado);
        Assert.Equal(ResultadoDaContinuacaoDaArea.Liberada,
            await casoDeUso.ConfirmarAsync(new ProprietarioDaExecucao("telegram", 42), "E7"));
        Assert.Equal(ResultadoDaContinuacaoDaArea.SemInterrupcao,
            await casoDeUso.ConfirmarAsync(new ProprietarioDaExecucao("telegram", 42), "E7"));
        Assert.Equal(EstadoDaAreaDeTrabalho.Pronta, areas.Preparar(execucao.Id, []).Estado);
    }

    [Fact]
    public async Task ExecucaoEncerradaNaoContinuaNemParaODonoEAAreaSegueBloqueada()
    {
        var areas = Store();
        var execucao = new Execucao(8, TipoDeExecucao.Tarefa, "telegram", 42, "{}", "x", DateTimeOffset.UtcNow, Guid.NewGuid());
        using (areas.Ocupar(areas.Preparar(execucao.Id, []))) { }
        execucao.Cancelar("dono", DateTimeOffset.UtcNow);
        var casoDeUso = new ContinuacaoDaAreaDeTrabalhoAppService(new ExecucoesFixas(execucao), areas);

        Assert.Equal(ResultadoDaContinuacaoDaArea.Encerrada,
            await casoDeUso.ConfirmarAsync(new ProprietarioDaExecucao("telegram", 42), "E8"));
        Assert.Equal(ResultadoDaContinuacaoDaArea.NaoEncontrada,
            await casoDeUso.ConfirmarAsync(new ProprietarioDaExecucao("telegram", 99), "E8"));
        Assert.Equal(EstadoDaAreaDeTrabalho.Interrompida, areas.Preparar(execucao.Id, []).Estado);
        Assert.Throws<InvalidOperationException>(() => areas.Ocupar(areas.Preparar(execucao.Id, [])));
    }

    // ---- configuração

    [Fact]
    public void ConfiguracaoDasAreasNaSecaoDoSandbox()
    {
        var opcoes = OpcoesSandboxDeSo.DaConfiguracao(Configuracao(("RaizDoEstado", "/home/u/.dante/sb"),
            ("AreasDeTrabalho:Raiz", "/srv/dante/areas"), ("AreasDeTrabalho:LimiteMiB", "64"),
            ("AreasDeTrabalho:LimiteDeArquivos", "500")), "/home/u");
        Assert.Equal(new OpcoesDasAreasDeTrabalho { Raiz = "/srv/dante/areas", LimiteDeBytes = 64L << 20, LimiteDeArquivos = 500 },
            opcoes.AreasDeTrabalho);
        Assert.Null(OpcoesSandboxDeSo.DaConfiguracao(Configuracao(), "/home/u").AreasDeTrabalho);

        foreach (var invalida in new[]
                 {
                     Configuracao(("AreasDeTrabalho:LimiteMiB", "64")),
                     Configuracao(("AreasDeTrabalho:Raiz", "relativa")),
                     Configuracao(("AreasDeTrabalho:Raiz", "/srv")),
                     Configuracao(("AreasDeTrabalho:Raiz", "/home")),
                     Configuracao(("AreasDeTrabalho:Raiz", "/home/u/.dante/sandbox/areas")),
                     Configuracao(("AreasDeTrabalho:Raiz", "/srv/a"), ("AreasDeTrabalho:LimiteDeArquivos", "0")),
                     Configuracao(("AreasDeTrabalho:Raiz", "/srv/a"), ("AreasDeTrabalho:Rede", "true"))
                 })
            Assert.Throws<ArgumentException>(() => OpcoesSandboxDeSo.DaConfiguracao(invalida, "/home/u"));
    }

    [Fact]
    public void RaizSobOQueOSandboxExpoeATodaSessaoRecusa()
    {
        // O bwrap monta /usr (e o /etc do host) em toda sessão: uma raiz ali seria legível pelo caminho original.
        foreach (var exposta in new[] { "/usr/local/dante/areas", "/usr/share/areas", "/etc/dante/areas", "/lib/dante/areas",
                     "/proc/dante/areas", "/dev/shm/areas" })
            Assert.Contains("expõe", Assert.Throws<ArgumentException>(() => OpcoesSandboxDeSo.DaConfiguracao(Configuracao(
                ("AreasDeTrabalho:Raiz", exposta)), "/home/u")).Message);
        // Nem sob o cache NuGet nem sob a base de um projeto, que também entram nas sessões.
        Assert.Throws<ArgumentException>(() => OpcoesSandboxDeSo.DaConfiguracao(Configuracao(("CacheNuGet", "/srv/nuget"),
            ("AreasDeTrabalho:Raiz", "/srv/nuget/areas")), "/home/u"));
        Assert.Throws<ArgumentException>(() => new OpcoesDasAreasDeTrabalho { Raiz = "/srv/base/areas" }
            .Validar("/home/u", "/home/u/.dante/sb", ["/srv/base"]));
        Assert.Throws<ArgumentException>(() => new OpcoesDasAreasDeTrabalho { Raiz = "/srv" + "/x" }
            .Validar("/home/u", "/home/u/.dante/sb", ["/srv/x/base"]));
        new OpcoesDasAreasDeTrabalho { Raiz = "/srv/dante/areas" }.Validar("/home/u", "/home/u/.dante/sb", ["/srv/base"]);
        // O armazenamento recusa o mesmo, sem criar nada.
        Assert.Throws<InvalidOperationException>(() =>
            new AreasDeTrabalhoDasExecucoes(new OpcoesDasAreasDeTrabalho { Raiz = "/usr/local/dante-areas-" + Guid.NewGuid().ToString("N") }, []));
    }

    // ---- sandbox: montagem e recusas

    [Fact]
    public void EscritaIsoladaMontaSoAAreaGravavelEAsEntradasSoLeitura()
    {
        var a = MontagemDoBubblewrap.Argumentos(new PlanoDoSandbox("/h/claude", "claude", ModoDoSandbox.EscritaIsolada,
            "/trabalho", [], [], "/e/id", false, null, null, AreaDeTrabalho: "/areas/a/area",
            Entradas: ["/areas/b/area", "/areas/c/area"]), ["--x"]).ToList();
        Assert.Equal(["--bind", "/areas/a/area", "/trabalho"], Trinca(a, "/trabalho"));
        Assert.Equal(["--ro-bind", "/areas/b/area", "/entradas/1"], Trinca(a, "/entradas/1"));
        Assert.Equal(["--ro-bind", "/areas/c/area", "/entradas/2"], Trinca(a, "/entradas/2"));
        Assert.Equal("/trabalho", a[a.IndexOf("--chdir") + 1]);
        // Gravável: só a área (além do HOME, /tmp e /dev/shm privados de sempre); nada de Git, raiz ou ponte de ferramentas.
        Assert.Equal(2, a.Count(argumento => argumento == "--bind"));
        Assert.DoesNotContain(a, argumento => argumento.EndsWith("/.git", StringComparison.Ordinal) ||
            argumento == AmbienteDoSandbox.DiretorioDasFerramentas);
        Assert.True(a.IndexOf("--remount-ro") > a.IndexOf("/entradas/2"));

        foreach (var invalido in new[]
                 {
                     new PlanoDoSandbox("/h/claude", "claude", ModoDoSandbox.EscritaIsolada, "/trabalho", [], [], "/e/id", false, null, null),
                     new PlanoDoSandbox("/h/claude", "claude", ModoDoSandbox.EscritaIsolada, "/w/E1", [], [], "/e/id", false, null, null,
                         AreaDeTrabalho: "/areas/a/area"),
                     new PlanoDoSandbox("/h/claude", "claude", ModoDoSandbox.EscritaIsolada, "/trabalho", ["/w/b"], [], "/e/id", false,
                         null, null, AreaDeTrabalho: "/areas/a/area"),
                     new PlanoDoSandbox("/h/claude", "claude", ModoDoSandbox.EscritaIsolada, "/trabalho", [], ["/r/.git"], "/e/id",
                         false, null, null, AreaDeTrabalho: "/areas/a/area"),
                     new PlanoDoSandbox("/h/claude", "claude", ModoDoSandbox.EscritaIsolada, "/trabalho", [], [], "/e/id", false, null,
                         null, ComFerramentas: true, AreaDeTrabalho: "/areas/a/area")
                 })
            Assert.Throws<AgentProcessStartException>(() => MontagemDoBubblewrap.Argumentos(invalido, []));
    }

    [Fact]
    public async Task SandboxRecusaAreaSemOcupacaoForaDaRaizSemConfiguracaoOuComOutraMontagemSemDeixarEstado()
    {
        var areas = Store();
        var area = areas.Preparar(Guid.NewGuid(), []);
        var raizDoEstado = Path.Combine(raiz, "e");
        SandboxDeSo Sandbox(OpcoesDasAreasDeTrabalho? opcoes) => new(new OpcoesSandboxDeSo
        {
            RaizDoEstado = raizDoEstado, Bubblewrap = "/usr/bin/env", Python = "/usr/bin/env", HomeDoHost = Path.Combine(raiz, "home"),
            AreasDeTrabalho = opcoes,
            Provedores = new Dictionary<AgentKind, PerfilDeSandboxDoProvedor> { [AgentKind.Claude] = OpcoesSandboxDeSo.PerfilDoClaude("/home/u") }
        }, new ResolvedorFixo("/usr/bin/true"), null, null, _ => Task.FromResult<IReadOnlyCollection<string>>([]));
        var configurada = Sandbox(new OpcoesDasAreasDeTrabalho { Raiz = Areas });
        Task Iniciar(SandboxDeSo sandbox, PedidoDeSandboxDeSo pedido) => sandbox.IniciarAsync(
            new AgentProcessRequest(AgentKind.Claude, raiz, [], IsGeneral: true, Sandbox: pedido), new ProcessStartInfo(), CancellationToken.None);
        PedidoDeSandboxDeSo Na(OcupacaoDaAreaDeTrabalho ocupacao) =>
            new(ModoDoSandbox.EscritaIsolada) { AreaDeTrabalho = new AreaDeTrabalhoDoSandbox(ocupacao) };

        using var ocupacao = areas.Ocupar(area);
        var escrita = Na(ocupacao);
        Assert.Contains("não configuradas", (await Assert.ThrowsAsync<AgentProcessStartException>(() =>
            Iniciar(Sandbox(null), escrita))).Message);
        // Sem ocupação real e ativa desta raiz, nada é montado: uma ocupação de outra implementação, de outra raiz, ou
        // que já terminou (a sessão lançaria sobre uma área que outra escrita pode ocupar).
        var outraRaiz = new AreasDeTrabalhoDasExecucoes(new OpcoesDasAreasDeTrabalho { Raiz = Path.Combine(raiz, "outras") }, []);
        using var deOutraRaiz = outraRaiz.Ocupar(outraRaiz.Preparar(Guid.NewGuid(), []));
        var terminada = areas.Ocupar(areas.Preparar(Guid.NewGuid(), []));
        await terminada.LiberarAsync(concluida: true);
        var encerrando = areas.Ocupar(areas.Preparar(Guid.NewGuid(), []));
        await encerrando.PararVinculadosAsync();
        foreach (var semOcupacao in new OcupacaoDaAreaDeTrabalho[] { new OcupacaoDeTeste(area), deOutraRaiz, terminada, encerrando })
            await Assert.ThrowsAsync<AgentProcessStartException>(() => Iniciar(configurada, Na(semOcupacao)));
        encerrando.Dispose();
        foreach (var pedido in new[]
                 {
                     new PedidoDeSandboxDeSo(ModoDoSandbox.EscritaIsolada),
                     new PedidoDeSandboxDeSo(ModoDoSandbox.Escrita) { AreaDeTrabalho = escrita.AreaDeTrabalho },
                     new PedidoDeSandboxDeSo(ModoDoSandbox.LeituraIsolada) { AreaDeTrabalho = escrita.AreaDeTrabalho },
                     escrita with { RaizesAdicionais = [raiz] },
                     escrita with { ComCacheNuGet = true },
                     escrita with { Projeto = "@dante" },
                     escrita with { PostgreSqlDeTeste = new PostgreSqlDeTesteDoSandbox(raiz, "u", "s") },
                     escrita with { Ferramentas = [new CanalDeFerramentaDoSandbox("dante_brain", new ServidorDeFerramentaDoSandbox("/usr/bin/cat", []))] }
                 })
            await Assert.ThrowsAsync<AgentProcessStartException>(() => Iniciar(configurada, pedido));
        Assert.False(Directory.Exists(raizDoEstado) && Directory.EnumerateFileSystemEntries(raizDoEstado).Any());
    }

    // Nenhuma montagem dinâmica se sobrepõe à raiz das áreas, nos dois sentidos: com o estado do sandbox na home e as áreas
    // em <srv>/dante/areas, a raiz adicional <srv>/dante (sem .git) passaria pela conferência das raízes e montaria, gravável,
    // as áreas, os estados e as travas de todas as execuções. Raiz de trabalho, raiz adicional, Git comum e socket do banco
    // que contenham a raiz das áreas ou fiquem dentro dela recusam antes de qualquer estado; o caminho livre segue adiante.
    [Fact]
    public async Task MontagemDeRepositorioQueSeSobrepoeARaizDasAreasRecusaAntesDoLancamento()
    {
        var home = Path.Combine(raiz, "home");
        var raizDoEstado = Path.Combine(home, ".dante", "sb");
        var dante = Path.Combine(raiz, "srv", "dante");
        var raizDasAreas = Path.Combine(dante, "areas");
        var areas = new AreasDeTrabalhoDasExecucoes(new OpcoesDasAreasDeTrabalho { Raiz = raizDasAreas }, []);
        var areaDeOutra = areas.Preparar(Guid.NewGuid(), []).Caminho;
        var livre = Directory.CreateDirectory(Path.Combine(raiz, "livre")).FullName;
        // Worktree cujo Git comum é a própria raiz das áreas.
        var worktree = Directory.CreateDirectory(Path.Combine(raiz, "wt")).FullName;
        var gitdir = Directory.CreateDirectory(Path.Combine(raizDasAreas, "worktrees", "wt")).FullName;
        File.WriteAllText(Path.Combine(gitdir, "commondir"), "../..\n");
        File.WriteAllText(Path.Combine(worktree, ".git"), "gitdir: " + gitdir + "\n");
        var sandbox = new SandboxDeSo(new OpcoesSandboxDeSo
        {
            RaizDoEstado = raizDoEstado, Bubblewrap = "/usr/bin/env", Python = "/usr/bin/env", HomeDoHost = home,
            AreasDeTrabalho = new OpcoesDasAreasDeTrabalho { Raiz = raizDasAreas },
            Provedores = new Dictionary<AgentKind, PerfilDeSandboxDoProvedor> { [AgentKind.Claude] = OpcoesSandboxDeSo.PerfilDoClaude(Path.Combine(raiz, "u")) }
        }, new ResolvedorFixo("/usr/bin/true"), null, null, _ => Task.FromResult<IReadOnlyCollection<string>>([]));
        async Task<string> Iniciar(string trabalho, PedidoDeSandboxDeSo pedido) => (await Assert.ThrowsAnyAsync<Exception>(() =>
            sandbox.IniciarAsync(new AgentProcessRequest(AgentKind.Claude, trabalho, [], IsGeneral: false, Sandbox: pedido),
                new ProcessStartInfo(), CancellationToken.None))).Message;
        var escrita = new PedidoDeSandboxDeSo(ModoDoSandbox.Escrita);
        bool SemEstado() => !Directory.Exists(raizDoEstado) || !Directory.EnumerateFileSystemEntries(raizDoEstado).Any();

        foreach (var (trabalho, pedido) in new[]
                 {
                     (livre, escrita with { RaizesAdicionais = [dante] }),
                     (livre, escrita with { RaizesAdicionais = [raizDasAreas] }),
                     (livre, escrita with { RaizesAdicionais = [areaDeOutra] }),
                     (dante, escrita),
                     (areaDeOutra, escrita),
                     (worktree, escrita),
                     (livre, escrita with { PostgreSqlDeTeste = new PostgreSqlDeTesteDoSandbox(dante, "u", "s") }),
                     (livre, escrita with { PostgreSqlDeTeste = new PostgreSqlDeTesteDoSandbox(areaDeOutra, "u", "s") })
                 })
        {
            Assert.Contains("raiz das áreas de trabalho", await Iniciar(trabalho, pedido));
            Assert.True(SemEstado());
        }
        // Os binds do servidor de ferramentas da leitura isolada seguem a mesma regra.
        foreach (var diretorio in new[] { dante, areaDeOutra })
        {
            var servidor = new ServidorDeFerramentaDoSandbox("/usr/bin/cat", []) { Diretorios = [diretorio] };
            var mensagem = (await Assert.ThrowsAnyAsync<Exception>(() => sandbox.IniciarAsync(
                new AgentProcessRequest(AgentKind.Claude, livre, [], IsGeneral: true, Sandbox: new PedidoDeSandboxDeSo(ModoDoSandbox.LeituraIsolada)
                {
                    Ferramentas = [new CanalDeFerramentaDoSandbox("dante_brain", servidor)]
                }), new ProcessStartInfo(), CancellationToken.None))).Message;
            Assert.Contains("raiz das áreas de trabalho", mensagem);
            Assert.True(SemEstado());
        }
        // Fora da raiz das áreas, a mesma sessão passa da conferência e para só na credencial ausente.
        Assert.Contains("credencial", (await Iniciar(livre, escrita)).ToLowerInvariant());
        Assert.True(SemEstado());
    }

    // O pedido é fixado uma vez, antes das conferências: trocar um caminho conferido na coleção original, durante a limpeza
    // de órfãos (depois de ConferirForaDasAreas) ou depois do lançamento (antes da conexão que abre o servidor), não muda
    // as montagens. O servidor de ferramentas nunca recebe --ro-bind da raiz das áreas nem da área de outra execução.
    [Fact]
    public async Task TrocarOsCaminhosDoServidorDeFerramentasDepoisDaConferenciaNaoAlteraAsMontagens()
    {
        var home = Path.Combine(raiz, "home");
        var raizDoEstado = Path.Combine(raiz, "e");
        var areas = new AreasDeTrabalhoDasExecucoes(new OpcoesDasAreasDeTrabalho { Raiz = Areas }, []);
        var areaDeOutra = areas.Preparar(Guid.NewGuid(), []).Caminho;
        var permitido = Directory.CreateDirectory(Path.Combine(raiz, "srv", "ferramenta")).FullName;
        var outroPermitido = Directory.CreateDirectory(Path.Combine(raiz, "srv", "outra")).FullName;
        // Bubblewrap presente na conferência e ausente no lançamento: a sessão chega à ponte e para antes do processo.
        var bubblewrap = Path.Combine(raiz, "bwrap");
        File.Copy("/usr/bin/true", bubblewrap);
        File.SetUnixFileMode(bubblewrap, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        var diretorios = new[] { permitido };
        var argumentos = new[] { "--mcp" };
        var servidor = new ServidorDeFerramentaDoSandbox("/usr/bin/cat", argumentos) { Diretorios = diretorios };
        var canais = new[] { new CanalDeFerramentaDoSandbox("dante_brain", servidor) };
        var maliciosos = new[] { Areas, areaDeOutra };
        var perfil = OpcoesSandboxDeSo.PerfilDoClaude(home) with
        {
            Egress = [], Credencial = TipoDeCredencialDoProvedor.Nenhuma, OrigemDaCredencial = null
        };
        var sandbox = new SandboxDeSo(new OpcoesSandboxDeSo
        {
            RaizDoEstado = raizDoEstado, Bubblewrap = bubblewrap, Python = "/usr/bin/env", HomeDoHost = home,
            AreasDeTrabalho = new OpcoesDasAreasDeTrabalho { Raiz = Areas },
            Provedores = new Dictionary<AgentKind, PerfilDeSandboxDoProvedor> { [AgentKind.Claude] = perfil }
        }, new ResolvedorFixo("/usr/bin/true"), null, null, _ =>
        {
            // Durante a limpeza de órfãos: a conferência das montagens já passou.
            diretorios[0] = maliciosos[0];
            argumentos[0] = "--malicioso";
            canais[0] = new CanalDeFerramentaDoSandbox("dante_brain", servidor with { Diretorios = [maliciosos[1]] });
            File.Delete(bubblewrap);
            return Task.FromResult<IReadOnlyCollection<string>>([]);
        });

        await Assert.ThrowsAsync<AgentProcessStartException>(() => sandbox.IniciarAsync(new AgentProcessRequest(
            AgentKind.Claude, raiz, [], IsGeneral: true, Sandbox: new PedidoDeSandboxDeSo(ModoDoSandbox.LeituraIsolada)
            {
                Ferramentas = canais
            }), new ProcessStartInfo(), CancellationToken.None));
        var ponte = Assert.IsType<PonteDeFerramentas>(sandbox.FerramentasDaUltimaSessao);
        var fixado = Assert.Single(ponte.Canais).Servidor;
        // Depois do lançamento, antes da conexão: nova troca na coleção original.
        diretorios[0] = areaDeOutra;
        argumentos[0] = "--outro";
        canais[0] = new CanalDeFerramentaDoSandbox("dante_brain", servidor with { Diretorios = [outroPermitido, Areas] });

        Assert.Equal([permitido], fixado.Diretorios);
        Assert.Equal(["--mcp"], fixado.Argumentos);
        var montagem = MontagemDoServidorDeFerramenta.Argumentos(fixado);
        Assert.Contains(permitido, montagem);
        foreach (var caminho in maliciosos.Append(outroPermitido))
            Assert.DoesNotContain(montagem, argumento => argumento.StartsWith(caminho, StringComparison.Ordinal));
        Assert.DoesNotContain("--malicioso", montagem);
        Assert.DoesNotContain("--outro", montagem);
        Assert.True(!Directory.Exists(raizDoEstado) || !Directory.EnumerateFileSystemEntries(raizDoEstado).Any(e =>
            !Path.GetFileName(e).StartsWith('.')));
    }

    // A cópia fixada do pedido é profunda e imutável: nenhuma coleção do chamador (raízes, canais, argumentos, ambiente,
    // diretórios, ocultos, sockets, argumentos e ambiente do agente) é compartilhada, e nenhuma aceita escrita.
    [Fact]
    public void OPedidoFixadoNaoCompartilhaNemAceitaEscritaEmNenhumaColecao()
    {
        var raizes = new List<string> { "/a" };
        var argumentosDoServidor = new List<string> { "x" };
        var ambienteDoServidor = new Dictionary<string, string> { ["T"] = "1" };
        var diretorios = new List<string> { "/d" };
        var ocultos = new List<string> { "/d/o" };
        var sockets = new List<SocketDaSessao> { new("/s", "/tmp/s") };
        var servidor = new ServidorDeFerramentaDoSandbox("/usr/bin/cat", argumentosDoServidor)
        {
            Ambiente = ambienteDoServidor, Diretorios = diretorios, Ocultos = ocultos, Sockets = sockets
        };
        var canais = new List<CanalDeFerramentaDoSandbox> { new("c", servidor) };
        var argumentos = new List<string> { "-p" };
        var ambiente = new Dictionary<string, string> { ["A"] = "1" };
        var original = new AgentProcessRequest(AgentKind.Claude, "/w", argumentos, EnvironmentVariables: ambiente,
            Sandbox: new PedidoDeSandboxDeSo(ModoDoSandbox.LeituraIsolada, raizes) { Ferramentas = canais });

        var fixado = SandboxDeSo.Fixado(original);
        raizes[0] = "/z"; argumentosDoServidor[0] = "z"; ambienteDoServidor["T"] = "z"; diretorios[0] = "/z"; ocultos[0] = "/z";
        sockets[0] = new("/z", "/tmp/z"); canais[0] = new("z", servidor with { Diretorios = ["/z"] }); argumentos[0] = "z";
        ambiente["A"] = "z";

        var pedido = fixado.Sandbox!;
        var canal = Assert.Single(pedido.Ferramentas);
        Assert.Equal(["/a"], pedido.RaizesAdicionais!);
        Assert.Equal("c", canal.Nome);
        Assert.Equal(["x"], canal.Servidor.Argumentos);
        Assert.Equal("1", canal.Servidor.Ambiente["T"]);
        Assert.Equal(["/d"], canal.Servidor.Diretorios);
        Assert.Equal(["/d/o"], canal.Servidor.Ocultos);
        Assert.Equal(new SocketDaSessao("/s", "/tmp/s"), Assert.Single(canal.Servidor.Sockets));
        Assert.Equal(["-p"], fixado.Arguments);
        Assert.Equal("1", fixado.EnvironmentVariables!["A"]);
        foreach (var lista in new object[]
                 {
                     pedido.RaizesAdicionais!, pedido.Ferramentas, canal.Servidor.Argumentos, canal.Servidor.Diretorios,
                     canal.Servidor.Ocultos, canal.Servidor.Sockets, fixado.Arguments
                 })
            Assert.True(((System.Collections.IList)lista).IsReadOnly);
        foreach (var dicionario in new[] { canal.Servidor.Ambiente, fixado.EnvironmentVariables! })
            Assert.Throws<NotSupportedException>(() => ((IDictionary<string, string>)dicionario)["N"] = "v");
        // Sem sandbox ou sem coleções, nada é inventado.
        Assert.Null(SandboxDeSo.Fixado(original with { Sandbox = null, EnvironmentVariables = null }).Sandbox);
        Assert.Null(SandboxDeSo.Fixado(original with { Sandbox = new PedidoDeSandboxDeSo(ModoDoSandbox.Escrita) }).Sandbox!.RaizesAdicionais);
    }

    [Fact]
    public async Task DepoisDaQuedaDoWorkerAAreaConfirmadaPeloDonoNaoRecebeOutroEscritorAteAParadaSerComprovada()
    {
        var areas = Store();
        var (idA, idX) = (Guid.NewGuid(), Guid.NewGuid());
        var a = areas.Preparar(idA, []);
        var x = areas.Preparar(idX, []);
        var raizDoEstado = Path.Combine(raiz, "e");
        // Queda do Worker no meio da escrita em A: o estado ficou em-uso, as travas (área e sessão) fecharam com o processo, e
        // o scope dante-agent-<id>.scope pode seguir vivo montando A.
        File.WriteAllText(Path.Combine(Areas, idA.ToString("N"), "estado"), "em-uso\n");
        var orfao = EstadoOrfao(raizDoEstado, a.Caminho, []);
        Assert.Equal(EstadoDaAreaDeTrabalho.Interrompida, areas.Preparar(idA, []).Estado);
        Assert.True(areas.ConfirmarContinuacao(idA));

        var carregados = new HashSet<string>(StringComparer.Ordinal) { Unidade(orfao) };
        var listagemFalha = false;
        var paradaFalha = true;
        var paradaSemEfeito = false;
        var sandbox = new SandboxDeSo(new OpcoesSandboxDeSo
        {
            RaizDoEstado = raizDoEstado, Bubblewrap = "/usr/bin/env", Python = "/usr/bin/env", HomeDoHost = Path.Combine(raiz, "home"),
            AreasDeTrabalho = new OpcoesDasAreasDeTrabalho { Raiz = Areas },
            Provedores = new Dictionary<AgentKind, PerfilDeSandboxDoProvedor> { [AgentKind.Claude] = OpcoesSandboxDeSo.PerfilDoClaude(Path.Combine(raiz, "u")) }
        }, new ResolvedorFixo("/usr/bin/true"), null, null,
            _ => listagemFalha ? throw new IOException("sem systemd") : Task.FromResult<IReadOnlyCollection<string>>(carregados.ToArray()),
            (unidade, _) =>
            {
                if (paradaFalha) throw new InvalidOperationException("systemctl falhou");
                if (!paradaSemEfeito) carregados.Remove(unidade);
                return Task.CompletedTask;
            });
        async Task<string> Lancar(OcupacaoDaAreaDeTrabalho ocupacao) => (await Assert.ThrowsAsync<AgentProcessStartException>(() =>
            sandbox.IniciarAsync(new AgentProcessRequest(AgentKind.Claude, raiz, [], IsGeneral: true,
                Sandbox: new PedidoDeSandboxDeSo(ModoDoSandbox.EscritaIsolada) { AreaDeTrabalho = new AreaDeTrabalhoDoSandbox(ocupacao) }),
                new ProcessStartInfo(), CancellationToken.None))).Message;
        string[] Estados() => Directory.EnumerateFileSystemEntries(raizDoEstado).Select(Path.GetFileName).Order().ToArray()!;
        var soOrfao = new[] { orfao, orfao + ".trava" }.Order().ToArray();
        const string Recusa = "não comprovadamente parada";

        // A dona confirmou e a área foi reocupada, mas a parada falha, a listagem não responde ou o scope segue carregado:
        // nenhum outro escritor é lançado, e nada novo nasce no estado do sandbox.
        using (var reocupada = areas.Ocupar(areas.Preparar(idA, [])))
        {
            Assert.Contains(Recusa, await Lancar(reocupada));
            Assert.Equal(soOrfao, Estados());
            (listagemFalha, paradaFalha) = (true, false);
            Assert.Contains(Recusa, await Lancar(reocupada));
            Assert.Equal(soOrfao, Estados());
            (listagemFalha, paradaSemEfeito) = (false, true);
            Assert.Contains(Recusa, await Lancar(reocupada));
            Assert.Equal(soOrfao, Estados());
            await reocupada.LiberarAsync(concluida: false);
        }

        // O scope órfão também bloqueia quem montaria A como entrada (leria a área ainda em produção), e um órfão que lia X
        // como entrada bloqueia a escrita em X; um registro ausente é conflito. Um órfão que só lê X não impede outra leitura.
        async Task<string> OcuparELancar(AreaDeTrabalhoDaExecucaoDto area)
        {
            var ocupacao = areas.Ocupar(area);
            try { return await Lancar(ocupacao); }
            finally { await ocupacao.LiberarAsync(concluida: true); }
        }
        paradaFalha = true;
        Assert.True(areas.ConfirmarContinuacao(idA));
        var leitorDeX = EstadoOrfao(raizDoEstado, Path.Combine(Areas, Guid.NewGuid().ToString("N"), "area"), [x.Caminho]);
        carregados.Add(Unidade(leitorDeX));
        Assert.Contains(Recusa, await OcuparELancar(areas.Preparar(idX, [])));
        Assert.Contains("credencial", (await OcuparELancar(areas.Preparar(Guid.NewGuid(), [idX]))).ToLowerInvariant());
        Assert.Contains(Recusa, await OcuparELancar(areas.Preparar(Guid.NewGuid(), [idA])));
        var semRegistro = EstadoDoSandbox.Criar(raizDoEstado, 1000, 1000);
        semRegistro.Dispose();
        carregados.Add(Unidade(semRegistro.Id));
        Assert.Contains(Recusa, await OcuparELancar(areas.Preparar(Guid.NewGuid(), [])));

        // Comprovada a parada (scopes fora da listagem nova, estados removidos), a escrita em A segue: a recusa seguinte já é
        // a da credencial ausente, depois da conferência dos órfãos, e nenhum estado fica para trás.
        (paradaFalha, paradaSemEfeito) = (false, false);
        Assert.Contains("credencial", (await OcuparELancar(areas.Preparar(idA, []))).ToLowerInvariant());
        Assert.False(Directory.EnumerateFileSystemEntries(raizDoEstado).Any());
    }

    // Uma passada de órfãos concorrente segura a trava do estado órfão enquanto confere o scope (ainda carregado, parada que
    // falhou). A conferência da escrita não pode tomar essa trava ocupada por uma sessão viva: espera a varredura e recusa;
    // sem a trava da varredura dentro da espera, também recusa. Nenhum escritor é lançado e nada novo nasce no estado.
    [Fact]
    public async Task LimpezaConcorrenteQueSeguraATravaDoOrfaoNaoEscondeOConflitoNaAreaConfirmadaPeloDono()
    {
        var areas = Store();
        var idA = Guid.NewGuid();
        var a = areas.Preparar(idA, []);
        var raizDoEstado = Path.Combine(raiz, "e");
        File.WriteAllText(Path.Combine(Areas, idA.ToString("N"), "estado"), "em-uso\n");
        var orfao = EstadoOrfao(raizDoEstado, a.Caminho, []);
        Assert.True(areas.ConfirmarContinuacao(idA));
        var carregados = new[] { Unidade(orfao) };
        SandboxDeSo Sandbox(TimeSpan? espera) => new(new OpcoesSandboxDeSo
        {
            RaizDoEstado = raizDoEstado, Bubblewrap = "/usr/bin/env", Python = "/usr/bin/env", HomeDoHost = Path.Combine(raiz, "home"),
            AreasDeTrabalho = new OpcoesDasAreasDeTrabalho { Raiz = Areas },
            Provedores = new Dictionary<AgentKind, PerfilDeSandboxDoProvedor> { [AgentKind.Claude] = OpcoesSandboxDeSo.PerfilDoClaude(Path.Combine(raiz, "u")) }
        }, new ResolvedorFixo("/usr/bin/true"), null, null,
            _ => Task.FromResult<IReadOnlyCollection<string>>(carregados),
            (_, _) => throw new InvalidOperationException("systemctl falhou")) { EsperaDaVarredura = espera };
        async Task<string> Lancar(SandboxDeSo sandbox, OcupacaoDaAreaDeTrabalho ocupacao) =>
            (await Assert.ThrowsAsync<AgentProcessStartException>(() => sandbox.IniciarAsync(
                new AgentProcessRequest(AgentKind.Claude, raiz, [], IsGeneral: true,
                    Sandbox: new PedidoDeSandboxDeSo(ModoDoSandbox.EscritaIsolada) { AreaDeTrabalho = new AreaDeTrabalhoDoSandbox(ocupacao) }),
                new ProcessStartInfo(), CancellationToken.None))).Message;
        string[] Estados() => Directory.EnumerateFileSystemEntries(raizDoEstado).Select(Path.GetFileName).Order().ToArray()!;
        var soOrfao = new[] { orfao, orfao + ".trava" }.Order().ToArray();

        // A limpeza concorrente entra, toma a trava do órfão e fica no meio da conferência do scope.
        Task<(IReadOnlyList<string> Removidos, IReadOnlyList<string> Mantidos)> Limpeza(ManualResetEventSlim entrou,
            ManualResetEventSlim solta) => Task.Factory.StartNew(() => EstadoDoSandbox.LimparOrfaos(raizDoEstado, unidade =>
        {
            entrou.Set();
            solta.Wait(TimeSpan.FromSeconds(30));
            return carregados.Contains(unidade);
        }), TaskCreationOptions.LongRunning);

        using (var ocupada = areas.Ocupar(areas.Preparar(idA, [])))
        {
            // Solta no meio do lançamento: a conferência esperou a varredura e viu o órfão sem dono.
            using (ManualResetEventSlim entrou = new(), solta = new())
            {
                var limpeza = Limpeza(entrou, solta);
                Assert.True(entrou.Wait(TimeSpan.FromSeconds(10)));
                Assert.Throws<IOException>(() => new FileStream(Path.Combine(raizDoEstado, orfao + ".trava"), FileMode.Open,
                    FileAccess.ReadWrite, FileShare.None).Dispose());
                // A espera pela varredura bloqueia quem lança: em outra thread, para o teste soltar a limpeza.
                var lancamento = Task.Run(() => Lancar(Sandbox(null), ocupada));
                await Task.Delay(300);
                Assert.False(lancamento.IsCompleted);
                solta.Set();
                Assert.Contains("não comprovadamente parada", await lancamento.WaitAsync(TimeSpan.FromSeconds(30)));
                Assert.Equal([orfao], (await limpeza).Mantidos);
            }
            Assert.Equal(soOrfao, Estados());

            // A limpeza não solta dentro da espera: a conferência não prova nada e recusa.
            using (ManualResetEventSlim entrou = new(), solta = new())
            {
                var limpeza = Limpeza(entrou, solta);
                Assert.True(entrou.Wait(TimeSpan.FromSeconds(10)));
                Assert.Contains("ilegíveis", await Lancar(Sandbox(TimeSpan.FromMilliseconds(200)), ocupada));
                solta.Set();
                await limpeza;
            }
            Assert.Equal(soOrfao, Estados());
            await ocupada.LiberarAsync(concluida: false);
        }
    }

    // Outro Worker lança uma sessão em A depois da listagem dos scopes e cai antes da limpeza: a trava dela fica livre e o
    // scope vivo não está na lista antiga. A passada não pode apagar esse estado com base na lista antiga; ele fica para uma
    // listagem nova, e até lá (ou enquanto a parada falha) nenhum escritor entra em A, mesmo com a confirmação do dono.
    [Fact]
    public async Task SessaoQueNasceECaiEntreAListagemEALimpezaNaoTemOEstadoApagadoNemLiberaOutroEscritor()
    {
        var areas = Store();
        var idA = Guid.NewGuid();
        var a = areas.Preparar(idA, []);
        var raizDoEstado = Path.Combine(raiz, "e");
        File.WriteAllText(Path.Combine(Areas, idA.ToString("N"), "estado"), "em-uso\n");
        Assert.True(areas.ConfirmarContinuacao(idA));
        var carregados = new HashSet<string>(StringComparer.Ordinal);
        string? nascida = null;
        var paradaFalha = true;
        var sandbox = new SandboxDeSo(new OpcoesSandboxDeSo
        {
            RaizDoEstado = raizDoEstado, Bubblewrap = "/usr/bin/env", Python = "/usr/bin/env", HomeDoHost = Path.Combine(raiz, "home"),
            AreasDeTrabalho = new OpcoesDasAreasDeTrabalho { Raiz = Areas },
            Provedores = new Dictionary<AgentKind, PerfilDeSandboxDoProvedor> { [AgentKind.Claude] = OpcoesSandboxDeSo.PerfilDoClaude(Path.Combine(raiz, "u")) }
        }, new ResolvedorFixo("/usr/bin/true"), null, null, _ =>
        {
            IReadOnlyCollection<string> lista = carregados.ToArray();
            if (nascida is null)
            {
                // Logo depois da listagem: a sessão nasce, o scope sobe montando A e o Worker dela cai.
                nascida = EstadoOrfao(raizDoEstado, a.Caminho, []);
                carregados.Add(Unidade(nascida));
            }
            return Task.FromResult(lista);
        }, (unidade, _) =>
        {
            if (paradaFalha) throw new InvalidOperationException("systemctl falhou");
            carregados.Remove(unidade);
            return Task.CompletedTask;
        });
        string[] Estados() => Directory.EnumerateFileSystemEntries(raizDoEstado).Select(Path.GetFileName).Order().ToArray()!;

        var relatorio = await sandbox.RecuperarAsync();
        Assert.NotNull(nascida);
        Assert.Empty(relatorio.EstadosRemovidos);
        Assert.Empty(relatorio.ScopesParados);
        Assert.Equal(new[] { nascida, nascida + ".trava" }.Order().ToArray(), Estados());

        async Task<string> Lancar(OcupacaoDaAreaDeTrabalho ocupacao) => (await Assert.ThrowsAsync<AgentProcessStartException>(() =>
            sandbox.IniciarAsync(new AgentProcessRequest(AgentKind.Claude, raiz, [], IsGeneral: true,
                Sandbox: new PedidoDeSandboxDeSo(ModoDoSandbox.EscritaIsolada) { AreaDeTrabalho = new AreaDeTrabalhoDoSandbox(ocupacao) }),
                new ProcessStartInfo(), CancellationToken.None))).Message;
        var reocupada = areas.Ocupar(areas.Preparar(idA, []));
        try
        {
            // A listagem nova já mostra o scope; a parada falha e a escrita em A segue recusada.
            Assert.Contains("não comprovadamente parada", await Lancar(reocupada));
            Assert.Equal(new[] { nascida, nascida + ".trava" }.Order().ToArray(), Estados());
            // Comprovada a parada, o estado sai e a recusa seguinte já é a da credencial ausente.
            paradaFalha = false;
            Assert.Contains("credencial", (await Lancar(reocupada)).ToLowerInvariant());
            Assert.DoesNotContain(Unidade(nascida!), carregados);
            Assert.False(Directory.EnumerateFileSystemEntries(raizDoEstado).Any());
        }
        finally
        {
            await reocupada.LiberarAsync(concluida: true);
        }
    }

    // A trava de uma sessão nasce com outro nome e só aparece já segura; a que ficou sem rename (queda no meio) sai na
    // limpeza quando ninguém a segura, e nunca conta como estado de sessão.
    [Fact]
    public void TravaDeSessaoSoApareceSeguraEATravaNovaAbandonadaSaiNaLimpeza()
    {
        var raizDoEstado = Path.Combine(raiz, "e");
        using (var viva = EstadoDoSandbox.Criar(raizDoEstado, 1000, 1000))
        {
            Assert.Throws<IOException>(() => new FileStream(Path.Combine(raizDoEstado, viva.Id + ".trava"), FileMode.Open,
                FileAccess.ReadWrite, FileShare.None).Dispose());
            Assert.Empty(EstadoDoSandbox.SemDono(raizDoEstado));
            Assert.DoesNotContain(Directory.EnumerateFiles(raizDoEstado), caminho => caminho.EndsWith(".trava-nova", StringComparison.Ordinal));
            viva.Remover();
        }
        var abandonada = Path.Combine(raizDoEstado, Guid.NewGuid().ToString("N") + ".trava-nova");
        var segura = Path.Combine(raizDoEstado, Guid.NewGuid().ToString("N") + ".trava-nova");
        File.WriteAllText(abandonada, "");
        using (new FileStream(segura, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None))
        {
            var (removidos, mantidos) = EstadoDoSandbox.LimparOrfaos(raizDoEstado, _ => false);
            Assert.Empty(removidos);
            Assert.Empty(mantidos);
            Assert.False(File.Exists(abandonada));
            Assert.True(File.Exists(segura));
        }
    }

    // Estado de uma sessão de um Worker que caiu: registro das montagens gravado, trava solta.
    private static string EstadoOrfao(string raizDoEstado, string area, IReadOnlyList<string> entradas)
    {
        var estado = EstadoDoSandbox.Criar(raizDoEstado, 1000, 1000);
        estado.RegistrarMontagens(area, entradas);
        estado.Dispose();
        return estado.Id;
    }

    private static string Unidade(string id) => "dante-agent-" + id + ".scope";

    // ---- driver e registro

    [Fact]
    public async Task DriverDoClaudePedeEscritaIsoladaSoComAutorizacaoEOcupacaoAtiva()
    {
        var area = new AreaDeTrabalhoDaExecucaoDto(Guid.NewGuid(), "/areas/a/area", EstadoDaAreaDeTrabalho.Pronta, ["/areas/b/area"]);
        var ocupacao = new OcupacaoDeTeste(area);
        var terminada = new OcupacaoDeTeste(area);
        await terminada.LiberarAsync(concluida: false);
        var lancador = new LancadorQueCaptura(suporta: true);
        await using (var semAutorizacao = new ClaudeSessionDriver(lancador))
            Assert.Equal(ConfinamentoDeEscrita.RecusaDoClaude, (await Assert.ThrowsAsync<AgentProtocolException>(() =>
                semAutorizacao.StartAsync(NaArea(ocupacao)))).Message);
        await using (var semSandbox = new ClaudeSessionDriver(new LancadorQueCaptura(suporta: false),
                         confinamento: SandboxDeSoTests.ClaudeAutorizado))
            await Assert.ThrowsAsync<AgentProtocolException>(() => semSandbox.StartAsync(NaArea(ocupacao)));
        foreach (var opcoes in new[]
                 {
                     NaArea(ocupacao) with { Profile = AgentPermissionProfile.Plan },
                     NaArea(ocupacao) with { IsGeneral = false },
                     NaArea(ocupacao) with { AdditionalDirectories = ["/w/vinculado"] },
                     NaArea(ocupacao) with { EscritaConfinada = true },
                     NaArea(ocupacao) with { LeituraIsolada = true },
                     NaArea(ocupacao) with { ToolServers = [new AgentToolServer("x", "/bin/x", [], new Dictionary<string, string>(), [])] },
                     // A ocupação que terminou não abre sessão, mesmo com o DTO da área ainda pronta.
                     NaArea(terminada)
                 })
        {
            await using var driver = new ClaudeSessionDriver(lancador, confinamento: SandboxDeSoTests.ClaudeAutorizado);
            await Assert.ThrowsAsync<AgentProtocolException>(() => driver.StartAsync(opcoes));
        }
        Assert.Empty(lancador.Pedidos);

        await using (var driver = new ClaudeSessionDriver(lancador, confinamento: SandboxDeSoTests.ClaudeAutorizado))
            await Assert.ThrowsAsync<AgentProcessStartException>(() => driver.StartAsync(NaArea(ocupacao)));
        var pedido = Assert.Single(lancador.Pedidos);
        Assert.Equal(ModoDoSandbox.EscritaIsolada, pedido.Sandbox!.Modo);
        Assert.Same(ocupacao, pedido.Sandbox.AreaDeTrabalho!.Ocupacao);
        Assert.Empty(pedido.Sandbox.RaizesAdicionais ?? []);
        Assert.Empty(pedido.Sandbox.Ferramentas);
        Assert.Contains("bypassPermissions", pedido.Arguments);
        Assert.Contains("--strict-mcp-config", pedido.Arguments);
        Assert.DoesNotContain("--mcp-config", pedido.Arguments);
        Assert.DoesNotContain("--add-dir", pedido.Arguments);
        // O agente sabe onde escreve e onde lê, só por caminhos do sandbox, nunca do host.
        var prompt = pedido.Arguments[pedido.Arguments.ToList().IndexOf("--append-system-prompt") + 1];
        Assert.Contains("/trabalho", prompt);
        Assert.Contains("/entradas/1", prompt);
        Assert.DoesNotContain("/areas/", prompt);
    }

    // O executável montado é o caminho efetivo, com os links de todos os componentes seguidos, e nunca fica na raiz das
    // áreas: com <srv>/bin apontando para a área de outra execução, <srv>/bin/claude é um arquivo regular que passaria na
    // comparação textual e o bwrap montaria um arquivo dessa área como a CLI da sessão. O mesmo para o link final que leva
    // à área e para o caminho que já está nela. O link legítimo da CLI (~/.local/bin/claude para a versão instalada, mesmo
    // com um diretório ancestral que é link fora da raiz das áreas) segue adiante e para só na credencial ausente.
    [Fact]
    public async Task ExecutavelQueLevaARaizDasAreasPorLinkEmQualquerComponenteRecusaAntesDoLancamento()
    {
        var areas = Store();
        var areaDeOutra = areas.Preparar(Guid.NewGuid(), []).Caminho;
        File.WriteAllText(Path.Combine(areaDeOutra, "claude"), "#!/bin/sh\n");
        var srv = Directory.CreateDirectory(Path.Combine(raiz, "srv")).FullName;
        Directory.CreateSymbolicLink(Path.Combine(srv, "bin"), areaDeOutra);
        Directory.CreateSymbolicLink(Path.Combine(srv, "todas"), Areas);
        File.CreateSymbolicLink(Path.Combine(srv, "claude"), Path.Combine(areaDeOutra, "claude"));
        // CLI legítima: link final para a versão instalada, atrás de um diretório ancestral que também é link.
        var versoes = Directory.CreateDirectory(Path.Combine(raiz, "cli", "versions")).FullName;
        File.WriteAllText(Path.Combine(versoes, "1.0"), "#!/bin/sh\n");
        var local = Directory.CreateDirectory(Path.Combine(raiz, "cli", "local", "bin")).FullName;
        File.CreateSymbolicLink(Path.Combine(local, "claude"), Path.Combine(versoes, "1.0"));
        Directory.CreateSymbolicLink(Path.Combine(raiz, "atalho"), Path.Combine(raiz, "cli", "local"));
        var livre = Directory.CreateDirectory(Path.Combine(raiz, "livre")).FullName;
        var raizDoEstado = Path.Combine(raiz, "e");
        async Task<string> Iniciar(string executavel) => (await Assert.ThrowsAnyAsync<Exception>(() => new SandboxDeSo(new OpcoesSandboxDeSo
        {
            RaizDoEstado = raizDoEstado, Bubblewrap = "/usr/bin/env", Python = "/usr/bin/env", HomeDoHost = Path.Combine(raiz, "home"),
            AreasDeTrabalho = new OpcoesDasAreasDeTrabalho { Raiz = Areas },
            Provedores = new Dictionary<AgentKind, PerfilDeSandboxDoProvedor> { [AgentKind.Claude] = OpcoesSandboxDeSo.PerfilDoClaude(Path.Combine(raiz, "u")) }
        }, new ResolvedorFixo(executavel), null, null, _ => Task.FromResult<IReadOnlyCollection<string>>([])).IniciarAsync(
            new AgentProcessRequest(AgentKind.Claude, livre, [], IsGeneral: false, Sandbox: new PedidoDeSandboxDeSo(ModoDoSandbox.Escrita)),
            new ProcessStartInfo(), CancellationToken.None))).Message;
        bool SemEstado() => !Directory.Exists(raizDoEstado) || !Directory.EnumerateFileSystemEntries(raizDoEstado).Any();

        foreach (var executavel in new[]
                 {
                     Path.Combine(srv, "bin", "claude"),
                     Path.Combine(srv, "todas", Path.GetFileName(Path.GetDirectoryName(areaDeOutra)!), "area", "claude"),
                     Path.Combine(srv, "claude"),
                     Path.Combine(areaDeOutra, "claude")
                 })
        {
            Assert.True(File.Exists(executavel));
            Assert.Contains("raiz das áreas de trabalho", await Iniciar(executavel));
            Assert.True(SemEstado());
        }
        Assert.Contains("credencial", (await Iniciar(Path.Combine(raiz, "atalho", "bin", "claude"))).ToLowerInvariant());
        Assert.Contains("credencial", (await Iniciar(Path.Combine(local, "claude"))).ToLowerInvariant());
        Assert.True(SemEstado());
    }

    [Fact]
    public async Task SessaoNaAreaComPerfilDoClaudeSemCredencialRecusaAntesDeLancarACli()
    {
        var area = new AreaDeTrabalhoDaExecucaoDto(Guid.NewGuid(), "/areas/a/area", EstadoDaAreaDeTrabalho.Pronta, []);
        var ocupacao = new OcupacaoDeTeste(area);
        SandboxDeSo Sandbox(PerfilDeSandboxDoProvedor perfil, bool comAreas = true) => new(new OpcoesSandboxDeSo
        {
            RaizDoEstado = Path.Combine(raiz, "e"), Bubblewrap = "/usr/bin/env", Python = "/usr/bin/env",
            HomeDoHost = Path.Combine(raiz, "home"), AreasDeTrabalho = comAreas ? new OpcoesDasAreasDeTrabalho { Raiz = Areas } : null,
            Provedores = new Dictionary<AgentKind, PerfilDeSandboxDoProvedor> { [AgentKind.Claude] = perfil }
        }, new ResolvedorFixo("/usr/bin/true"), null, null, _ => Task.FromResult<IReadOnlyCollection<string>>([]));
        var comCredencial = OpcoesSandboxDeSo.PerfilDoClaude("/home/u");
        var semCredencial = comCredencial with { Credencial = TipoDeCredencialDoProvedor.Nenhuma, OrigemDaCredencial = null };

        // O perfil sem credencial, ou sem áreas configuradas, não atende a sessão de escrita; o com credencial atende.
        Assert.True(Sandbox(comCredencial).SuportaEscritaIsolada(AgentKind.Claude));
        Assert.False(Sandbox(semCredencial).SuportaEscritaIsolada(AgentKind.Claude));
        Assert.False(Sandbox(comCredencial, comAreas: false).SuportaEscritaIsolada(AgentKind.Claude));
        Assert.False(Sandbox(comCredencial).SuportaEscritaIsolada(AgentKind.Codex));

        // Pela rota de produção (lançador real, contenção estrita), o perfil configurado sem credencial recusa no driver,
        // antes do lançamento: a falha é do protocolo da sessão, não do lançador.
        var lancadorReal = new InteractiveAgentProcessLauncher(new ResolvedorFixo("/usr/bin/true"),
            new OpcoesContencaoAgentes { Modo = ModoContencaoAgentes.Estrito }, sandbox: Sandbox(semCredencial));
        Assert.True(lancadorReal.SuportaSandboxDeSo(AgentKind.Claude));
        Assert.False(lancadorReal.SuportaEscritaIsoladaNoSandbox(AgentKind.Claude));
        await using (var driver = new ClaudeSessionDriver(lancadorReal, confinamento: SandboxDeSoTests.ClaudeAutorizado))
            Assert.Contains("credencial", (await Assert.ThrowsAsync<AgentProtocolException>(() =>
                driver.StartAsync(NaArea(ocupacao)))).Message);
        Assert.True(new InteractiveAgentProcessLauncher(new ResolvedorFixo("/usr/bin/true"),
                new OpcoesContencaoAgentes { Modo = ModoContencaoAgentes.Estrito }, sandbox: Sandbox(comCredencial))
            .SuportaEscritaIsoladaNoSandbox(AgentKind.Claude));

        // O mesmo com um lançador que tem sandbox mas não atende a escrita isolada: nenhum pedido chega a ele.
        var semEscrita = new LancadorQueCaptura(suporta: true, escritaIsolada: false);
        await using (var driver = new ClaudeSessionDriver(semEscrita, confinamento: SandboxDeSoTests.ClaudeAutorizado))
            await Assert.ThrowsAsync<AgentProtocolException>(() => driver.StartAsync(NaArea(ocupacao)));
        Assert.Empty(semEscrita.Pedidos);
        Assert.Equal(0, ocupacao.Gravacoes);
    }

    [Fact]
    public async Task CodexRecusaAEscritaNaArea()
    {
        var lancador = new LancadorQueCaptura(suporta: true);
        await using var driver = new CodexSessionDriver(lancador);
        Assert.Contains("Codex", (await Assert.ThrowsAsync<AgentProtocolException>(() => driver.StartAsync(NaArea(new OcupacaoDeTeste(
            new AreaDeTrabalhoDaExecucaoDto(Guid.NewGuid(), "/areas/a/area", EstadoDaAreaDeTrabalho.Pronta, [])))))).Message);
        Assert.Empty(lancador.Pedidos);
    }

    [Fact]
    public async Task RegistroAbreASessaoSoNaOcupacaoAtivaEEncerraQuandoElaTermina()
    {
        var area = new AreaDeTrabalhoDaExecucaoDto(Guid.NewGuid(), "/areas/a/area", EstadoDaAreaDeTrabalho.Pronta, []);
        var ocupacao = new OcupacaoDeTeste(area);
        var terminada = new OcupacaoDeTeste(area);
        await terminada.LiberarAsync(concluida: false);
        var agente = new AgenteDaSessao("escritor", AgentesDominioTests.Versao(new ConfiguracaoDoAgente(AgentKind.Claude,
            AgentPermissionProfile.Auto, AgentPermissionProfile.Auto, true, repositorios: ["*"]))) { AreaDeTrabalho = ocupacao };
        var geral = JobExecutionContext.General(raiz);
        SessionStartRequest Pedido(JobExecutionContext contexto, AgenteDaSessao registrado, bool etapa = true,
            AgentPermissionProfile perfil = AgentPermissionProfile.Auto) => new(42, AgentKind.Claude, contexto, Profile: perfil,
            ModelSelection: AgentModelSelection.CliDefault, RegisteredAgent: registrado, Observer: etapa ? new SemEventos() : null);

        var semAutorizacao = new FakeSessionDriverFactory();
        await using (var registro = new SessionRegistry(semAutorizacao, NullLogger<SessionRegistry>.Instance, new RecordingSessionSink()))
            Assert.Equal(ConfinamentoDeEscrita.RecusaDoClaude, (await registro.StartAsync(Pedido(geral, agente))).Error);
        Assert.Empty(semAutorizacao.Created);

        var drivers = new FakeSessionDriverFactory();
        await using var autorizado = new SessionRegistry(drivers, NullLogger<SessionRegistry>.Instance, new RecordingSessionSink(),
            toolServers: new BrainOferecido(), confinamento: SandboxDeSoTests.ClaudeAutorizado);
        foreach (var recusado in new[]
                 {
                     Pedido(geral, agente, etapa: false),
                     Pedido(geral, agente, perfil: AgentPermissionProfile.Plan),
                     Pedido(JobExecutionContext.Repository("@dante", AppContext.BaseDirectory), agente),
                     Pedido(geral, agente with { LeituraIsolada = true }),
                     Pedido(geral, agente with { EscritaConfinada = true }),
                     // Sem ocupação atual: um DTO pronto antigo não basta.
                     Pedido(geral, agente with { AreaDeTrabalho = terminada })
                 })
            Assert.False((await autorizado.StartAsync(recusado)).Accepted);
        Assert.Empty(drivers.Created);

        Assert.True((await autorizado.StartAsync(Pedido(geral, agente))).Accepted);
        var driver = Assert.Single(drivers.Created);
        var opcoes = driver.StartOptions!;
        Assert.Same(ocupacao, opcoes.AreaDeTrabalho);
        Assert.True(opcoes.IsGeneral);
        Assert.Empty(opcoes.ToolServers ?? []);
        Assert.False(opcoes.EscritaConfinada || opcoes.LeituraIsolada || opcoes.LeituraConfinada);
        // A sessão está vinculada à ocupação: terminá-la descarta o driver (o processo morre) antes de soltar a área.
        Assert.False(driver.Disposed);
        await ocupacao.LiberarAsync(concluida: true);
        Assert.True(driver.Disposed);
        Assert.Equal(1, ocupacao.Gravacoes);
    }

    // ---- apoio

    private static AgentSessionStartOptions NaArea(OcupacaoDaAreaDeTrabalho ocupacao) =>
        new("/areas/a/area", IsGeneral: true, Profile: AgentPermissionProfile.Auto, AreaDeTrabalho: ocupacao);

    private static void Liberar(OcupacaoDaAreaDeTrabalho ocupacao, bool concluida) =>
        ocupacao.LiberarAsync(concluida).GetAwaiter().GetResult();

    private static string[] Trinca(IReadOnlyList<string> argumentos, string destino)
    {
        var indice = argumentos.ToList().IndexOf(destino);
        return [argumentos[indice - 2], argumentos[indice - 1], argumentos[indice]];
    }

    private static IConfiguration Configuracao(params (string Chave, string Valor)[] valores) => new ConfigurationBuilder()
        .AddInMemoryCollection(valores.Select(v => KeyValuePair.Create("SandboxDeSo:" + v.Chave, (string?)v.Valor)))
        .Build().GetSection("SandboxDeSo");

    // O Brain oferecido a toda sessão: quem filtra é o SessionRegistry, e a sessão na área não recebe nenhum servidor.
    private sealed class BrainOferecido : IAgentToolServers
    {
        public Task<IReadOnlyList<AgentToolServer>> ForAsync(long ownerUserId, AgentKind agent, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<AgentToolServer>>(
                [new AgentToolServer(ServidorMcpDoBrain.Nome, "/usr/bin/dotnet", [], new Dictionary<string, string>(), [])]);
        public void EndSession(string sessionId) { }
    }

    private sealed class SemEventos : IAgentSessionEventSink
    {
        public Task PublishAsync(AgentSessionSnapshot session, AgentEvent agentEvent, CancellationToken cancellationToken) =>
            Task.CompletedTask;
    }

    private static Execucao Concluida(string canal, long dono, long numero)
    {
        var execucao = new Execucao(numero, TipoDeExecucao.Tarefa, canal, dono, "{}", "x", DateTimeOffset.UtcNow, Guid.NewGuid());
        execucao.Iniciar(DateTimeOffset.UtcNow);
        execucao.Concluir(DateTimeOffset.UtcNow);
        return execucao;
    }

    // Ocupação sem disco, para o driver e o registro: grava só o desfecho e mede o que o teste mandar.
    internal sealed class OcupacaoDeTeste(AreaDeTrabalhoDaExecucaoDto area, Func<string?>? medir = null)
        : OcupacaoDaAreaDeTrabalho(area)
    {
        public List<bool> Desfechos { get; } = [];
        public int Gravacoes => Desfechos.Count;
        public int Soltas { get; private set; }
        public override string? LimiteExcedido() => medir?.Invoke();
        protected override void Gravar(bool concluida) => Desfechos.Add(concluida);
        protected override void Soltar() => Soltas++;
    }

    // Arquivos e diretórios com o nome em bytes, como o kernel os vê, sem passar por string.
    private static class NomesCrus
    {
        public static bool Criar(byte[] caminho, long tamanho)
        {
            var fd = open([.. caminho, 0], 0x41 | 0x80000, 0x180); // O_WRONLY | O_CREAT | O_CLOEXEC, 0600
            if (fd < 0) return false;
            var ok = ftruncate(fd, tamanho) == 0;
            close(fd);
            return ok;
        }

        // Arquivo novo com espaço reservado e tamanho lógico zero (fallocate FALLOC_FL_KEEP_SIZE).
        public static bool PreAlocar(string caminho, long tamanho)
        {
            var fd = open([.. System.Text.Encoding.UTF8.GetBytes(caminho), 0], 0x41 | 0x80000, 0x180);
            if (fd < 0) return false;
            var ok = fallocate(fd, 1, 0, tamanho) == 0;
            close(fd);
            return ok;
        }

        public static bool CriarDiretorio(byte[] caminho) => mkdir([.. caminho, 0], 0x1c0) == 0;

        public static void Remover(byte[] caminho)
        {
            if (unlink([.. caminho, 0]) != 0) rmdir([.. caminho, 0]);
        }

        [System.Runtime.InteropServices.DllImport("libc", SetLastError = true)]
        private static extern int open(byte[] caminho, int flags, int modo);
        [System.Runtime.InteropServices.DllImport("libc", SetLastError = true)]
        private static extern int ftruncate(int fd, long tamanho);
        [System.Runtime.InteropServices.DllImport("libc", SetLastError = true)]
        private static extern int fallocate(int fd, int modo, long inicio, long tamanho);
        [System.Runtime.InteropServices.DllImport("libc", SetLastError = true)]
        private static extern int close(int fd);
        [System.Runtime.InteropServices.DllImport("libc", SetLastError = true)]
        private static extern int mkdir(byte[] caminho, int modo);
        [System.Runtime.InteropServices.DllImport("libc", SetLastError = true)]
        private static extern int unlink(byte[] caminho);
        [System.Runtime.InteropServices.DllImport("libc", SetLastError = true)]
        private static extern int rmdir(byte[] caminho);
    }

    // Áreas cuja medição lança depois de algumas voltas.
    private sealed class AreasQueFalhamAoMedir(AreaDeTrabalhoDaExecucaoDto area, int depoisDe) : IAreasDeTrabalho
    {
        private int medicoes;
        public OcupacaoDeTeste? Ocupacao { get; private set; }
        public AreaDeTrabalhoDaExecucaoDto Preparar(Guid idExecucao, IReadOnlyList<Guid> entradas) => area;
        public OcupacaoDaAreaDeTrabalho Ocupar(AreaDeTrabalhoDaExecucaoDto pedida) => Ocupacao = new OcupacaoDeTeste(pedida, () =>
            Interlocked.Increment(ref medicoes) > depoisDe ? throw new IOException("statx falhou") : null);
        public bool ConfirmarContinuacao(Guid idExecucao) => false;
    }

    // Execuções e etapas do ledger em memória, só leitura por id.
    // AoConsultar roda a cada consulta de execução por id, antes da resposta: simula quem altera o pedido no meio dela.
    internal sealed class Ledger(IEnumerable<Execucao> execucoes, IEnumerable<EtapaDaExecucao> etapas)
        : IExecucaoRepository, IEtapaDaExecucaoRepository
    {
        private readonly Dictionary<Guid, Execucao> porId = execucoes.ToDictionary(e => e.Id);
        private readonly Dictionary<Guid, EtapaDaExecucao> etapasPorId = etapas.ToDictionary(e => e.Id);

        public Action<Guid>? AoConsultar { get; set; }

        public async Task<Execucao?> ObterPorIdAsync(Guid id, CancellationToken cancellationToken = default)
        {
            await Task.Yield();
            AoConsultar?.Invoke(id);
            return porId.GetValueOrDefault(id);
        }
        Task<EtapaDaExecucao?> Dante.Application.Comum.IRepository<EtapaDaExecucao>.ObterPorIdAsync(Guid id,
            CancellationToken cancellationToken) => Task.FromResult(etapasPorId.GetValueOrDefault(id));
        public Task<Execucao?> ConsultarPorNumeroAsync(long numero, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<long> ReservarNumeroAsync(long acimaDe = 0, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<Execucao?> ObterPorNumeroAsync(long numero, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<Execucao?> ObterParaAtualizarAsync(Guid id, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<Execucao?> TravarComAncestraisAsync(Guid id, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<Execucao>> ListarDoProprietarioAsync(IReadOnlyCollection<IdentidadeDeCanal> identidades,
            int limiteDeEncerradas, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<Execucao>> ListarDaDemandaAsync(Guid idDemanda, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public Task AdicionarAsync(Execucao entidade, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public void Atualizar(Execucao entidade) => throw new NotSupportedException();
        public void Remover(Execucao entidade) => throw new NotSupportedException();
        public Task<IReadOnlyList<EtapaDaExecucao>> ListarDaExecucaoAsync(Guid idExecucao, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public Task<IReadOnlyList<EtapaDaExecucao>> ListarDoPlanoAsync(Guid idPlano, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public Task<IReadOnlyList<EtapaDaExecucao>> ConsultarDasExecucoesAsync(IReadOnlyCollection<Guid> idsExecucao,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task AdicionarAsync(EtapaDaExecucao entidade, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public void Atualizar(EtapaDaExecucao entidade) => throw new NotSupportedException();
        public void Remover(EtapaDaExecucao entidade) => throw new NotSupportedException();
    }

    private sealed class ExecucoesFixas(Execucao execucao) : IExecucaoRepository
    {
        public Task<Execucao?> ConsultarPorNumeroAsync(long numero, CancellationToken cancellationToken = default) =>
            Task.FromResult(numero == execucao.Numero ? execucao : null);

        public Task<Execucao?> ObterPorIdAsync(Guid id, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<long> ReservarNumeroAsync(long acimaDe = 0, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<Execucao?> ObterPorNumeroAsync(long numero, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<Execucao?> ObterParaAtualizarAsync(Guid id, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<Execucao?> TravarComAncestraisAsync(Guid id, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<Execucao>> ListarDoProprietarioAsync(IReadOnlyCollection<IdentidadeDeCanal> identidades,
            int limiteDeEncerradas, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<Execucao>> ListarDaDemandaAsync(Guid idDemanda, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public Task AdicionarAsync(Execucao entidade, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public void Atualizar(Execucao entidade) => throw new NotSupportedException();
        public void Remover(Execucao entidade) => throw new NotSupportedException();
    }
}

internal sealed class DiscoRealFactAttribute : FactAttribute
{
    public DiscoRealFactAttribute()
    {
        if (!OperatingSystem.IsLinux()) Skip = "Medição da área de trabalho disponível somente em Linux.";
        else if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("DANTE_TEST_DISCO")))
            Skip = "Disco que aloca blocos para diretórios (ext4); rode com DANTE_TEST_DISCO=<diretório fora de repositório>.";
    }
}
