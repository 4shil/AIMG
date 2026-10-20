using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;

namespace Beutl.Engine.SourceGenerators.Analyzers;

public sealed partial class MetadataCallbackPurityAnalyzer
{
    private static void FollowWithExpression(
        SyntaxNodeAnalysisContext context,
        SemanticModel model,
        SyntaxNode body,
        WithExpressionSyntax with,
        int depth,
        Dictionary<ISymbol, int> walked,
        Action<SyntaxNode, string, ISymbol, string> report)
    {
        ITypeSymbol? copiedType = model.GetTypeInfo(with.Expression, context.CancellationToken).Type;
        INamedTypeSymbol? made = null;

        if (copiedType is INamedTypeSymbol { TypeKind: TypeKind.Class } copied)
        {
            // A record copies itself through a virtual clone, so the copy constructor that runs is the one
            // of the type the value was made as.
            made = FollowValueCreation(
                context,
                model,
                body,
                with.Expression,
                with,
                depth,
                walked,
                report);
            INamedTypeSymbol runs = made ?? copied;

            if (GetCopyConstructor(runs) is { } copy)
            {
                FollowCall(context, copy, with, "constructor", depth, walked, report);

                if (made is null && !copied.IsSealed && IsDeclaredInSource(copy))
                    report(with, "constructor", copy, OverridableWithoutAMaking);
            }
        }

        foreach (ExpressionSyntax assigned in with.Initializer.Expressions)
        {
            if (assigned is AssignmentExpressionSyntax { Left: { } target }
                && model.GetSymbolInfo(target, context.CancellationToken).Symbol
                    is IPropertySymbol { IsStatic: false, SetMethod: { } setter })
            {
                // The initializer assigns the clone, which is an instance of the type the value was made as,
                // so a virtual init accessor runs as that type overrides it.
                IMethodSymbol runs = RunsAsMade(made, setter);
                FollowCall(context, runs, target, "property", depth, walked, report);

                if (made is null)
                    ReportOverridable(target, copiedType, runs, "property", report);
            }
        }
    }

    private static IMethodSymbol? GetCopyConstructor(INamedTypeSymbol type)
        => type.InstanceConstructors.FirstOrDefault(
            constructor => constructor.Parameters.Length == 1
                           && SymbolEqualityComparer.Default.Equals(constructor.Parameters[0].Type, type));

    /// <summary>Follows the disposal a <c>using</c> scope runs when it ends.</summary>
    /// <remarks>
    /// A declaration form declares one local per resource and every one of them is disposed, so every one
    /// is followed. What the resource expression itself reads is not asked for here: that expression is a
    /// node of the body and the walk reaches it on its own.
    /// </remarks>
    private static void FollowDisposal(
        SyntaxNodeAnalysisContext context,
        SemanticModel model,
        SyntaxNode body,
        SyntaxNode scope,
        int depth,
        Dictionary<ISymbol, int> walked,
        Action<SyntaxNode, string, ISymbol, string> report)
    {
        VariableDeclarationSyntax? declaration;
        ExpressionSyntax? resource;
        bool asynchronous;

        switch (scope)
        {
            case UsingStatementSyntax statement:
                (declaration, resource) = (statement.Declaration, statement.Expression);
                asynchronous = !statement.AwaitKeyword.IsKind(SyntaxKind.None);
                break;

            case LocalDeclarationStatementSyntax local:
                (declaration, resource) = (local.Declaration, null);
                asynchronous = !local.AwaitKeyword.IsKind(SyntaxKind.None);
                break;

            default:
                return;
        }

        void Follow(ITypeSymbol? type, ExpressionSyntax? value)
        {
            if (type is null || GetDisposeMethod(context, type, asynchronous) is not { } dispose)
                return;

            INamedTypeSymbol? made = value is null
                ? null
                : FollowValueCreation(
                    context,
                    model,
                    body,
                    value,
                    scope,
                    depth,
                    walked,
                    report);

            // Resolved again on the made type rather than only mapped from the static one, because the made
            // type can reimplement the disposal interface with a body the static type's mapping never names.
            IMethodSymbol runs = made is null
                ? dispose
                : RunsAsMade(made, GetDisposeMethod(context, made, asynchronous) ?? dispose);
            FollowCall(context, runs, scope, "method", depth, walked, report);

            if (made is null)
            {
                bool throughInterface =
                    context.Compilation.GetTypeByMetadataName(
                        asynchronous ? AsyncDisposableTypeName : DisposableTypeName) is { } disposable
                    && type.AllInterfaces.Contains(disposable, SymbolEqualityComparer.Default);
                ReportOverridable(scope, type, runs, "method", report, throughInterface);
            }
        }

        if (declaration is not null)
        {
            foreach (VariableDeclaratorSyntax declarator in declaration.Variables)
            {
                if (model.GetDeclaredSymbol(declarator, context.CancellationToken) is ILocalSymbol declared)
                    Follow(declared.Type, declarator.Initializer?.Value);
            }
        }

        if (resource is not null)
            Follow(model.GetTypeInfo(resource, context.CancellationToken).Type, resource);

        if (asynchronous)
        {
            AwaitExpressionInfo info = scope switch
            {
                UsingStatementSyntax statement => model.GetAwaitExpressionInfo(statement),
                LocalDeclarationStatementSyntax local => model.GetAwaitExpressionInfo(local),
                _ => default,
            };
            ReportImplicitAwait(context, info, scope, "an await using", report);
        }
    }

