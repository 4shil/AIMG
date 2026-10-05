using Beutl.Logging;
using Microsoft.Extensions.Logging;

namespace Beutl;

// Keep the expression and its diagnostics together so in-flight evaluations cannot
// change the error or logging state of a later assignment.
internal sealed class ExpressionEvaluationState<T>(IExpression<T> expression)
{
    private string? _error;
    private int _reported;

    public IExpression<T> Expression { get; } = expression;

    public string? Error => Volatile.Read(ref _error);

    // A property already being evaluated in the context is in a cycle, so it gives its default value.
    public bool TryEvaluate<TProperty>(
        TProperty property, EvaluationContext context, CoreObject? owner, string? name,
        ref PropertyLookup? lookup, Func<TProperty, T, T> coerce, out T value)
        where TProperty : class, IProperty<T>
    {
        lookup ??= new PropertyLookup(
            (owner as IHierarchical)?.FindHierarchicalRoot() as ICoreObject ?? BeutlApplication.Current,
            owner as IHierarchical);

        ExpressionContext expressionContext;
        if (context is ExpressionContext ec)
        {
            if (ec.IsEvaluating(property))
            {
                value = property.DefaultValue;
                return true;
            }

            expressionContext = ec;
        }
        else
        {
            expressionContext = new ExpressionContext(context.Time, property, lookup)
            {
                PreviewTimeRange = context.PreviewTimeRange
            };
        }

        IProperty previousProperty = expressionContext.CurrentProperty;
        expressionContext.CurrentProperty = property;
        expressionContext.BeginEvaluation(property);
        try
        {
            T result = RequireFinite(Expression.Evaluate(expressionContext));
            ClearError();
            value = coerce(property, result);
            return true;
        }
        catch (ExpressionException ex)
        {
            ReportFailure(name, owner, ex);
            value = default!;
            return false;
        }
        finally
