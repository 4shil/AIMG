using System.Diagnostics.CodeAnalysis;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using Avalonia.Input;
using Beutl.Collections;
using Beutl.Configuration;
using Beutl.Extensibility;
using Beutl.Language;
using Beutl.Logging;
using Beutl.Services;
using Microsoft.Extensions.Logging;

namespace Beutl.Api.Services;

public record ContextCommandEntry(
    Type ExtensionType,
    ContextCommandDefinition Definition,
    CoreList<ContextCommandParsedKeyGesture> KeyGestures);

public record ContextCommandParsedKeyGesture(KeyGesture? KeyGesture, OSPlatform Platform);

public class ContextCommandManager : IBeutlApiResource
{
    private readonly ILogger _logger = Log.CreateLogger<ContextCommandManager>();
    // Replaced whole on each registration and never changed, so a reader on another thread keeps what it started with.
    // A copy of a Dictionary, unlike an ImmutableDictionary, lists the extensions in the order they registered.
    private volatile Dictionary<Type, ContextCommandEntry[]> _entries = new();
    private readonly Lock _registration = new();
    private readonly ContextCommandSettingsStore _settingsStore;
    private readonly INotificationService _notifications;

    internal ContextCommandManager(ContextCommandSettingsStore settingsStore, INotificationService notifications)
    {
        _settingsStore = settingsStore;
        _notifications = notifications;
    }

    /// <summary>
    /// Raised on the thread that made the change, after commands are registered or unregistered or a gesture is assigned,
    /// so that what shows the gestures, such as a menu built before the commands were known, can show them again.
    /// </summary>
    internal event EventHandler? GesturesChanged;

    public void Register(Extension extension)
    {
        if (extension is IContextCommandSource source)
            Register(extension.GetType(), source.ContextCommands);
    }

    private void Register(Type extensionType, IEnumerable<ContextCommandDefinition> commands)
    {
        var definitions = commands.Select(def
                => new ContextCommandEntry(
                    extensionType,
                    def,
                    new(DefaultGestures(def))))
            .ToArray();

        Restore(definitions);

        lock (_registration)
        {
            _entries = new Dictionary<Type, ContextCommandEntry[]>(_entries) { [extensionType] = definitions };
        }

        GesturesChanged?.Invoke(this, EventArgs.Empty);
    }

    // The gestures the definition declares, before the saved ones apply.
    private IEnumerable<ContextCommandParsedKeyGesture> DefaultGestures(ContextCommandDefinition definition)
        => definition.KeyGestures?.Select(ParseKeyGesture).Where(i => i != null!) ?? [];

    // A gesture without a platform yields null, which DefaultGestures filters out.
    private ContextCommandParsedKeyGesture ParseKeyGesture(ContextCommandKeyGesture g)
    {
        if (!g.Platform.HasValue)
        {
            _logger.LogWarning("Key gesture platform is not specified: {KeyGesture}", g.KeyGesture);
            return null!;
        }

        try
        {
            return new ContextCommandParsedKeyGesture(
                g.KeyGesture == null ? null : KeyGesture.Parse(g.KeyGesture), g.Platform.Value);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to parse key gesture: {KeyGesture}", g.KeyGesture);
            return new ContextCommandParsedKeyGesture(null, g.Platform.Value);
        }
    }

    public void Unregister(Extension extension)
    {
        lock (_registration)
        {
            var remaining = new Dictionary<Type, ContextCommandEntry[]>(_entries);
            if (!remaining.Remove(extension.GetType()))
                return;

            _entries = remaining;
        }

        GesturesChanged?.Invoke(this, EventArgs.Empty);
    }

    public IEnumerable<ContextCommandEntry> GetDefinitions(Type type)
    {
        return _entries.GetValueOrDefault(type) ?? [];
    }

    public IEnumerable<ContextCommandEntry> GetDefinitions<T>()
    {
        return GetDefinitions(typeof(T));
    }

    public IEnumerable<ContextCommandEntry> GetDefinitions()
    {
        return _entries.Values.SelectMany(i => i);
    }

