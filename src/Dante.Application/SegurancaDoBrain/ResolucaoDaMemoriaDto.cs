namespace Dante.Application.SegurancaDoBrain;

// Sem memória (concessão Nenhuma ou projeto sem vínculo): Memoria e Recusa nulos. Recusa: há memória pedida e vinculada, mas
// o acesso não se sustenta (dono sem identidade, espaço/projeto de outro dono, arquivado ou removido).
public sealed record ResolucaoDaMemoriaDto(MemoriaDaSessaoDto? Memoria, string? Recusa)
{
    public static readonly ResolucaoDaMemoriaDto SemMemoria = new(null, null);
}
