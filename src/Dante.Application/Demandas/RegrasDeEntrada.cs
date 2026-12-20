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

    // Gravação recusada (conflito, trigger, cancelamento) não deixa resto no escopo: o que esta operação incluiu ou alterou é
    // descartado antes de a falha subir, então a próxima gravação no mesmo escopo não tenta inserir a perdedora de novo.
    internal static async Task SalvarOuDescartarAsync(IUnitOfWorkDaOrquestracao unidade, Action descartar,
        CancellationToken cancellationToken)
    {
        try
        {
            await unidade.SalvarAlteracoesAsync(cancellationToken);
        }
        catch
        {
            descartar();
            throw;
        }
    }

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
