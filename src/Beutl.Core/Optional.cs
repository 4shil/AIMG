namespace Beutl;

public readonly struct Optional<T>(T value) : IEquatable<Optional<T>>, IOptional
{
    public bool HasValue { get; } = true;

    public T Value => HasValue ? value : throw new InvalidOperationException("Optional has no value.");

    public override bool Equals(object? obj)
    {
        return obj is Optional<T> o && this == o;
    }

    public bool Equals(Optional<T> other)
    {
        return this == other;
    }

    public override int GetHashCode()
    {
        return HasValue ? value?.GetHashCode() ?? 0 : 0;
    }

    public Optional<object?> ToObject()
    {
        return HasValue ? new Optional<object?>(value) : default;
    }

    public override string ToString()
    {
        return HasValue ? value?.ToString() ?? "(null)" : "(empty)";
    }

    public T? GetValueOrDefault()
    {
        return HasValue ? value : default;
    }

    public T? GetValueOrDefault(T defaultValue)
    {
        return HasValue ? value : defaultValue;
    }

    public TResult? GetValueOrDefault<TResult>()
    {
        return HasValue ?
            value is TResult result ? result : default
            : default;
    }

    public TResult? GetValueOrDefault<TResult>(TResult defaultValue)
    {
        return HasValue ?
            value is TResult result ? result : default
