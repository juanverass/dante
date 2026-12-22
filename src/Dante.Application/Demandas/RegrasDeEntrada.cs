using Dante.Application.Execucoes;
using Dante.Application.SegurancaDoBrain;

namespace Dante.Application.Demandas;

// Recusas comuns dos casos de uso de projetos e demandas (AD-103).
internal static class RegrasDeEntrada
{
    // Tudo que vai ao ledger e, mais tarde, ao prompt dos agentes nunca pode parecer credencial.
    internal static void SemSegredo(string onde, params string?[] textos)
    {
        if (textos.Any(ProtecaoDeSegredos.ContemSegredo))
            throw new ArgumentException(
                $"Possível credencial {onde}. Credenciais nunca entram em projetos ou demandas; nada foi gravado.");
    }

    // Coleção entregue ao chamador: cópia somente leitura, nunca o array rastreado da entidade. Converter para string[] ou
    // IList<string> e alterar não muda a entidade nem a próxima gravação do mesmo escopo.
    internal static IReadOnlyList<string> Copia(IEnumerable<string> itens) => Array.AsReadOnly(itens.ToArray());

    // Da primeira mutação à gravação, numa unidade só: a recusa do domínio, de um construtor, de uma inclusão, do
    // enfileiramento ou da própria gravação descarta tudo que a operação já tinha preparado no escopo (inclusive a entidade
    // lida e alterada em memória, ainda sem Atualizar), antes de a falha subir. Outra gravação no mesmo escopo nunca leva
    // uma transição sem o resto nem uma inclusão parcial.
    internal static async Task<T> AlterarEGravarAsync<T>(IUnitOfWorkDaOrquestracao unidade, Func<Task<T>> alteracoes,
        CancellationToken cancellationToken)
    {
        try
        {
            var resultado = await alteracoes();
            await unidade.SalvarAlteracoesAsync(cancellationToken);
            return resultado;
        }
        catch
        {
            unidade.DescartarAlteracoesPendentes();
            throw;
        }
    }

    internal static Task AlterarEGravarAsync(IUnitOfWorkDaOrquestracao unidade, Action alteracoes,
        CancellationToken cancellationToken) =>
        AlterarEGravarAsync(unidade, () => { alteracoes(); return Task.FromResult(0); }, cancellationToken);

    internal static T Dominio<T>(Func<T> criar)
    {
        try { return criar(); }
        catch (ArgumentException exception) { throw new ArgumentException(SemParametro(exception)); }
    }

    internal static void Dominio(Action acao) => Dominio(() => { acao(); return 0; });

    private static string SemParametro(ArgumentException exception)
    {
        var mensagem = exception.Message;
        var parametro = exception.ParamName is null ? -1 : mensagem.LastIndexOf(" (", StringComparison.Ordinal);
        return parametro < 0 ? mensagem : mensagem[..parametro];
    }
}
