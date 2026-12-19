using Dante.Application.Execucoes;
using Dante.Domain.Execucoes;
using Dante.Infrastructure.Modulos.Execucoes;
using Dante.Worker;
using Dante.Worker.Execucoes;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Dante.Tests;

// #402 (AD-106) sem banco: um dono com várias interfaces. A configuração do host liga identidades de canal a um dono
// canônico; a resolução acontece na entrada de cada adaptador e os casos de uso só veem o dono resolvido.
public sealed class IdentidadesDoDonoTests
{
    private static readonly IdentidadeDeCanal Telegram = new("telegram", 1001);
    private static readonly IdentidadeDeCanal Cli = new("cli-local", 1000);

    private static IdentidadesDoDono Ligadas() => new([new DonoConfigurado("principal", [Telegram, Cli])]);

    [Fact]
    public void IdentidadeLigadaResolveODonoCanonicoComTodasAsInterfaces()
    {
        var pelaCli = Ligadas().Resolver("cli-local", 1000);
        var peloTelegram = Ligadas().Resolver("telegram", 1001);

        // A interface por onde o pedido veio continua sendo a origem e o autor; o dono vale para as duas identidades.
        Assert.Equal(("cli-local", 1000L, "cli-local:1000"), (pelaCli.Canal, pelaCli.IdDoUsuario, pelaCli.Autor));
        Assert.Equal(("telegram", 1001L, "telegram:1001"), (peloTelegram.Canal, peloTelegram.IdDoUsuario, peloTelegram.Autor));
        Assert.Equal("principal", peloTelegram.IdentidadeCanonica);
        Assert.Equal([Telegram, Cli], peloTelegram.Identidades);
        Assert.Equal([Cli, Telegram], pelaCli.Identidades);
        foreach (var dono in new[] { pelaCli, peloTelegram })
        {
            Assert.True(dono.EDono("cli-local", 1000));
            Assert.True(dono.EDono("telegram", 1001));
            Assert.False(dono.EDono("telegram", 1000));
            Assert.False(dono.EDono("web", 1001));
            Assert.False(dono.EDono("cli-local", 1001));
        }
    }

    [Fact]
    public void IdentidadeNaoLigadaContinuaDonaSoDoQueEDela()
    {
        foreach (var vinculos in new[] { Ligadas(), IdentidadesDoDono.Nenhuma })
        {
            var outro = vinculos.Resolver("telegram", 2002);
            Assert.Null(outro.IdentidadeCanonica);
            Assert.Equal([new IdentidadeDeCanal("telegram", 2002)], outro.Identidades);
            Assert.True(outro.EDono("telegram", 2002));
            Assert.False(outro.EDono("telegram", 1001));
            Assert.False(outro.EDono("cli-local", 1000));
            // Sem vínculo, é exatamente o proprietário de antes.
            Assert.Equal(new ProprietarioDaExecucao("telegram", 2002), outro);
        }
        Assert.Equal([new IdentidadeDeCanal("cli-local", 1000)], IdentidadesDoDono.Nenhuma.Resolver("cli-local", 1000).Identidades);
    }

    [Fact]
    public void IgualdadeDoProprietarioConsideraAsIdentidadesLigadas()
    {
        Assert.Equal(new ProprietarioDaExecucao("telegram", 1), new ProprietarioDaExecucao("telegram", 1));
        Assert.Equal(new ProprietarioDaExecucao("telegram", 1).GetHashCode(), new ProprietarioDaExecucao("telegram", 1).GetHashCode());
        Assert.Equal(Ligadas().Resolver("telegram", 1001), Ligadas().Resolver("telegram", 1001));
        Assert.NotEqual(new ProprietarioDaExecucao("telegram", 1001), Ligadas().Resolver("telegram", 1001));
    }

    [Fact]
    public void MesmaIdentidadeEmDoisDonosOuDonoInvalidoSaoRecusados()
    {
        var erro = Assert.Throws<ArgumentException>(() => new IdentidadesDoDono([
            new DonoConfigurado("principal", [Telegram, Cli]),
            new DonoConfigurado("outro", [new IdentidadeDeCanal("web", 7), Cli])]));
        Assert.Contains("cli-local:1000", erro.Message);
        Assert.Throws<ArgumentException>(() => new IdentidadesDoDono([
            new DonoConfigurado("principal", [Telegram]), new DonoConfigurado("principal", [Cli])]));
        Assert.Throws<ArgumentException>(() => new DonoConfigurado("principal", []));
        Assert.Throws<ArgumentException>(() => new DonoConfigurado("principal", [Telegram, new IdentidadeDeCanal("telegram", 1001)]));
        Assert.Throws<ArgumentException>(() => new DonoConfigurado(" ", [Telegram]));
        Assert.Throws<ArgumentException>(() => new IdentidadeDeCanal("", 1));
    }

    [Fact]
    public void ConfiguracaoDoHostLigaIdentidadesPeloFormatoCanalUsuario()
    {
        var identidades = ConfiguracaoDeIdentidades.Ler(Configuracao(new()
        {
            ["Identidades:Donos:principal:0"] = "telegram:1001",
            ["Identidades:Donos:principal:1"] = "cli-local:1000",
            ["Identidades:Donos:principal:2"] = "web:55",
            ["Identidades:Donos:segundo"] = "telegram:3003"
        }));
        Assert.Equal(2, identidades.Vinculos.Quantidade);
        var dono = identidades.Resolver("web", 55);
        Assert.True(dono.EDono("telegram", 1001) && dono.EDono("cli-local", 1000));
        Assert.False(dono.EDono("telegram", 3003));
        Assert.Equal("segundo", identidades.Resolver("telegram", 3003).IdentidadeCanonica);
        // Sem a seção, nada é ligado.
        Assert.Equal(0, ConfiguracaoDeIdentidades.Ler(Configuracao(new())).Vinculos.Quantidade);
    }

