using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;

namespace Beutl.Engine.SourceGenerators.Analyzers;

public sealed partial class MetadataCallbackPurityAnalyzer
{
    private static void FollowPropertyAccess(
        SyntaxNodeAnalysisContext context,
        SemanticModel model,
        SyntaxNode body,
        IPropertySymbol property,
        SyntaxNode reference,
        ExpressionSyntax access,
        int depth,
        Dictionary<ISymbol, int> walked,
        Action<SyntaxNode, string, ISymbol, string> report)
    {
        if (FollowReceiverCreation(context, model, body, reference, depth, walked, report)
            is not { } made)
        {
            return;
        }

        if (RunsGetter(access) && property.GetMethod is { } getter)
            FollowCall(context, RunsAsMade(made, getter), reference, "property", depth, walked, report);

        if (RunsSetter(access) && property.SetMethod is { } setter)
            FollowCall(context, RunsAsMade(made, setter), reference, "property", depth, walked, report);
    }

    /// <summary>The type the receiver was made as, or null where its making cannot be read.</summary>
    private static INamedTypeSymbol? FollowReceiverCreation(
        SyntaxNodeAnalysisContext context,
        SemanticModel model,
        SyntaxNode body,
        SyntaxNode reference,
        int depth,
        Dictionary<ISymbol, int> walked,
        Action<SyntaxNode, string, ISymbol, string> report)
        => FollowHeldCreation(
            context,
            GetReceiverCreation(context, model, reference),
            body,
            reference,
            depth,
            walked,
            report);

    /// <summary>The type <paramref name="value"/> was made as, or null where its making cannot be read.</summary>
    private static INamedTypeSymbol? FollowValueCreation(
        SyntaxNodeAnalysisContext context,
        SemanticModel model,
        SyntaxNode body,
        ExpressionSyntax value,
        SyntaxNode reference,
        int depth,
        Dictionary<ISymbol, int> walked,
        Action<SyntaxNode, string, ISymbol, string> report)
        => FollowHeldCreation(
            context,
            GetCreationHeldBy(context, model, value),
            body,
            reference,
            depth,
            walked,
            report);

    /// <summary>The type <paramref name="held"/> was made as, following the constructor that made it.</summary>
    private static INamedTypeSymbol? FollowHeldCreation(
        SyntaxNodeAnalysisContext context,
        (ExpressionSyntax Creation, SemanticModel Model, INamedTypeSymbol Made)? held,
        SyntaxNode body,
        SyntaxNode reference,
        int depth,
        Dictionary<ISymbol, int> walked,
        Action<SyntaxNode, string, ISymbol, string> report)
    {
        if (held is not { } made)
            return null;

        if (RunsWith(body, made.Creation)
            && made.Model.GetSymbolInfo(made.Creation, context.CancellationToken).Symbol
                is IMethodSymbol { MethodKind: MethodKind.Constructor } constructor)
        {
            FollowConstructor(context, constructor, reference, depth, walked, report);
        }

        return made.Made;
    }

    /// <summary>The member an instance made as <paramref name="made"/> runs.</summary>
    /// <remarks>
    /// A receiver whose making is readable carries an instance of exactly one type for its whole life, so
    /// a virtual member reached through a base declaration, and an interface member reached through the
    /// interface, both run a body the declaration the call bound to does not name - and that body, not the
    /// declaration, is what the callback answers with. A member nothing overrides, and one on a receiver
    /// whose making was not read, are already what runs and are handed back unchanged.
    /// </remarks>
    private static IMethodSymbol RunsAsMade(INamedTypeSymbol? made, IMethodSymbol member)
    {
        if (made is null)
            return member;

        if (member.ContainingType is { TypeKind: TypeKind.Interface })
            return RunsOn(made, member) ?? member;

        if (!member.IsVirtual && !member.IsAbstract && !member.IsOverride)
            return member;

        IMethodSymbol declaration = member.OriginalDefinition;

        for (INamedTypeSymbol? current = made; current is not null; current = current.BaseType)
        {
            foreach (ISymbol candidate in current.GetMembers(member.Name))
            {
                if (candidate is IMethodSymbol overriding && Overrides(overriding, declaration))
                    return overriding;
            }
        }

        return member;
    }

