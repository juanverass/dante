namespace Dante.Application.IntegracaoDeCodigo;

// O que a seção "Dependências" do corpo declara (backlog.md). Numeros só tem valor com Situacao Declaradas; Referencia
// aponta o número que motivou AutoDependencia.
public sealed record DeclaracaoDeDependencias(SituacaoDasDependencias Situacao, IReadOnlyList<int> Numeros, int? Referencia = null)
{
    public static DeclaracaoDeDependencias Com(SituacaoDasDependencias situacao) => new(situacao, []);
}
