using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;

namespace Beutl.Engine.SourceGenerators.Analyzers;

public sealed partial class MetadataCallbackPurityAnalyzer
{
    private static void FollowUnnamedInvocation(
        SyntaxNodeAnalysisContext context,
        SemanticModel model,
        SyntaxNode body,
        SyntaxNode node,
        int depth,
        Dictionary<ISymbol, int> walked,
        Action<SyntaxNode, string, ISymbol, string> report)
    {
        // These constructs run members this rule does not follow. A member with a body here could read
        // anything, so the walk says it did not look rather than letting silence stand for a verdict.
        if (ReportUnfollowedConstruct(context, model, node, depth, walked, report))
            return;

        // An indexer is spelled as brackets around an argument, so the name loop never sees it, and the
        // accessor it runs is a body like any other.
        if (node is ExpressionSyntax element
            && element is ElementAccessExpressionSyntax or ImplicitElementAccessSyntax)
        {
            if (model.GetSymbolInfo(element, context.CancellationToken).Symbol
                is IPropertySymbol { IsStatic: false } indexer)
            {
                FollowPropertyAccess(context, model, body, indexer, element, element, depth, walked, report);
            }

            return;
        }

        if (node is InitializerExpressionSyntax { Parent: BaseObjectCreationExpressionSyntax } elements
            && elements.IsKind(SyntaxKind.CollectionInitializerExpression))
        {
            foreach (ExpressionSyntax added in elements.Expressions)
            {
                if (model.GetCollectionInitializerSymbolInfo(added, context.CancellationToken).Symbol
                    is IMethodSymbol add)
                {
                    FollowCall(
                        context,
                        add,
                        added,
                        DescribeCallKind(add),
                        depth,
                        walked,
                        report);
                }
            }

            return;
        }

        if (node is WithExpressionSyntax with)
        {
            FollowWithExpression(context, model, body, with, depth, walked, report);
            return;
        }

        // A deconstruction spells its Deconstruct nowhere and binds to nothing, so the method is asked for
        // by GetDeconstructionInfo rather than found, exactly as an implicit conversion is.
        if (node is AssignmentExpressionSyntax { Left: TupleExpressionSyntax or DeclarationExpressionSyntax }
                deconstruction
            && deconstruction.IsKind(SyntaxKind.SimpleAssignmentExpression))
        {
            FollowDeconstruction(
                context,
                model,
                body,
                model.GetDeconstructionInfo(deconstruction),
                deconstruction.Right,
                model.GetTypeInfo(deconstruction.Right, context.CancellationToken).Type,
                node,
                depth,
                walked,
                report);
            return;
        }

        // A foreach spells none of the methods it runs: the loop asks the sequence for an enumerator and
        // advances, reads and disposes it on its own. Only the deconstructing form names anything at all -
        // the Deconstruct it runs on each element - and that is a separate question from the iteration.
        if (node is CommonForEachStatementSyntax loop)
        {
            FollowIteration(context, model, body, loop, depth, walked, report);

            if (loop is ForEachVariableStatementSyntax deconstructing)
            {
                FollowDeconstruction(
                    context,
                    model,
                    body,
                    model.GetDeconstructionInfo(deconstructing),
                    null,
                    model.GetForEachStatementInfo(deconstructing).ElementType,
                    node,
                    depth,
                    walked,
                    report);
            }

            return;
        }

        // A using scope names no method at all: the compiler picks Dispose off the resource's own type and
        // runs it where the scope ends. Only the disposal is asked for here - the resource expression is a
        // node of the body like any other and is walked as one.
        if (node is UsingStatementSyntax
            or LocalDeclarationStatementSyntax { UsingKeyword.RawKind: (int)SyntaxKind.UsingKeyword })
        {
            FollowDisposal(context, model, body, node, depth, walked, report);
            return;
        }

        // A collection expression spells its construction nowhere either: the elements are written and the
        // method that turns them into the collection is chosen from the type the expression is used as.
        if (node is CollectionExpressionSyntax collection)
        {
            FollowCollectionConstruction(context, model, collection, depth, walked, report);
            return;
        }

        // An interpolated string used as a handler spells nothing it runs either: the compiler makes the
        // handler and appends the string's own parts to it, choosing both off the type it is used as.
        if (node is InterpolatedStringExpressionSyntax interpolated)
        {
            FollowInterpolatedStringHandler(context, model, interpolated, depth, walked, report);
            return;
        }

        // The whole query is read at once because only its first call runs on a receiver the source names.
        if (node is QueryExpressionSyntax query)
        {
            FollowQuery(context, model, body, query, depth, walked, report);
            return;
        }

        if (node is not (BaseObjectCreationExpressionSyntax or ConstructorInitializerSyntax
            or PrimaryConstructorBaseTypeSyntax or CastExpressionSyntax or BinaryExpressionSyntax
            or PrefixUnaryExpressionSyntax or PostfixUnaryExpressionSyntax or AssignmentExpressionSyntax))
        {
            return;
        }

        if (model.GetSymbolInfo(node, context.CancellationToken).Symbol is not IMethodSymbol invoked)
            return;

        switch (invoked.MethodKind)
        {
            case MethodKind.Constructor:
                FollowConstructor(context, invoked, node, depth, walked, report);
                break;

            // A built-in operator has no body anywhere and lands in FollowCall's no-source case; naming the
            // user-defined kinds here says which ones the walk is actually for.
            case MethodKind.UserDefinedOperator or MethodKind.Conversion:
                FollowCall(context, invoked, node, "static method", depth, walked, report);
                break;
        }
    }

