using System.Linq.Expressions;

namespace MusicHoarder.Api.Sharing;

/// <summary>
/// Puts <paramref name="to"/> where an expression reads <paramref name="from"/>, so one lambda can be
/// inlined into another before EF Core translates it.
/// </summary>
internal sealed class ParameterReplacer(ParameterExpression from, Expression to) : ExpressionVisitor
{
    protected override Expression VisitParameter(ParameterExpression node) =>
        node == from ? to : base.VisitParameter(node);
}
