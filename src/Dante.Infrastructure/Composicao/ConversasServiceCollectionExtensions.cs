using Dante.Application;
using Dante.Application.Conversas;
using Dante.Infrastructure.Data.Modulos;
using Dante.Infrastructure.Data.Conversas;
using Dante.Infrastructure.Modulos.Conversas;
using Microsoft.Extensions.DependencyInjection;

namespace Dante.Infrastructure.Composicao;

// Ponto de registro da persistência do módulo conversas (AD-102): contexto, unidade de trabalho e repositories do módulo
// entram só aqui. Chamado só com banco e Orquestracao:Habilitada=true; registrar não conecta nem migra.
internal static class ConversasServiceCollectionExtensions
{
    internal static void AddPersistenciaDeConversas(this IServiceCollection services, string connectionString)
    {
        // Sem AddDbContext, como no ledger: não duplica o registro não genérico de DbContextOptions do Brain.
        var opcoes = ModulosDePersistencia.Opcoes<ConversasDbContext>(connectionString, ConversasDbContext.Schema);
        services.AddScoped(_ => new ConversasDbContext(opcoes));
        services.AddScoped<IUnitOfWorkDaConversas, UnitOfWorkDaConversas>();
        // Conversa individual persistente (AD-122).
        services.AddScoped<IConversaRepository, ConversaRepository>();
        services.AddScoped<IMensagemDaConversaRepository, MensagemDaConversaRepository>();
        // Os casos de uso entram junto com as portas: sem banco ou com a orquestração desligada, nada do módulo é composto.
        services.AddCasosDeUsoDeConversas();
    }
}
