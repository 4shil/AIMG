namespace Beutl.Extensibility;

public readonly struct ElementAddFailureId : IEquatable<ElementAddFailureId>
{
    private readonly string? _value;

    public ElementAddFailureId(string value)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(value);
        _value = value.Trim();
    }

    public string Value => _value ?? string.Empty;

    public bool Equals(ElementAddFailureId other)
        => StringComparer.Ordinal.Equals(Value, other.Value);

    public override bool Equals(object? obj)
        => obj is ElementAddFailureId other && Equals(other);
