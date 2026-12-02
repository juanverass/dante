namespace Dante.Application.IntegracaoDeCodigo;

// Pedido de um plano Sombra da esteira (#359). Alias: repositório cadastrado. Grupo: o grupo Roteiro (AD-69) que
// executaria a Issue; sem ele, agentes e revisão ficam não configurados. Numero: uma Issue específica, reavaliada pelos
// gates da AD-80; sem ele, a próxima candidata da seleção. ShaBaseEsperado: o SHA base de um plano anterior; se o
// GitHub mostrar outro, o plano bloqueia em vez de seguir com uma base que ninguém viu.
public sealed record PedidoDoPlanoDaEsteiraDto(string Alias, string? Grupo = null, int? Numero = null,
    string? ShaBaseEsperado = null);