    [Theory]
    [InlineData("telegram")]
    [InlineData("telegram:")]
    [InlineData("telegram:abc")]
    [InlineData("telegram:-5")]
    [InlineData("telegram:0")]
    [InlineData("telegram:1:2")]
    [InlineData("Telegram:1001")]
    [InlineData("slack:1001")]
    [InlineData("cli-local:4294967296")]
    [InlineData(" telegram:1001")]
    public void IdentidadeInvalidaNaConfiguracaoImpedeAPartida(string valor) =>
        Assert.Throws<ArgumentException>(() => ConfiguracaoDeIdentidades.Ler(Configuracao(new()
        {
            ["Identidades:Donos:principal:0"] = valor
        })));

    [Fact]
    public void MesmaIdentidadeDeCanalEmDoisDonosImpedeAPartidaDoWorker()
    {
        var configuracao = Configuracao(new()
        {
            ["Identidades:Donos:principal:0"] = "telegram:1001",
            ["Identidades:Donos:principal:1"] = "cli-local:1000",
            ["Identidades:Donos:outro:0"] = "telegram:1001"
        });
        var erro = Assert.Throws<ArgumentException>(() => new ServiceCollection().AddWorker(configuracao));
        Assert.Contains("telegram:1001", erro.Message);
    }

    // Valor único e lista no mesmo dono, vindos de fontes diferentes do host (arquivo e variável de ambiente): o valor
    // escondia a lista, e a identidade repetida em outro dono passava. Agora a combinação impede a partida.
    [Fact]
    public void DonoComValorUnicoEListaAoMesmoTempoImpedeAPartidaDoWorker()
    {
        var configuracao = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Identidades:Donos:principal:0"] = "telegram:1001",
                ["Identidades:Donos:outro:0"] = "telegram:1001"
            })
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Identidades:Donos:principal"] = "web:7" })
            .Build();
        Assert.Equal("web:7", configuracao["Identidades:Donos:principal"]);
        Assert.Equal("telegram:1001", configuracao["Identidades:Donos:principal:0"]);

        var erro = Assert.Throws<ArgumentException>(() => new ServiceCollection().AddWorker(configuracao));
        Assert.Contains("Identidades:Donos:principal", erro.Message);
        // Mesmo sem duplicidade, as duas formas juntas são recusadas.
        Assert.Throws<ArgumentException>(() => ConfiguracaoDeIdentidades.Ler(Configuracao(new()
        {
            ["Identidades:Donos:principal"] = "web:7",
            ["Identidades:Donos:principal:0"] = "telegram:1001"
        })));
    }

    [Fact]
    public void ComposicaoDoWorkerRegistraOVinculoLidoDoHost()
    {
        var services = new ServiceCollection().AddWorker(Configuracao(new()
        {
            ["Identidades:Donos:principal:0"] = "telegram:1001",
            ["Identidades:Donos:principal:1"] = "cli-local:1000"
        }));
        var registro = Assert.Single(services, s => s.ServiceType == typeof(IdentidadesDoHost));
        var vinculo = Assert.IsType<IdentidadesDoHost>(registro.ImplementationInstance);
        Assert.True(vinculo.Resolver("telegram", 1001).EDono("cli-local", 1000));
        // Sem configuração, registrado e sem vínculo.
        var vazio = Assert.IsType<IdentidadesDoHost>(Assert.Single(new ServiceCollection().AddWorker(Configuracao(new())),
            s => s.ServiceType == typeof(IdentidadesDoHost)).ImplementationInstance);
        Assert.Equal(0, vazio.Vinculos.Quantidade);
    }

    [Fact]
    public void FiltroDoRepositorioSelecionaSoAsIdentidadesLigadas()
    {
        var agora = DateTimeOffset.UtcNow;
        Execucao Nova(long numero, string canal, long usuario) =>
            new(numero, TipoDeExecucao.Avulsa, canal, usuario, "{}", null, agora);
        var todas = new[]
        {
            Nova(1, "telegram", 1001), Nova(2, "cli-local", 1000), Nova(3, "telegram", 1000), Nova(4, "cli-local", 1001),
            Nova(5, "web", 1001), Nova(6, "telegram", 2002)
        };

        var filtro = FiltroDeIdentidades.De<Execucao>(Ligadas().Resolver("telegram", 1001).Identidades, x => x.Canal,
            x => x.IdDoUsuarioNoCanal).Compile();
        Assert.Equal([1L, 2L], todas.Where(filtro).Select(x => x.Numero));
        var sozinho = FiltroDeIdentidades.De<Execucao>([new IdentidadeDeCanal("telegram", 2002)], x => x.Canal,
            x => x.IdDoUsuarioNoCanal).Compile();
        Assert.Equal([6L], todas.Where(sozinho).Select(x => x.Numero));
        // Sem identidade, nada; nunca todos.
        Assert.Empty(todas.Where(FiltroDeIdentidades.De<Execucao>([], x => x.Canal, x => x.IdDoUsuarioNoCanal).Compile()));
    }

    private static IConfiguration Configuracao(Dictionary<string, string?> valores) =>
        new ConfigurationBuilder().AddInMemoryCollection(valores).Build();
}
