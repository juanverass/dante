using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Dante.Application;

// Cadastro de agentes (AD-68) e de grupos (AD-69). Como o ledger, os casos de uso são sempre registrados; as portas
// só existem com banco, e o host decide usá-los pela chave Orquestracao:Habilitada.
internal static class ServicosDeAgentes
{
    internal static void Registrar(IServiceCollection services)
    {
        // Capacidade de escrita do host (AD-79): sem a composição opt-in do sandbox de SO no Worker, só o sandbox da
        // própria CLI (Codex). O Worker substitui esta instância quando compõe e autoriza o sandbox.
        services.TryAddSingleton(Dante.Application.Agentes.ConfinamentoDeEscrita.Padrao);
        services.TryAddScoped<Dante.Application.Agentes.ICadastroDeAgentesAppService>(provider =>
            ActivatorUtilities.CreateInstance<Dante.Application.Agentes.CadastroDeAgentesAppService>(provider));
        services.TryAddScoped<Dante.Application.Grupos.ICadastroDeGruposAppService>(provider =>
            ActivatorUtilities.CreateInstance<Dante.Application.Grupos.CadastroDeGruposAppService>(provider));
    }
}
