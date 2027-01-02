using Dante.Application.Agentes;
using Dante.Application.Artefatos;
using Dante.Application.Demandas;
using Dante.Application.Execucoes;
using Dante.Application.Grupos;
using Dante.Infrastructure.Artefatos;
using Dante.Infrastructure.Data.Orquestracao;
using Dante.Infrastructure.Modulos.Artefatos;
using Dante.Infrastructure.Modulos.Agentes;
using Dante.Infrastructure.Modulos.Demandas;
using Dante.Infrastructure.Modulos.Execucoes;
using Dante.Infrastructure.Modulos.Grupos;
using Microsoft.Extensions.DependencyInjection;

namespace Dante.Infrastructure.Composicao;

internal static class OrquestracaoServiceCollectionExtensions
{
    // Registrado sempre que há banco, como o Brain: a migration precisa existir antes de o host ligar o ledger pela
    // chave Orquestracao:Habilitada. Registrar não conecta nem migra.
    internal static void AddOrquestracao(this IServiceCollection services, string connectionString)
    {
        // Sem AddDbContext: um segundo AddDbContext duplicaria o registro não genérico de DbContextOptions do Brain.
        var opcoes = OrquestracaoDbContextFactory.Opcoes(connectionString);
        services.AddScoped(_ => new OrquestracaoDbContext(opcoes));
        services.AddScoped<IExecucaoRepository, ExecucaoRepository>();
        services.AddScoped<IEtapaDaExecucaoRepository, EtapaDaExecucaoRepository>();
        services.AddScoped<IDependenciaDeEtapaRepository, DependenciaDeEtapaRepository>();
        services.AddScoped<ISessaoDeAgenteRepository, SessaoDeAgenteRepository>();
        services.AddScoped<IEventoDeOrquestracaoRepository, EventoDeOrquestracaoRepository>();
        services.AddScoped<IReservaDeWorktreeRepository, ReservaDeWorktreeRepository>();
        // Roteiro de grupo (#308): snapshot, participantes congelados e gate humano.
        services.AddScoped<IRoteiroDaExecucaoRepository, RoteiroDaExecucaoRepository>();
        // Continuidade por cota do Roteiro (#344): estado por execução e checkpoints imutáveis.
        services.AddScoped<IContinuidadeDaExecucaoRepository, ContinuidadeDaExecucaoRepository>();
        services.AddScoped<ICheckpointDeContinuidadeRepository, CheckpointDeContinuidadeRepository>();
        services.AddScoped<IParticipanteDaExecucaoRepository, ParticipanteDaExecucaoRepository>();
        services.AddScoped<IPedidoDeAprovacaoRepository, PedidoDeAprovacaoRepository>();
        services.AddScoped<IVereditoRegistradoRepository, VereditoRegistradoRepository>();
        // Delegações rastreadas (AD-70, #309).
        services.AddScoped<IDelegacaoRepository, DelegacaoRepository>();
        // Coordenação por papel (AD-75, #310): snapshot e revisões do plano.
        services.AddScoped<ICoordenacaoDaExecucaoRepository, CoordenacaoDaExecucaoRepository>();
        services.AddScoped<IPlanoDaCoordenacaoRepository, PlanoDaCoordenacaoRepository>();
        services.AddScoped<ISinteseDaCoordenacaoRepository, SinteseDaCoordenacaoRepository>();
        // Aprovações de ação protegida do gateway (AD-72, #311).
        services.AddScoped<IAprovacaoDeAcaoRepository, AprovacaoDeAcaoRepository>();
        // Esteira (AD-97, #369): autorizações prévias por projeto e Issues assumidas.
        services.AddScoped<IAutorizacaoPreviaRepository, AutorizacaoPreviaRepository>();
        services.AddScoped<IIssueDaEsteiraRepository, IssueDaEsteiraRepository>();
        services.AddScoped<IEventoDaAutorizacaoRepository, EventoDaAutorizacaoRepository>();
        // Marcos da operação contínua (#478, AD-153): o que o relatório de produtividade lê, só acrescentado.
        services.AddScoped<IMarcoDaEsteiraRepository, MarcoDaEsteiraRepository>();
        services.AddScoped<Dante.Application.Esteira.ILeituraDoRelatorioDaEsteira, LeituraDoRelatorioDaEsteira>();
        services.AddScoped<IUnitOfWorkDaOrquestracao, UnitOfWorkDaOrquestracao>();
        // Cadastro de agentes (AD-68): mesmo contexto e mesma unidade de trabalho do ledger.
        services.AddScoped<IAgenteRepository, AgenteRepository>();
        services.AddScoped<IVersaoDoAgenteRepository, VersaoDoAgenteRepository>();
        // Grupos de agentes (AD-69): idem.
        services.AddScoped<IGrupoDeAgentesRepository, GrupoDeAgentesRepository>();
        services.AddScoped<IVersaoDoGrupoRepository, VersaoDoGrupoRepository>();
        services.AddScoped<IAtivacaoDeVersaoDoGrupoRepository, AtivacaoDeVersaoDoGrupoRepository>();
        // Projetos operacionais e demandas (AD-103): idem. Registrar não ativa nada no host.
        services.AddScoped<IProjetoOperacionalRepository, ProjetoOperacionalRepository>();
        services.AddScoped<IDemandaRepository, DemandaRepository>();
        services.AddScoped<IDependenciaDeDemandaRepository, DependenciaDeDemandaRepository>();
        // Artefatos versionados (#425, AD-109): metadados no ledger, conteúdo no diretório privado do host. Registrar não cria
        // o diretório nem apaga nada.
        services.AddScoped<IArtefatoRepository, ArtefatoRepository>();
        services.AddSingleton<IConteudoDeArtefatos>(_ => new ConteudoDeArtefatosEmDisco());
    }
}
