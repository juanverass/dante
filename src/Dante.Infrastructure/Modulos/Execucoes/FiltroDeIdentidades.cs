using System.Linq.Expressions;
using Dante.Application.Execucoes;

namespace Dante.Infrastructure.Modulos.Execucoes;

// Filtro por dono com identidades ligadas (#402, AD-106): (canal = c1 AND id = u1) OR (canal = c2 AND id = u2)... sobre as
// colunas gravadas, traduzido pelo EF para o mesmo índice de antes. Sem identidade, nada (nunca "todos").
internal static class FiltroDeIdentidades
{
    public static Expression<Func<T, bool>> De<T>(IReadOnlyCollection<IdentidadeDeCanal> identidades,
        Expression<Func<T, string>> canal, Expression<Func<T, long>> id)
    {
        ArgumentNullException.ThrowIfNull(identidades);
        var parametro = Expression.Parameter(typeof(T), "x");
        var colunaDoCanal = new Substituicao(canal.Parameters[0], parametro).Visit(canal.Body);
        var colunaDoId = new Substituicao(id.Parameters[0], parametro).Visit(id.Body);
        Expression corpo = Expression.Constant(false);
        foreach (var identidade in identidades.Distinct())
        {
            // Os valores entram como parâmetros (closure), nunca como texto da consulta.
            var valor = new { identidade.Canal, identidade.IdDoUsuario };
            var par = Expression.AndAlso(
                Expression.Equal(colunaDoCanal, Expression.Property(Expression.Constant(valor), nameof(valor.Canal))),
                Expression.Equal(colunaDoId, Expression.Property(Expression.Constant(valor), nameof(valor.IdDoUsuario))));
            corpo = corpo is ConstantExpression { Value: false } ? par : Expression.OrElse(corpo, par);
        }
        return Expression.Lambda<Func<T, bool>>(corpo, parametro);
    }

    private sealed class Substituicao(ParameterExpression de, ParameterExpression para) : ExpressionVisitor
    {
        protected override Expression VisitParameter(ParameterExpression node) => node == de ? para : node;
    }
}
