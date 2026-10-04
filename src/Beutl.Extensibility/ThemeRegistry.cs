using Beutl.Logging;

using Microsoft.Extensions.Logging;

namespace Beutl.Extensibility;

// Static registry of ThemeDescriptor instances. Registration is keyed on the descriptor instance: only the
// instance that registered an id may Unregister it.
public static class ThemeRegistry
{
    private static readonly ILogger s_logger = Log.CreateLogger(nameof(ThemeRegistry));
    private static readonly Dictionary<string, (ThemeDescriptor Descriptor, ThemeExtension? Extension)> s_themes = [];
    private static readonly object s_lock = new();

    /// <summary>
    /// Raised after the set of registered themes changes. The host re-applies the current theme so
    /// an extension that registers/unregisters a theme is reflected live. Fired outside the internal
    /// lock, so a handler may safely re-enter <see cref="Enumerate"/>/<see cref="Resolve"/>.
    /// </summary>
    public static event EventHandler? Changed;

    public static void Register(ThemeDescriptor descriptor, ThemeExtension? extension = null)
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        if (descriptor.IsSystemFollowing && descriptor.ResourceUri != null)
        {
            throw new ArgumentException(
                "A system-following theme cannot specify ResourceUri: the host applies the OS-resolved variant and cannot honor per-variant resources.",
                nameof(descriptor));
        }

        // Checked against the reserved-id rule rather than what is currently registered, so the
        // outcome does not depend on whether the host has seeded the built-ins yet: extensions load
        // on background threads and can reach this before ThemeService.Start does.
        if (extension != null && BuiltinThemeIds.IsReserved(descriptor.Id))
        {
            throw new ArgumentException(
                $"Theme id '{descriptor.Id}' is reserved for a built-in theme and cannot be registered by an extension. Choose an id unique to the extension.",
                nameof(descriptor));
        }

        lock (s_lock)
        {
            s_themes[descriptor.Id] = (descriptor, extension);
        }

        RaiseChanged();
    }

    /// <summary>
    /// Removes <paramref name="descriptor"/> only when it is still the instance registered under its