    /// <summary>The disposal the compiler runs on a resource of <paramref name="type"/>.</summary>
    /// <remarks>
    /// Resolved as the compiler does: through <see cref="IDisposable"/> when implemented, which also finds an
    /// explicit implementation, and otherwise by name, as a <c>ref struct</c> declares it.
    /// </remarks>
    private static IMethodSymbol? GetDisposeMethod(
        SyntaxNodeAnalysisContext context,
        ITypeSymbol type,
        bool asynchronous)
    {
        if (type is INamedTypeSymbol named
            && named.OriginalDefinition.SpecialType == SpecialType.System_Nullable_T)
        {
            type = named.TypeArguments[0];
        }

        string name = asynchronous
            ? WellKnownMemberNames.DisposeAsyncMethodName
            : WellKnownMemberNames.DisposeMethodName;

        string disposableName = asynchronous ? AsyncDisposableTypeName : DisposableTypeName;

        if (context.Compilation.GetTypeByMetadataName(disposableName) is { } disposable
            && disposable.GetMembers(name).FirstOrDefault() is { } declared
            && type.FindImplementationForInterfaceMember(declared) is IMethodSymbol implementation)
        {
            return implementation;
        }

        foreach (ISymbol member in type.GetMembers(name))
        {
            if (member is IMethodSymbol { IsStatic: false, Parameters.Length: 0 } pattern)
                return pattern;
        }

        return null;
    }

    private const string DisposableTypeName = "System.IDisposable";

    private const string AsyncDisposableTypeName = "System.IAsyncDisposable";

    /// <summary>Follows the method a collection expression is built through.</summary>
    /// <remarks>
    /// That method is the <c>[CollectionBuilder]</c> builder for a builder type and the collection type's
    /// own constructor otherwise, so both kinds are dispatched here; an array, a span and a type parameter
    /// are built by the compiler itself and carry no method to follow.
    /// </remarks>
    private static void FollowCollectionConstruction(
        SyntaxNodeAnalysisContext context,
        SemanticModel model,
        CollectionExpressionSyntax collection,
        int depth,
        Dictionary<ISymbol, int> walked,
        Action<SyntaxNode, string, ISymbol, string> report)
    {
        if (model.GetOperation(collection, context.CancellationToken)
            is not ICollectionExpressionOperation { ConstructMethod: { } construct })
        {
            return;
        }

        if (construct.MethodKind == MethodKind.Constructor)
        {
            FollowConstructor(context, construct, collection, depth, walked, report);
            return;
        }

        FollowCall(
            context,
            construct,
            collection,
            DescribeCallKind(construct),
            depth,
            walked,
            report);
    }

    /// <summary>Follows the handler an interpolated string is filled through.</summary>
    /// <remarks>
    /// Only a handler declared in this compilation has a body to read. Its constructor and appends are the
    /// ones the binder chose.
    /// </remarks>
    private static void FollowInterpolatedStringHandler(
        SyntaxNodeAnalysisContext context,
        SemanticModel model,
        InterpolatedStringExpressionSyntax interpolated,
        int depth,
        Dictionary<ISymbol, int> walked,
        Action<SyntaxNode, string, ISymbol, string> report)
    {
        IOperation? operation = model.GetOperation(interpolated, context.CancellationToken);

        // The handler creation, the conversion to it and the string it fills all carry this same syntax,
        // so which of the three the model answers with is not fixed.
        while (operation?.Parent is { } outer && outer.Syntax == interpolated)
            operation = outer;

        while (operation is IConversionOperation or IParenthesizedOperation)
        {
            operation = operation is IConversionOperation conversion
                ? conversion.Operand
                : ((IParenthesizedOperation)operation).Operand;
        }

        if (operation is not IInterpolatedStringHandlerCreationOperation creation)
            return;

        if (creation.HandlerCreation is IObjectCreationOperation { Constructor: { } constructor })
            FollowConstructor(context, constructor, interpolated, depth, walked, report);

        foreach (IOperation part in creation.Descendants())
        {
            if (part is not IInterpolatedStringAppendOperation
                { AppendCall: IInvocationOperation { TargetMethod: { } appended } })
            {
                continue;
            }

            FollowCall(
                context,
                appended,
                interpolated,
                DescribeCallKind(appended),
                depth,
                walked,
                report);
        }
    }

    /// <summary>Follows the query-pattern operators a query expression is rewritten into.</summary>
