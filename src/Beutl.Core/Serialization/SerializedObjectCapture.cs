namespace Beutl.Serialization;

// Records actual serialized identities, including objects reached through custom converters.
internal sealed class SerializedObjectCapture : IDisposable
{
    [ThreadStatic]
    private static SerializedObjectCapture? t_current;
    private readonly SerializedObjectCapture? _parent = t_current;
    private readonly HashSet<CoreObject> _objects = new(ReferenceEqualityComparer.Instance);
    private HashSet<IFallback>? _fallbacks;
    private bool _disposed;

