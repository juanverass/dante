using Dante.Application;
using Dante.Application.Automacao;
using Dante.Application.Comum;
using Dante.Domain.Automacao;
using Dante.Infrastructure;
using Dante.Worker;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Dante.Tests;

// #409 (AD-118): cadastro versionado de rotinas sobre portas em memória. Editar cria versão que exige nova ativação por
// hash; modelo de demanda com credencial é recusado ao salvar e ao ativar.
public sealed class CadastroDeRotinasAppServiceTests
{
    private static readonly DateTimeOffset Agora = new(2027, 12, 1, 12, 0, 0, TimeSpan.Zero);

    internal static ConfiguracaoDaRotinaDto Configuracao() => new()
    {
        IdProjetoOperacional = RotinasDominioTests.Projeto,
        TipoDoDestinatario = TipoDeDestinatario.Equipe,
        IdDestinatario = RotinasDominioTests.Equipe,
        TituloDaDemanda = "Resumo diário",
        InstrucoesDaDemanda = "Resuma as pendências do projeto.",
        Gatilho = GatilhoDaRotina.Agenda("America/Sao_Paulo", [DayOfWeek.Monday, DayOfWeek.Friday], [new TimeOnly(8, 0)]),
        ExecucoesPorDia = 2,
        CustoEmVagas = 1,
        PoliticaDeAtraso = PoliticaDeAtraso.Pular
    };

    [Fact]
    public async Task EditarCriaVersaoQueExigeNovaAtivacaoPeloHash()
    {
        var (servico, memoria) = Criar();
        var criada = await servico.CriarAsync(new NovaRotinaDto(" Resumo-Diario ", Configuracao(), 41));
        Assert.Equal(("resumo-diario", EstadoDaRotina.Inativa, 1, (int?)null, false),
            (criada.Nome, criada.Estado, criada.NumeroDaVersaoAtual, criada.NumeroDaVersaoAtiva, criada.Disparavel));
        var v1 = criada.VersaoAtual!;
        Assert.True(v1.Integra);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            servico.AtivarAsync("resumo-diario", 1, new string('a', 64), 42));
        var ativada = await servico.AtivarAsync("resumo-diario", 1, v1.HashDaConfiguracao[..12], 42);
        Assert.Equal((EstadoDaRotina.Ativa, (int?)1, true), (ativada.Estado, ativada.NumeroDaVersaoAtiva, ativada.Disparavel));