    /// <summary>
    /// Rebind one gesture slot of a command. <paramref name="gestureIndex"/> addresses the
    /// N-th gesture of <paramref name="platform"/> (a command may bind several, e.g. V and
    /// Escape); only that slot changes, so remapping one binding cannot destroy the others.
    /// </summary>
    public void ChangeKeyGesture(ContextCommandEntry entry, KeyGesture? keyGesture, OSPlatform platform, int gestureIndex = 0)
    {
        int seen = 0;
        bool changed = false;
        for (int i = 0; i < entry.KeyGestures.Count; i++)
        {
            var gesture = entry.KeyGestures[i];
            if (gesture.Platform != platform) continue;

            if (seen == gestureIndex)
            {
                entry.KeyGestures[i] = gesture with { KeyGesture = keyGesture };
                changed = true;
                break;
            }

            seen++;
        }

        // When no slot matched, appending is only valid at the next free slot
        // (gestureIndex == existing count). A larger index would silently create a slot the
        // UI never presented — and persist it through Save — so treat it as a caller bug.
        if (!changed)
        {
            if (gestureIndex != seen)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(gestureIndex), gestureIndex,
                    $"The platform '{platform}' has {seen} gesture slot(s); only an existing slot or the next free slot can be assigned.");
            }

            entry.KeyGestures.Add(new ContextCommandParsedKeyGesture(keyGesture, platform));
        }

        // Persist the whole per-platform list: with multiple gestures per platform a single
        // (name, platform) → gesture record cannot round-trip the untouched slots.
        _settingsStore.Save(
            entry.Definition.Id,
            entry.KeyGestures.Where(g => g.Platform == platform).Select(g => g.KeyGesture).ToArray(),
            platform);
        GesturesChanged?.Invoke(this, EventArgs.Empty);
    }

    internal bool HasCustomKeyGestures(ContextCommandEntry entry, OSPlatform platform)
        => _settingsStore.Contains(entry.Definition.Id, platform);

    internal void ResetKeyGestures(ContextCommandEntry entry, OSPlatform platform)
    {
        if (!_settingsStore.Clear(entry.Definition.Id, platform)) return;

        entry.KeyGestures.RemoveAll(entry.KeyGestures.Where(gesture => gesture.Platform == platform).ToArray());
        if (entry.Definition.KeyGestures is { } defaults)
        {
            entry.KeyGestures.AddRange(defaults.Where(gesture => gesture.Platform == platform).Select(ParseKeyGesture));
        }
        GesturesChanged?.Invoke(this, EventArgs.Empty);
    }

    internal ContextCommandSettingsStore SettingsStore => _settingsStore;

    /// <summary>
    /// Applies the saved gestures again to every registered command, after settings sync replaced the saved gestures
    /// with another environment's. They are otherwise read only when a command registers.
    /// </summary>
    internal void ReapplySavedGestures()
    {
        bool changed = false;
        foreach (ContextCommandEntry[] entries in _entries.Values)
        {
            foreach (ContextCommandEntry entry in entries)
            {
                var gestures = new List<ContextCommandParsedKeyGesture>(DefaultGestures(entry.Definition));
                ApplySaved(gestures, entry.Definition.Id);
                if (entry.KeyGestures.SequenceEqual(gestures))
                    continue;

                entry.KeyGestures.Replace(gestures);
                changed = true;
            }
        }

        if (changed)
            GesturesChanged?.Invoke(this, EventArgs.Empty);
    }

    private void Restore(ContextCommandEntry[] entries)
    {
        foreach (ContextCommandEntry entry in entries)
            ApplySaved(entry.KeyGestures, entry.Definition.Id);
    }

    private void ApplySaved(IList<ContextCommandParsedKeyGesture> slots, string id)
    {
        foreach ((OSPlatform platform, IReadOnlyList<KeyGesture?> gestures) in _settingsStore.Restore(id))
        {
            // Overwrite the default gestures slot-by-slot with the persisted list; slots
            // beyond a shorter persisted list keep their defaults.
            int seen = 0;
            for (int index = 0; index < slots.Count && seen < gestures.Count; index++)
            {
                if (slots[index].Platform != platform) continue;

                slots[index] = new ContextCommandParsedKeyGesture(gestures[seen], platform);
                seen++;
            }

            // Slots the defaults do not have are appended
            for (; seen < gestures.Count; seen++)
            {
                slots.Add(new ContextCommandParsedKeyGesture(gestures[seen], platform));
            }
        }
    }

    public void Attach(InputElement element, ViewExtension extension)
    {
        if (_entries.ContainsKey(extension.GetType()))
            AttachRegistered(element, extension);
    }

    public void Attach(InputElement element, ToolWindowExtension extension)
    {
        if (_entries.TryGetValue(extension.GetType(), out var entries) && entries.Length > 0)
            AttachRegistered(element, extension);
    }

    private void AttachRegistered(InputElement element, Extension extension)
    {
        element.Focusable = true;
        element.KeyDown += (sender, args) =>
        {
            if (sender is InputElement { DataContext: { } context })
                HandleKeyDown(extension, context, args);
        };
    }

    /// <summary>
    /// Runs the first of <paramref name="extension"/>'s commands that the key matches on <paramref name="context"/>,
    /// as for a key that reaches an attached element.
    /// </summary>
    /// <remarks>A command that runs marks the key handled before it awaits anything, so a key that none took can be
    /// passed on right after this returns.</remarks>
    internal void HandleKeyDown(Extension extension, object context, KeyEventArgs args)
    {
        if (_entries.TryGetValue(extension.GetType(), out var entries))
            _ = HandleKeyDownAsync(extension, context, args, entries, _logger, _notifications);
    }

    private static Task HandleKeyDownAsync(
        Extension extension, object context, KeyEventArgs args, ContextCommandEntry[] entries, ILogger logger,
        INotificationService hostNotifications)
    {
        var notifications = ExtensionGuard.FindNotifications(context) ?? hostNotifications;
        return ExecuteSafelyAsync(
            () => ExtensionGuard.CallAsync(extension, notifications, () => DispatchAsync(context, args, entries)),
            logger, notifications);
    }

    internal static async Task ExecuteSafelyAsync(Func<Task> execute, ILogger logger, INotificationService notifications)
    {
        try
        {
            await execute();
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "A context command failed at the input event boundary.");
            notifications.ShowError(
                MessageStrings.UnexpectedError,
                MessageStrings.OperationFailed);
        }
    }

    private static async Task DispatchAsync(
        object context,
        KeyEventArgs args,
        ContextCommandEntry[] entries)
    {
        foreach (ContextCommandEntry entry in entries)
        {
            // A key saved before the keymap stopped listing such a command must not be taken by it.
            if (!entry.Definition.RunsFromKeys || !Matches(entry, args))
                continue;

            var execution = new ContextCommandExecution(entry.Definition.Id) { KeyEventArgs = args };
            if (!entry.Definition.CanRun(context, execution))
                continue;

            // A command that runs uses the key; its handler can give it back.
            args.Handled = true;
            await entry.Definition.RunAsync(context, execution);
            return;
        }
    }

    // The platform whose key gestures apply here, and whose file manager opens files. Any OS other than Windows and
    // macOS takes Linux's, as a desktop whose shortcuts use Ctrl.
    internal static OSPlatform CurrentPlatform { get; } =
        OperatingSystem.IsWindows() ? OSPlatform.Windows
        : OperatingSystem.IsMacOS() ? OSPlatform.OSX
        : OSPlatform.Linux;

    // The entry's gestures on this platform, in their order.
    internal static IEnumerable<KeyGesture?> CurrentGestures(ContextCommandEntry entry)
        => entry.KeyGestures.Where(gesture => gesture.Platform == CurrentPlatform).Select(gesture => gesture.KeyGesture);

    // Whether the key is one of the entry's gestures on this platform, as dispatch decides it.
    internal static bool Matches(ContextCommandEntry entry, KeyEventArgs args)
        => CurrentGestures(entry).Any(gesture => gesture?.Matches(args) == true);
}

internal sealed class ContextCommandSettingsStore : IBeutlApiResource
{
