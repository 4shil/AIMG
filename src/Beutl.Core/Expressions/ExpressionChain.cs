
namespace Beutl;

// A property's expression slot holds at most a node-port expression over a user expression over keyframes, each
// keeping the one below it as its Replaced.
internal static class ExpressionChain
{
    public static IExpression? FindKeyFrames(IExpression? chain)
    {
        for (IExpression? expression = chain; expression != null; expression = expression.Replaced)
        {
            if (expression is IKeyFrameExpression) return expression;
        }
