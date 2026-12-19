namespace Dante.Application.Conectores;

// Limites de uma conversa com o conector (#404): prazo total da conversa (início, initialize e tools/list), bytes totais
// lidos do servidor e, no stdio, memória e tarefas do scope de contenção. Fora da faixa, o arquivo é inválido.
public sealed record LimitesDoConector
{
    public const int PrazoMaximoSegundos = 120;
    public const int RespostaMaximaKiB = 4096;

    public LimitesDoConector(int prazoSegundos, int tamanhoMaximoDaRespostaKiB, int memoriaMiB, int tarefas)
    {
        PrazoSegundos = prazoSegundos is >= 1 and <= PrazoMaximoSegundos ? prazoSegundos
            : throw new ArgumentOutOfRangeException(nameof(prazoSegundos), $"O prazo do conector vai de 1 a {PrazoMaximoSegundos} s.");
        TamanhoMaximoDaRespostaKiB = tamanhoMaximoDaRespostaKiB is >= 1 and <= RespostaMaximaKiB ? tamanhoMaximoDaRespostaKiB
            : throw new ArgumentOutOfRangeException(nameof(tamanhoMaximoDaRespostaKiB),
                $"A resposta do conector vai de 1 a {RespostaMaximaKiB} KiB.");
        MemoriaMiB = memoriaMiB is >= 32 and <= 4096 ? memoriaMiB
            : throw new ArgumentOutOfRangeException(nameof(memoriaMiB), "A memória do conector vai de 32 a 4096 MiB.");
        Tarefas = tarefas is >= 1 and <= 256 ? tarefas
            : throw new ArgumentOutOfRangeException(nameof(tarefas), "As tarefas do conector vão de 1 a 256.");
    }

    public int PrazoSegundos { get; }
    public int TamanhoMaximoDaRespostaKiB { get; }
    public int MemoriaMiB { get; }
    public int Tarefas { get; }

    public TimeSpan Prazo => TimeSpan.FromSeconds(PrazoSegundos);
    public long TamanhoMaximoDaRespostaEmBytes => TamanhoMaximoDaRespostaKiB * 1024L;
}
