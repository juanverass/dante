using Dante.Infrastructure.Banco;
using Dante.Infrastructure.Brain;
using Dante.Application;
using Dante.Infrastructure;
using Dante.WebApi.AcessoWeb;
using Dante.WebApi.CliRemota;

namespace Dante.WebApi;

public partial class Program
{
    public static async Task Main(string[] args)
    {
        var administrativo = args.FirstOrDefault() is "--brain" or ComandosDoBanco.Orquestracao;
        var builder = WebApplication.CreateBuilder(administrativo ? [] : args);
        builder.Services.AddApplication().AddInfrastructure(builder.Configuration).AddWebApi();
        // Endpoint remoto da CLI (#362, AD-87): desabilitado por padrão; sem CliRemota:Habilitada=true, nada é composto.
        if (!administrativo) builder.Services.AddCliRemota(builder.Configuration);
        // Acesso web do dono (#405, AD-136): desabilitado por padrão; sem AcessoWeb:Habilitado=true, nada é composto.
        if (!administrativo) builder.Services.AddAcessoWeb(builder.Configuration);
        var app = builder.Build();
        if (args.FirstOrDefault() == "--brain")
        {
            Environment.ExitCode = await ComandosDoBrain.ExecutarAsync(app.Services, args);
            return;
        }
        if (args.FirstOrDefault() == ComandosDoBanco.Orquestracao)
        {
            Environment.ExitCode = await ComandosDoBanco.ExecutarAsync(app.Services, args);
            return;
        }
        app.UsarPipelineHttp();
        app.UsarCliRemota();
        app.UsarAcessoWeb();
        app.Run();
    }
}
