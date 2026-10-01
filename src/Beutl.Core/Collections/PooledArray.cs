using System.Buffers;
using System.Collections;

namespace Beutl.Collections;

public struct PooledArray<T> : IDisposable, IEnumerable<T>
{
    internal readonly T[] _array;

    public PooledArray(int length)
    {
        _array = ArrayPool<T>.Shared.Rent(length);
        Length = length;
        IsDisposed = false;
    }

    public int Length { get; }

    public bool IsDisposed { get; private set; }

    public Span<T> Span
    {
        get
        {
            ThrowIfDisposed();
            return _array.AsSpan(0, Length);
        }
    }

    public T[] Array
    {
        get
        {
            ThrowIfDisposed();
            return _array;
        }
    }

    public ref T this[int index]
    {
        get
        {
            ThrowIfDisposed();
