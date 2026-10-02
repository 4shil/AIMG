namespace Beutl.RuntimeComponents;

/// <summary>When Beutl installs a <see cref="RuntimeComponent"/> without being asked to.</summary>
public enum RuntimeComponentAutoInstall
{
    /// <summary>Only the user installs it.</summary>
    Never,

    /// <summary>When something needs it and asks for it with <see cref="RuntimeComponentInstaller.Start"/>.</summary>
    WhenNeeded,

    /// <summary>When Beutl starts, or loads the extension that needs it, unless the user uninstalled it.</summary>
    AtStartup,
}

/// <summary>What open editors do again once a <see cref="RuntimeComponent"/> is installed.</summary>
public enum RuntimeComponentRefresh
{
    /// <summary>Nothing: no frame depends on it.</summary>
    None,

    /// <summary>They draw their frames, as those that were drawn without it can lack something.</summary>
    Frames,

    /// <summary>They also open their media, as a file that nothing else could open is shown as one that is offline.</summary>
    Media,
}

/// <summary>
/// Software that Beutl or one of its extensions needs and installs while it runs, as it does not ship it, such as FFmpeg: what it is,
/// what of it is installed, and how it is installed and removed.
/// </summary>
/// <remarks>
/// <see cref="RuntimeComponentManager.Register"/> makes the one <see cref="RuntimeComponentInstaller"/> that everything which needs the
/// software asks, and has the settings list it. The methods are called on threads of the pool, apart from
/// <see cref="FindInstalledAsync"/> and <see cref="FindObstacle"/>, which run where the installer is asked, such as on the UI thread.
/// </remarks>
public abstract class RuntimeComponent
{
    /// <summary>A short name that never changes, such as <c>ffmpeg</c>. It is saved, and no other component has the same.</summary>
    public abstract string Id { get; }

    /// <summary>The name people know the software by.</summary>
    public abstract string DisplayName { get; }

    // What it is for, in a few words, for the software of Beutl itself. That of an extension is shown with the name of the extension.
    internal virtual string? Purpose => null;