        var editada = await servico.EditarAsync("resumo-diario", Configuracao() with { ExecucoesPorDia = 1 }, 43);
        Assert.Equal((2, (int?)1), (editada.NumeroDaVersaoAtual, editada.NumeroDaVersaoAtiva));
        Assert.Equal(v1.HashDaConfiguracao, editada.VersaoAtiva!.HashDaConfiguracao);
        Assert.NotEqual(v1.HashDaConfiguracao, editada.VersaoAtual!.HashDaConfiguracao);
        // Nada mudou: nenhuma versão.
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            servico.EditarAsync("resumo-diario", Configuracao() with { ExecucoesPorDia = 1 }, 43));

        var v2 = await servico.AtivarAsync("resumo-diario", 2, editada.VersaoAtual.HashDaConfiguracao, 44);
        Assert.Equal((int?)2, v2.NumeroDaVersaoAtiva);
        var detalhe = (await servico.ObterAsync("resumo-diario"))!;
        Assert.Equal([2, 1], detalhe.Versoes.Select(versao => versao.Numero));
        Assert.Equal([(2, 44L), (1, 42L)], detalhe.Ativacoes.Select(decisao => (decisao.NumeroDaVersao, decisao.IdDoAutor)));
        Assert.Equal((41L, 43L), (detalhe.Versoes[1].IdDoAutor, detalhe.Versoes[0].IdDoAutor));
        Assert.Equal(RotinasDominioTests.Equipe, detalhe.VersaoAtiva!.Configuracao!.IdDestinatario);
        Assert.Equal(4, memoria.Salvamentos);
    }

    [Theory]
    [InlineData("token: abcdef123456")]
    [InlineData("Use ghp_abcdefghijklmnopqrstuvwxyz0123 no acesso")]
    [InlineData("-----BEGIN OPENSSH PRIVATE KEY-----")]
    [InlineData("baixe de https://usuario:senha123@exemplo.com/arquivo")]
    public async Task ModeloDeDemandaComCredencialERecusado(string texto)
    {
        var (servico, memoria) = Criar();
        await Assert.ThrowsAsync<ArgumentException>(() =>
            servico.CriarAsync(new NovaRotinaDto("vaza", Configuracao() with { InstrucoesDaDemanda = texto }, 1)));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            servico.CriarAsync(new NovaRotinaDto("vaza", Configuracao() with { TituloDaDemanda = texto.Replace("\n", " ") }, 1)));
        Assert.Empty(memoria.Rotinas);

        await servico.CriarAsync(new NovaRotinaDto("limpa", Configuracao(), 1));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            servico.EditarAsync("limpa", Configuracao() with { InstrucoesDaDemanda = texto }, 1));
        Assert.Single(memoria.Versoes);
        // Uma referência a segredo não é credencial.
        await servico.EditarAsync("limpa", Configuracao() with { InstrucoesDaDemanda = "Use secret://host/RELATORIO." }, 1);
    }

    [Fact]
    public async Task VersaoGravadaComCredencialNuncaEAtivada()
    {
        var (servico, memoria) = Criar();
        var criada = await servico.CriarAsync(new NovaRotinaDto("antiga", Configuracao(), 1));
        // Simula uma versão gravada por fora do caso de uso, com hash coerente.
        var rotina = memoria.Rotinas.Single();
        var configuracao = RotinasDominioTests.Configuracao(instrucoes: "api_key=abcd1234efgh");
        var versao = rotina.NovaVersao(configuracao, 1, Agora);
        memoria.Versoes.Add(versao);
        var erro = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            servico.AtivarAsync("antiga", 2, versao.HashDaConfiguracao, 1));
        Assert.Contains("credencial", erro.Message);
        Assert.Null(memoria.Rotinas.Single().NumeroDaVersaoAtiva);
        Assert.NotNull(criada.VersaoAtual);
    }

    [Fact]
    public async Task AgendaMaisFrequenteQue5MinutosEValidadeVencidaSaoRecusadas()
    {
        var (servico, memoria) = Criar();
        Assert.Throws<ArgumentException>(() => Configuracao() with
        {
            Gatilho = GatilhoDaRotina.Agenda("America/Sao_Paulo", [DayOfWeek.Monday], [new TimeOnly(8, 0), new TimeOnly(8, 3)])
        });
        var vencida = await Assert.ThrowsAsync<ArgumentException>(() =>
            servico.CriarAsync(new NovaRotinaDto("vencida", Configuracao() with { ValidaAte = Agora }, 1)));
        Assert.Equal("A validade informada já terminou.", vencida.Message);
        var limite = await Assert.ThrowsAsync<ArgumentException>(() =>
            servico.CriarAsync(new NovaRotinaDto("limite", Configuracao() with { CustoEmVagas = 0 }, 1)));
        Assert.DoesNotContain("Parameter", limite.Message);
        await Assert.ThrowsAsync<ArgumentException>(() => servico.CriarAsync(new NovaRotinaDto("Nome Ruim", Configuracao(), 1)));
        Assert.Empty(memoria.Rotinas);
    }

    [Fact]
    public async Task PausarRetomarArquivarENomeNuncaReutilizado()
    {
        var (servico, _) = Criar();
        var criada = await servico.CriarAsync(new NovaRotinaDto("ciclo", Configuracao(), 1));
        await Assert.ThrowsAnyAsync<InvalidOperationException>(() => servico.PausarAsync("ciclo"));
        await servico.AtivarAsync("ciclo", 1, criada.VersaoAtual!.HashDaConfiguracao, 1);
        Assert.Equal((EstadoDaRotina.Pausada, false), Par(await servico.PausarAsync("ciclo")));
        Assert.Equal((EstadoDaRotina.Ativa, true), Par(await servico.RetomarAsync("ciclo")));
        Assert.Equal((EstadoDaRotina.Arquivada, false), Par(await servico.ArquivarAsync("ciclo")));
        await Assert.ThrowsAsync<InvalidOperationException>(() => servico.EditarAsync("ciclo", Configuracao() with { ExecucoesPorDia = 1 }, 1));
        await Assert.ThrowsAnyAsync<InvalidOperationException>(() => servico.RetomarAsync("ciclo"));
        var reuso = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            servico.CriarAsync(new NovaRotinaDto("ciclo", Configuracao(), 1)));
        Assert.Contains("arquivada", reuso.Message);
        Assert.Empty(await servico.ListarAsync());
        Assert.Single(await servico.ListarAsync(incluirArquivadas: true));
        await Assert.ThrowsAsync<InvalidOperationException>(() => servico.PausarAsync("inexistente"));

        static (EstadoDaRotina, bool) Par(RotinaDto rotina) => (rotina.Estado, rotina.Disparavel);
    }

    // O cadastro só é composto com banco e Orquestracao:Habilitada=true, junto com as portas do módulo; nada é hospedado.
    [Fact]
    public void CadastroSoECompostoComOModuloLigado()
    {
        IConfiguration Configuracao(string? habilitada) => new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?>
            {
                ["ConnectionStrings:Dante"] = "Host=localhost;Database=nao_conectar",
                ["Orquestracao:Habilitada"] = habilitada
            }).Build();
        var ligada = Configuracao("true");
        using var provider = new ServiceCollection().AddLogging().AddApplication().AddInfrastructure(ligada)
            .BuildServiceProvider(validateScopes: true);
        using var escopo = provider.CreateScope();
        Assert.IsType<CadastroDeRotinasAppService>(escopo.ServiceProvider.GetRequiredService<ICadastroDeRotinasAppService>());
        var desligada = Configuracao("false");
        var services = new ServiceCollection().AddLogging().AddApplication().AddInfrastructure(desligada).AddWorker(desligada);
        Assert.DoesNotContain(services, descritor => descritor.ServiceType == typeof(ICadastroDeRotinasAppService));
        var comWorker = new ServiceCollection().AddLogging().AddApplication().AddInfrastructure(ligada).AddWorker(ligada);
        Assert.DoesNotContain(comWorker, descritor => descritor.ImplementationType?.Namespace?.Contains("Automacao") == true &&
            typeof(Microsoft.Extensions.Hosting.IHostedService).IsAssignableFrom(descritor.ImplementationType));
    }

    private static (CadastroDeRotinasAppService, RotinasEmMemoria) Criar()
    {
        var memoria = new RotinasEmMemoria();
        return (new CadastroDeRotinasAppService(memoria, memoria, memoria, memoria, new RelogioFixo(Agora)), memoria);
    }

    // Avança um minuto a cada leitura: decisões ficam em ordem.
    private sealed class RelogioFixo(DateTimeOffset inicio) : TimeProvider
    {
        private int leituras;

        public override DateTimeOffset GetUtcNow() => inicio.AddMinutes(leituras++);
    }

    // Portas do módulo em memória: Atualizar de versão ou decisão é recusado como pelo trigger.
    private sealed class RotinasEmMemoria
        : IRotinaRepository, IVersaoDaRotinaRepository, IAtivacaoDeVersaoDaRotinaRepository, IUnitOfWorkDaAutomacao
    {
        public List<Rotina> Rotinas { get; } = [];
        public List<VersaoDaRotina> Versoes { get; } = [];
        public List<AtivacaoDeVersaoDaRotina> Ativacoes { get; } = [];
        public int Salvamentos { get; private set; }

        public Task<Rotina?> ObterPorIdAsync(Guid id, CancellationToken cancellationToken = default) =>
            Task.FromResult(Rotinas.SingleOrDefault(rotina => rotina.Id == id));

        Task<VersaoDaRotina?> IRepository<VersaoDaRotina>.ObterPorIdAsync(Guid id, CancellationToken cancellationToken) =>
            Task.FromResult(Versoes.SingleOrDefault(versao => versao.Id == id));

        Task<AtivacaoDeVersaoDaRotina?> IRepository<AtivacaoDeVersaoDaRotina>.ObterPorIdAsync(Guid id,
            CancellationToken cancellationToken) =>
            Task.FromResult(Ativacoes.SingleOrDefault(ativacao => ativacao.Id == id));

        public Task AdicionarAsync(Rotina entidade, CancellationToken cancellationToken = default)
        {
            Rotinas.Add(entidade);
            return Task.CompletedTask;
        }

        public Task AdicionarAsync(VersaoDaRotina entidade, CancellationToken cancellationToken = default)
        {
            Versoes.Add(entidade);
            return Task.CompletedTask;
        }

        public Task AdicionarAsync(AtivacaoDeVersaoDaRotina entidade, CancellationToken cancellationToken = default)
        {
            Ativacoes.Add(entidade);
            return Task.CompletedTask;
        }

        public void Atualizar(Rotina entidade) { }
        public void Remover(Rotina entidade) => throw new InvalidOperationException("Rotinas não são removidas.");
        public void Atualizar(VersaoDaRotina entidade) => throw new InvalidOperationException("Versões são imutáveis.");
        public void Remover(VersaoDaRotina entidade) => throw new InvalidOperationException("Versões são imutáveis.");
        public void Atualizar(AtivacaoDeVersaoDaRotina entidade) => throw new InvalidOperationException("Decisões são imutáveis.");
        public void Remover(AtivacaoDeVersaoDaRotina entidade) => throw new InvalidOperationException("Decisões são imutáveis.");

        public Task<Rotina?> ObterPorNomeAsync(string nome, CancellationToken cancellationToken = default) =>
            Task.FromResult(Rotinas.SingleOrDefault(rotina => rotina.Nome == nome));

        public Task<IReadOnlyList<Rotina>> ListarAsync(bool incluirArquivadas, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<Rotina>>(Rotinas
                .Where(rotina => incluirArquivadas || rotina.Estado != EstadoDaRotina.Arquivada).ToArray());

        public Task<IReadOnlyList<VersaoDaRotina>> ListarDaRotinaAsync(Guid idRotina, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<VersaoDaRotina>>(Versoes.Where(versao => versao.IdRotina == idRotina)
                .OrderBy(versao => versao.Numero).ToArray());

        Task<IReadOnlyList<AtivacaoDeVersaoDaRotina>> IAtivacaoDeVersaoDaRotinaRepository.ListarDaRotinaAsync(Guid idRotina,
            CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<AtivacaoDeVersaoDaRotina>>(Ativacoes.Where(decisao => decisao.IdRotina == idRotina)
                .OrderBy(decisao => decisao.Em).ToArray());

        public Task SalvarAlteracoesAsync(CancellationToken cancellationToken = default)
        {
            Salvamentos++;
            return Task.CompletedTask;
        }
    }
}
