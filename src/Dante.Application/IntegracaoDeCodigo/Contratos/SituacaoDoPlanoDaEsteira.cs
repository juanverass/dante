namespace Dante.Application.IntegracaoDeCodigo;

// Bloqueado: algum gate verificável agora não está satisfeito (bloqueado, não configurado ou indeterminado).
// AguardandoAutorizacaoHumana: tudo o que dá para conferir por leitura está satisfeito; restam só os gates que dependem
// de decisão humana ou operacional. Não existe situação "executável": o plano nunca autoriza nada (#359).
public enum SituacaoDoPlanoDaEsteira
{
    Bloqueado,
    AguardandoAutorizacaoHumana
}
