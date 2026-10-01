using System.Collections.Frozen;
using System.Globalization;

namespace Beutl;

// Persisted in settings.json (ViewConfig.Theme), so these ids never change; extensions pick their own. In Beutl.Core
// because settings normalization (Configuration) and theme registration (Extensibility) must agree on them.
public static class BuiltinThemeIds
{
    public const string Light = "light";
    public const string Dark = "dark";
    public const string HighContrast = "highcontrast";
    public const string System = "system";

    // Frozen rather than a HashSet behind IReadOnlySet: this gates ThemeRegistry's reserved-id
    // enforcement, so a caller must not be able to downcast and mutate it.
    public static FrozenSet<string> All { get; } =
        FrozenSet.ToFrozenSet([Light, Dark, HighContrast, System], StringComparer.Ordinal);

    /// <summary>
    /// The built-in id a legacy &lt;2.0 <c>ViewTheme</c> value names, or null for 1 (the pre-2.0 default: the user
    /// never chose) and values outside 0-3. The caller picks the fallback, an app-layer id that
    /// <see cref="IsReserved"/> must not reserve.
    /// </summary>
