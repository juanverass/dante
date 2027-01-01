using Dante.Domain.Execucoes;

namespace Dante.Application.Execucoes;

public enum ResultadoDaContinuacaoDaArea { NaoEncontrada, Encerrada, SemInterrupcao, Liberada }

// Confirmação do dono para continuar uma escrita interrompida na área de trabalho (#414, AD-107). Execução de outro dono
// é tratada como inexistente, como no cancelamento (#305). Execução encerrada não continua. Só a área interrompida muda;
// pronta, em uso ou acima do limite ficam como estão.
public interface IContinuacaoDaAreaDeTrabalhoAppService
{
    Task<ResultadoDaContinuacaoDaArea> ConfirmarAsync(ProprietarioDaExecucao proprietario, string codigo,
        CancellationToken cancellationToken = default);
}

public sealed class ContinuacaoDaAreaDeTrabalhoAppService(IExecucaoRepository execucoes, IAreasDeTrabalho areas)
    : IContinuacaoDaAreaDeTrabalhoAppService
{
    public async Task<ResultadoDaContinuacaoDaArea> ConfirmarAsync(ProprietarioDaExecucao proprietario, string codigo,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(proprietario);
        if (!Execucao.TentarInterpretarCodigo(codigo, out var numero, out var avulsa) || avulsa)
            return ResultadoDaContinuacaoDaArea.NaoEncontrada;
        var execucao = await execucoes.ConsultarPorNumeroAsync(numero, cancellationToken);
        if (execucao is null || !proprietario.EDono(execucao.Canal, execucao.IdDoUsuarioNoCanal))
            return ResultadoDaContinuacaoDaArea.NaoEncontrada;
        if (execucao.Terminal) return ResultadoDaContinuacaoDaArea.Encerrada;
        return areas.ConfirmarContinuacao(execucao.Id) ? ResultadoDaContinuacaoDaArea.Liberada
            : ResultadoDaContinuacaoDaArea.SemInterrupcao;
    }
}
