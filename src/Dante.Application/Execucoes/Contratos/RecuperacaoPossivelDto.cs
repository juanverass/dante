namespace Dante.Application.Execucoes;

public enum TipoDeRecuperacao
{
    // Mais uma rodada de correção depois do limite do roteiro.
    RodadaAdicional,
    // O passo de escrita continua na mesma worktree depois de a sessão acabar antes do fim.
    RetomadaDaEscrita
}

// Numero: qual recuperação deste tipo seria, de até Limite.
public sealed record RecuperacaoPossivelDto(TipoDeRecuperacao Tipo, int Numero, int Limite)
{
    public string Descricao => Tipo == TipoDeRecuperacao.RodadaAdicional
        ? $"rodada de correção adicional {Numero} de {Limite}" : $"retomada da escrita {Numero} de {Limite}";
}
