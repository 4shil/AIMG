using System.Collections.Immutable;
using Beutl.ProjectSystem;

namespace Beutl.Extensibility;

/// <summary>
/// Opaque, handler-owned state produced during preflight and consumed during materialization.
/// Returning it through <see cref="ElementSourcePreflightResult.Ready"/> transfers lease ownership
/// to the host, which asynchronously disposes it exactly once after the whole batch finishes,
/// including validation, cancellation, persistence, and rollback failures.
/// </summary>
public interface IElementSourcePreflight : IAsyncDisposable
{
}

public sealed record ElementSourcePreflightContext(
    Scene Scene,
    ElementDescription Description);

public sealed class ElementSourcePreflightResult
{
    private ElementSourcePreflightResult(
        IElementSourcePreflight? preflight,
        IReadOnlyList<int> targetLayers,
        ElementAddFailure? failure)
    {
        Preflight = preflight;
        TargetLayers = targetLayers;
        Failure = failure;
    }

    public bool IsSuccess => Failure is null;

    public IElementSourcePreflight? Preflight { get; }

    public IReadOnlyList<int> TargetLayers { get; }

    public ElementAddFailure? Failure { get; }

    public static ElementSourcePreflightResult Ready(
        IElementSourcePreflight preflight,
        IEnumerable<int> targetLayers)
    {
        ArgumentNullException.ThrowIfNull(preflight);
        ArgumentNullException.ThrowIfNull(targetLayers);
        int[] layers = targetLayers.Distinct().ToArray();
        if (layers.Length == 0)
            throw new ArgumentException("Preflight must reserve at least one target layer.", nameof(targetLayers));

        return new ElementSourcePreflightResult(preflight, Array.AsReadOnly(layers), null);
    }

    public static ElementSourcePreflightResult Rejected(ElementAddFailure failure)
    {
        ArgumentNullException.ThrowIfNull(failure);
        return new ElementSourcePreflightResult(null, Array.Empty<int>(), failure);
    }
}

public sealed record ElementSourceMaterializationContext(
    Scene Scene,
    ElementDescription Description);

public sealed class ElementMaterializationResource : IAsyncDisposable
{
    private Func<ValueTask>? _disposeAsync;

    private ElementMaterializationResource(Func<ValueTask> disposeAsync)
    {
        _disposeAsync = disposeAsync;
    }

    public static ElementMaterializationResource Temporary(IDisposable resource)
    {
