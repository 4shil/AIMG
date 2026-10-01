namespace Beutl;

public class ExpressionContext : EvaluationContext
{
    private readonly HashSet<IProperty> _evaluationStack;

    public ExpressionContext(MediaTime time, IProperty currentProperty, PropertyLookup propertyLookup)
        : this(time, currentProperty, propertyLookup, [])
    {
    }

    private ExpressionContext(MediaTime time, IProperty currentProperty, PropertyLookup propertyLookup,
        HashSet<IProperty> evaluationStack) : base(time)
    {
        CurrentProperty = currentProperty;
        PropertyLookup = propertyLookup;
        _evaluationStack = evaluationStack;
    }
