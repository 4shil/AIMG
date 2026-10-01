using System.Runtime.CompilerServices;

namespace Beutl;

// https://github.com/AvaloniaUI/Avalonia/blob/7d10558995ed298c7fd475505b8c9eb077896ba0/src/Avalonia.Base/EnumExtensions.cs#L9
/// <summary>
/// Provides extension methods for enums.
/// </summary>
public static class EnumExtensions
{

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static unsafe bool HasAnyFlag<T>(this T value, T flags) where T : unmanaged, Enum
    {