    /// <summary>
    /// Reports the members a construct runs without naming them, where this rule does not follow that
    /// construct, and says whether <paramref name="node"/> was one.
    /// </summary>
    private static bool ReportUnfollowedConstruct(
        SyntaxNodeAnalysisContext context,
        SemanticModel model,
        SyntaxNode node,
        int depth,
        Dictionary<ISymbol, int> walked,
        Action<SyntaxNode, string, ISymbol, string> report)
    {
        void Report(ISymbol? member, string construct) => ReportUnfollowedMember(node, member, construct, report);

        switch (node)
        {
            case ListPatternSyntax list
                when model.GetOperation(list, context.CancellationToken) is IListPatternOperation pattern:
                Report(pattern.LengthSymbol, "a list pattern");

                // Only an element pattern reads through the indexer; [], [..] and [_, ..] test the length alone.
                if (list.Patterns.Any(static element => element is not (SlicePatternSyntax or DiscardPatternSyntax)))
                    Report(pattern.IndexerSymbol, "a list pattern");

                return true;

            case SlicePatternSyntax slice
                when model.GetOperation(slice, context.CancellationToken) is ISlicePatternOperation pattern:
                Report(pattern.SliceSymbol, "a slice pattern");
                return true;

            case RecursivePatternSyntax { PositionalPatternClause: not null } positional
                when model.GetOperation(positional, context.CancellationToken)
                    is IRecursivePatternOperation pattern:
                if (pattern.DeconstructSymbol is IMethodSymbol { IsImplicitlyDeclared: true } generated)
                {
                    // A value of a sealed type matched against a base record's pattern is still exactly
                    // that type, so its own getters are the ones the generated body dispatches to.
                    INamedTypeSymbol? exact = pattern.InputType is INamedTypeSymbol { IsSealed: true } input
                                              && IsHeldBy(input, pattern.NarrowedType)
                        ? input
                        : null;
                    FollowGeneratedDeconstruct(
                        context,
                        generated,
                        exact,
                        exact ?? pattern.NarrowedType,
                        node,
                        depth,
                        walked,
                        report);
                }
                else
                    Report(pattern.DeconstructSymbol, "a positional pattern");