    private static bool Overrides(IMethodSymbol candidate, IMethodSymbol declaration)
    {
        for (IMethodSymbol? current = candidate; current is not null; current = current.OverriddenMethod)
        {
            if (SymbolEqualityComparer.Default.Equals(current.OriginalDefinition, declaration))
                return true;
        }

        return false;
    }

    private static bool RunsWith(SyntaxNode body, ExpressionSyntax expression)
        => expression.SyntaxTree == body.SyntaxTree && body.Span.Contains(expression.Span);

    private static (ExpressionSyntax Creation, SemanticModel Model, INamedTypeSymbol Made)?
        GetReceiverCreation(
            SyntaxNodeAnalysisContext context,
            SemanticModel model,
            SyntaxNode reference)
        => GetReceiver(reference) is { } receiver ? GetCreationHeldBy(context, model, receiver) : null;

    /// <summary>The creation the instance <paramref name="receiver"/> holds was made by.</summary>
    private static (ExpressionSyntax Creation, SemanticModel Model, INamedTypeSymbol Made)?
        GetCreationHeldBy(
            SyntaxNodeAnalysisContext context,
            SemanticModel model,
            ExpressionSyntax receiver)
    {
        ExpressionSyntax expression = StripParentheses(receiver);
        (ExpressionSyntax Creation, SemanticModel Model)? made =
            expression is BaseObjectCreationExpressionSyntax written
                ? (written, model)
                : GetHeldCreation(context, model, expression);

        if (made is not { } creation
            || creation.Model.GetTypeInfo(creation.Creation, context.CancellationToken).Type
                is not INamedTypeSymbol created)
        {
            return null;
        }

        return IsHeldBy(created, model.GetTypeInfo(receiver, context.CancellationToken).Type)
            ? (creation.Creation, creation.Model, created)
            : null;
    }

    /// <summary>Whether an instance made as <paramref name="created"/> is what the receiver holds.</summary>
    /// <remarks>
    /// A making that reaches a receiver of a base type or of an interface it implements is the instance
    /// that receiver holds, and the derived body is what a call on it runs. One that reaches a receiver of
    /// an unrelated type got there through a user-defined conversion, which hands back something else
    /// entirely and says nothing about what the receiver ends up holding.
    /// </remarks>
    private static bool IsHeldBy(INamedTypeSymbol created, ITypeSymbol? receiver)
    {
        if (receiver is null)
            return false;

        for (INamedTypeSymbol? current = created; current is not null; current = current.BaseType)
        {
            if (SymbolEqualityComparer.Default.Equals(current, receiver))
                return true;
        }

        foreach (INamedTypeSymbol implemented in created.AllInterfaces)
        {
            if (SymbolEqualityComparer.Default.Equals(implemented, receiver))
                return true;
        }

        return false;
    }

    private static (ExpressionSyntax Creation, SemanticModel Model)? GetHeldCreation(
        SyntaxNodeAnalysisContext context,
        SemanticModel model,
        ExpressionSyntax expression)
    {
        if (expression is not (IdentifierNameSyntax or MemberAccessExpressionSyntax))
            return null;

        ISymbol? symbol = model.GetSymbolInfo(expression, context.CancellationToken).Symbol;
        ExpressionSyntax? initializer = symbol switch
        {
            IFieldSymbol field when HoldsOneCreation(context, model, expression, field)
                => GetFieldInitializer(context, field),

            ILocalSymbol local => GetUnreassignedLocalInitializer(context, local),

            IPropertySymbol { SetMethod: null } property
                when ReachesMemberOnItsOwn(context, model, expression, property)
                => GetAliasedFieldInitializer(context, property),

            // A parameter, a settable field, a property that computes, a method group: each is a receiver
            // whose making this rule was not shown, and the walk stops at every one of them.
            _ => null,
        };

        if (initializer is null)
            return null;

        SemanticModel initializerModel = GetSemanticModel(context, initializer.SyntaxTree);
        ExpressionSyntax value = StripParentheses(initializer);
        return value is BaseObjectCreationExpressionSyntax ? (value, initializerModel) : null;
    }

    private static bool HoldsOneCreation(
        SyntaxNodeAnalysisContext context,
        SemanticModel model,
        ExpressionSyntax reference,
