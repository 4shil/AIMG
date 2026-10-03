using System.Collections.Immutable;

using Microsoft.CodeAnalysis;

namespace Beutl.Engine.SourceGenerators.Models;

// A CoreObject that is not an EngineObject gets only its property scan, and only when it declares properties.
public readonly record struct ClassInfo(
    INamedTypeSymbol Symbol,
    bool IsPartial,
    bool IsEngineObject,
    INamedTypeSymbol? BaseResourceOwner,
    ImmutableArray<ValuePropertyInfo> ValueProperties,
    ImmutableArray<ObjectPropertyInfo> ObjectProperties,
