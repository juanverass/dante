using Dante.Application.Comunicacao;
using Dante.Infrastructure.Data.Modulos;
using Dante.Infrastructure.Data.Comunicacao;
using Microsoft.Extensions.DependencyInjection;

namespace Dante.Infrastructure.Composicao;

// Ponto de registro da persistência do módulo comunicacao (AD-102): contexto, unidade de trabalho e repositories do módulo
// entram só aqui. Chamado só com banco e Orquestracao:Habilitada=true; registrar não conecta nem migra.
internal static class ComunicacaoServiceCollectionExtensions
{
    internal static void AddPersistenciaDeComunicacao(this IServiceCollection services, string connectionString)
    {
        // Sem AddDbContext, como no ledger: não duplica o registro não genérico de DbContextOptions do Brain.
        var opcoes = ModulosDePersistencia.Opcoes<ComunicacaoDbContext>(connectionString, ComunicacaoDbContext.Schema);
        services.AddScoped(_ => new ComunicacaoDbContext(opcoes));
        services.AddScoped<IUnitOfWorkDaComunicacao, UnitOfWorkDaComunicacao>();
    }
}
