using System.Reactive.Linq;
using Avalonia.Threading;
using Beutl.Configuration;
using Beutl.Editor;
using Beutl.Editor.Components.Helpers;
using Beutl.Logging;
using Beutl.Models;
using Beutl.ProjectSystem;
using Beutl.Serialization;
using Beutl.Services;
using Beutl.Services.Tutorials;
using Beutl.Utilities;
using Beutl.ViewModels;
using FluentAvalonia.UI.Controls;
using Microsoft.Extensions.Logging;
using Reactive.Bindings;

namespace Beutl.Services;

public sealed partial class ProjectService : IDisposable
{
    private readonly INotificationService _notifications;
    private readonly EditorService? _editorService;
    internal INotificationService Notifications => _notifications;

    private readonly ReadOnlyReactivePropertySlim<bool> _isOpened;
    private readonly ILogger _logger = Log.CreateLogger<ProjectService>();
    // Dismisses the notices about the open project once it closes.
    private CancellationTokenSource? _projectNoticeDismissal;

    private readonly ViewConfig _configuration;
    private SharedMediaFolderService? _sharedMediaFolders;
    private bool _sharedMediaFoldersDisposed;

    internal SharedMediaFolderService? SharedMediaFolders
    {
        get => _sharedMediaFolders;
        init
        {
            _sharedMediaFolders = value;
            if (value is not null)
            {
                value.Changed += OnSharedMediaFoldersChanged;
                value.FolderArrived += OnSharedMediaFolderArrived;
            }
        }
    }

    private Beutl.Serialization.SharedMediaFolders CurrentSharedMediaFolders
        => _sharedMediaFolders?.Current ?? Beutl.Serialization.SharedMediaFolders.Default;

    private Beutl.Serialization.SharedMediaFolders.Scope OpenSharedMediaFoldersScope()
        => Beutl.Serialization.SharedMediaFolders.Use(CurrentSharedMediaFolders);

    // Loaded references are moved on the UI thread, where the sessions and editors live.
    private void OnSharedMediaFoldersChanged(object? sender, SharedMediaFoldersChangedEventArgs e)
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(() => OnSharedMediaFoldersChanged(sender, e));
            return;
        }

        if (_sharedMediaFoldersDisposed) return;
        // A change of the remotes alone, which the service learns after the locations, moves no media.
        bool moved = !SameLocations(e.Previous, e.Current);
        foreach (ProjectSession session in Sessions.Sessions.ToArray())
        {
            Project project = session.Project;
            project.SharedMediaFolders = e.Current;
            if (!moved)
            {
                CheckSharedMediaFolderRemoteMismatches(project);
                continue;
            }

            EditViewModel[] editors = EditorsOf(session, project);
            HistoryManager? history = editors.Select(editor => editor.HistoryManager).FirstOrDefault();
            try
            {
                SharedMediaFolderRelocation.Relocate(project, e.Previous, e.Current, history);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Could not move the media references of the project at {File}.", project.Uri);
            }

            foreach (EditViewModel editor in editors)
            {
                if (editor.IsDisposingOrDisposed) continue;
                ((Beutl.Editor.Components.MissingMediaTab.IMediaRepairHost)editor).ClearRenderCaches();
                editor.NotifyMissingMedia();
            }

            CheckSharedMediaFolderRemoteMismatches(project);
        }
    }

    // A folder cloned from its remote arrives where the project's references already point, so the open editors read
    // their media again instead of moving references, as a changed location does.
    private void OnSharedMediaFolderArrived(object? sender, SharedMediaFolderArrivedEventArgs e)
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(() => OnSharedMediaFolderArrived(sender, e));
            return;
        }

        if (_sharedMediaFoldersDisposed) return;
        foreach (ProjectSession session in Sessions.Sessions.ToArray())
        {
            Project project = session.Project;
            EditViewModel[] editors = EditorsOf(session, project);
            HistoryManager? history = editors.Select(editor => editor.HistoryManager).FirstOrDefault();
            try
            {
                SharedMediaFolderRelocation.Reload(project, e.Location, history);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Could not reload the media references of the project at {File}.", project.Uri);
            }

            foreach (EditViewModel editor in editors)
            {
                if (editor.IsDisposingOrDisposed) continue;
                ((Beutl.Editor.Components.MissingMediaTab.IMediaRepairHost)editor).ClearRenderCaches();
                editor.NotifyMissingMedia();
            }
        }
    }

    private EditViewModel[] EditorsOf(ProjectSession session, Project project)
        => _editorService is { } editorService
            ? [.. editorService.WorkspaceFor(session).TabItems
                .Select(item => item.Context.Value).OfType<EditViewModel>()
                .Where(editor => !editor.IsDisposingOrDisposed
                    && ReferenceEquals(editor.Scene.FindHierarchicalParent<Project>(), project))]
            : [];

    // This computer's folder wins over the remote the project lists. Tell the user once for each folder of a project
    // where the two differ, so the next save keeps the folder this computer uses.
    private void CheckSharedMediaFolderRemoteMismatches(Project project)
    {
        foreach ((string name, string? listed) in project.ListedSharedMediaFolders)
        {
            if (string.IsNullOrWhiteSpace(listed))
                continue;
            string? remote = project.SharedMediaFolders.GetRemote(name);
            if (remote is null || string.Equals(remote, listed, StringComparison.Ordinal))
                continue;
            if (_editorService is not null
                && !_editorService.TryClaimSharedMediaFolderRemoteMismatch(project, name))
                continue;

            _notifications.ShowWarning(
                Strings.SharedMediaFolder,
                string.Format(MissingMediaStrings.RemoteMismatch, name, remote, listed));
        }
    }

    private static bool SameLocations(
        Beutl.Serialization.SharedMediaFolders left, Beutl.Serialization.SharedMediaFolders right)
    {
        if (!string.Equals(left.DefaultRoot, right.DefaultRoot, StringComparison.Ordinal)
            || left.Locations.Count != right.Locations.Count)
        {
            return false;
        }

        foreach ((string name, string location) in left.Locations)
        {
            if (!right.Locations.TryGetValue(name, out string? other)
                || !string.Equals(location, other, StringComparison.Ordinal))
            {
                return false;
            }
        }

        return true;
    }

    public void Dispose()
    {
        if (_sharedMediaFoldersDisposed) return;
        _sharedMediaFoldersDisposed = true;
        if (_sharedMediaFolders is not null)
        {
            _sharedMediaFolders.Changed -= OnSharedMediaFoldersChanged;
            _sharedMediaFolders.FolderArrived -= OnSharedMediaFolderArrived;
        }
    }

    // The host's fonts, which every project's fonts fork.
    public Media.FontManager Fonts { get; }

    // The open project's fork of Fonts, which holds its bundled fonts; null while no project is open.
    public Media.FontManager? ProjectFonts => Sessions.ActiveSession.Value?.ProjectFonts;

    // The fonts the scenes of a project resolve: the fork of its session while it is loaded, else the host's.
    internal Media.FontManager GetFonts(Project? project)
        => project is not null && Sessions.Find(project) is { } session
            ? session.ProjectFonts
            : Fonts;

    // editorService holds the editors of the same projects.
    internal ProjectService(ViewConfig configuration, Media.FontManager fonts, INotificationService notifications,
        EditorService editorService) : this(configuration, fonts, notifications, editorService.Sessions)
    {
        _editorService = editorService;
    }

    internal ProjectService(ViewConfig configuration, Media.FontManager fonts, INotificationService notifications,
        ProjectSessionRegistry sessions)
    {
        _notifications = notifications;
        Fonts = fonts;
        _configuration = configuration;
        Sessions = sessions;
        _isOpened = CurrentProject.Select(v => v != null).ToReadOnlyReactivePropertySlim();
    }

    // The loaded projects of the window. Those of the other windows are only in its ledger.
    internal ProjectSessionRegistry Sessions { get; }

    /// <summary>
    /// Raised before <see cref="Closing"/>, while the editors of the session are still open. Anything that has to
    /// read or persist live editor state has to run here: <see cref="Closing"/> is where the editor host puts the
    /// tabs of a deactivated session aside, or disposes those of a closed one.
    /// </summary>
    /// <remarks>
    /// The chain runs both to deactivate a session (<see cref="ProjectCloseKind.Deactivate"/>), which keeps it
    /// loaded, and to close one (<see cref="ProjectCloseKind.Close"/>). A handler releases resources only on a close.
    /// A close can concern a session the editor does not show.
    /// </remarks>
    internal event Func<ProjectCloseContext, CancellationToken, Task>? ClosingPreparing;

    internal event Func<ProjectCloseContext, CancellationToken, Task>? Closing;

    internal event Func<ProjectCloseContext, CancellationToken, Task>? ClosingFinalizing;

    // Raised for every request to open a project file, before the file is read or a loaded session is reused. A request
    // for a project that another window has opens nothing here and raises nothing.
    internal event Func<string, Task>? Opening;

    // Raised once a session becomes the active one, whether it was just read from its file or was loaded already.
    internal event Func<Project, Task>? Opened;

    internal event Action<ProjectTransitionCommit>? TransitionCommitted;

    // The project of the active session.
    public IReadOnlyReactiveProperty<Project?> CurrentProject => Sessions.ActiveProject;

    public IReadOnlyReactiveProperty<bool> IsOpened => _isOpened;

    public async Task OpenProject(string file)
    {
        _ = await EnsureSessionAsync(file);
    }

    // Shows the project at file: activates its session when it is loaded already, and reads it from the file
    // otherwise. The session that was active stays loaded with its edits. Returns the session, or null when the
    // request was superseded or failed; a newer request for another file takes the activation, and this one
    // then only loads its project. It is null too when another window has the project, or is opening it: that window is
    // shown then (LoadedProjects.RequestedElsewhere), and nothing changes in this one.
    internal async Task<ProjectSession?> EnsureSessionAsync(string file)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(file);
        // The file belongs to this window from the request on. The read of it takes a while, and another window that
        // opened it meanwhile would load it a second time.
        using ProjectFileReservation? reservation = Sessions.TryReserve(file);
        if (reservation is null)
        {
            Sessions.Ledger.RequestElsewhere(file, Sessions);
            return null;
        }

        ProjectOpenAttempt attempt = BeginOpenAttempt(file);
        bool failed = false;
        try
        {
            try
            {
                await WaitForExistingTransitionAsync(attempt);
            }
            catch (OperationCanceledException) when (attempt.IsCancellationRequested)
            {
                return null;
            }

            // Reported before taking a transition, so a deleted project holds up no other project change. A loaded
            // session needs no file to become active; the transition looks it up again.
            if (!File.Exists(file) && Sessions.Find(file) is null)
            {
                ReportUnavailableProjectFile(file);
                failed = true;
                return null;
            }

            ProjectTransitionScope transition;
            try
            {
                transition = await BeginOpeningTransitionAsync(attempt, reservation);
            }
            catch (OperationCanceledException) when (attempt.IsCancellationRequested)
            {
                return null;
            }

            await using (transition)
            {
                if (!attempt.TryBeginApply())
                {
                    return null;
                }

                ProjectSession? session = await OpenProjectCoreAsync(
                    file,
                    transition.Context,
                    activate: IsNewestOpenAttempt(attempt),
                    showsOpening: true);
                RecordOpenOutcome(attempt, session);
                failed = session is null;
                return session;
            }
        }
        finally
        {
            // The session of the project has the file by now. Without one the file is free again, before a deferred
            // project takes the place of this one below.
            reservation.Dispose();
            CompleteOpenAttempt(attempt);
            if (failed && !attempt.IsCancellationRequested)
            {
                try
                {
                    await ActivateDeferredSessionAsync();
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Unable to activate a project loaded in the background.");
                }
            }
        }
    }

    // Loads the project at file without showing it, for work the user did not ask to look at, such as an agent's. The
    // project the editor shows stays shown, and the user's own open requests are left alone. A loaded session is returned as
    // it is. Null when the project could not be read, or another window has it or is opening it.
    internal async Task<ProjectSession?> LoadSessionInBackgroundAsync(string file, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(file);
        if (Sessions.Find(file) is { } loaded)
            return loaded;

        using ProjectFileReservation? reservation = Sessions.TryReserve(file);
        if (reservation is null)
            return null;

        var owner = new ProjectBackgroundLoad();
        while (true)
        {
            await Sessions.Ledger.WaitForOthersAsync(reservation, readsFiles: Sessions.Find(file) is null, cancellationToken);
            await using ProjectTransitionScope transition = await BeginTransitionAsync(
                ProjectTransitionPurpose.Normal, owner, cancellationToken, cancelPendingOpens: false);
            if (Sessions.Find(file) is not null || reservation.TryKeepFiles())
            {
                if (Sessions.Ledger.TryBeginOpening(Sessions) is { } opening)
                {
                    transition.Context.HoldUntilEnd(opening);
                    ProjectSession? session = await OpenProjectCoreAsync(file, transition.Context, activate: false);
                    if (session is not null)
                        TryListRecentProject(file);
                    return session;
                }

                reservation.StopKeepingFiles();
            }
        }
    }

    // Closes every loaded session, the inactive ones first, for shutdown. A veto or failed save stops it with the
    // remaining sessions loaded.
    internal void CloseAllProjectsOrThrow()
    {
        Task close = CloseAllProjectsAsync(closeProjectsOpenedWhileWaiting: true);
        MainViewModel.WaitOnUiThread(close);
        close.GetAwaiter().GetResult();
    }

    // Closes the active session; the other sessions stay loaded.
    internal async Task CloseProjectAsync(CancellationToken cancellationToken = default)
    {
        // The session the request targets, which can stop being the active one while its export finishes, and the
        // open requests made before this close. One requested meanwhile still shows its own project.
        ProjectSession? target = Sessions.ActiveSession.Value;
        string? targetFile = target?.FilePath;
        // A close requested while a project is still being created finds no session to target; the creation it
        // cancels brings its project up in the transition this waits for.
        bool creationWasRunning = target is null && CurrentTransition?.Owner is ProjectCreation;
        long openAttemptsBefore = CurrentOpenAttemptSequence();
        // Cancel the opens that predate this close before the barrier wait: one can finish while the close waits,
        // and the later cancellation cannot remove an open that has already loaded its project.
        CancelPendingOpenAttemptExcept(this, cancelPendingOpens: true, cancelOpenAttemptsThrough: openAttemptsBefore);
        await using ProjectTransitionScope transition = await BeginCloseTransitionAsync(
            target is null ? [] : [target],
            this,
            cancellationToken,
            cancelOpenAttemptsThrough: openAttemptsBefore);
        // A version-control cycle can have closed the project and opened it again from the same file meanwhile.
        target = ResolveCloseTarget(target, targetFile, creationWasRunning);
        await CloseSessionCoreAsync(
            target,
            transition.Context,
            cancellationToken);
    }

    // The session a close still targets once it holds the transition: the one it captured, the session the same
    // project was reopened as, or the project the creation it canceled brought up.
    private ProjectSession? ResolveCloseTarget(
        ProjectSession? captured,
        string? capturedFile,
        bool creationWasRunning)
    {
        if (captured is not null && Sessions.Sessions.Contains(captured))
            return captured;

        if (capturedFile is not null && Sessions.Find(capturedFile) is { } reopened)
            return reopened;

        return creationWasRunning ? Sessions.ActiveSession.Value : null;
    }

    // Closes every session loaded when it begins; beforeCommit runs before the last one, the active session of that
    // set, is unloaded. A project opened while the close waits for the others is not one of them, unless the caller
    // asks for it: shutdown has to save and close every project, including one a creation or reopen brought up while
    // the close waited.
    internal async Task CloseAllProjectsAsync(
        Func<Task<bool>>? beforeCommit = null,
        CancellationToken cancellationToken = default,
        bool closeProjectsOpenedWhileWaiting = false)
    {
        ProjectSession[] targets = Sessions.Sessions.ToArray();
        long openAttemptsBefore = CurrentOpenAttemptSequence();
        // Cancel the opens that predate this close before the barrier wait, as in CloseProjectAsync.
        CancelPendingOpenAttemptExcept(this, cancelPendingOpens: true, cancelOpenAttemptsThrough: openAttemptsBefore);
        await using ProjectTransitionScope transition = await BeginCloseTransitionAsync(
            targets,
            this,
            cancellationToken,
            cancelOpenAttemptsThrough: openAttemptsBefore);

        // No open can begin while the transition is held, so this is the final set. For shutdown, include what a
        // creation or reopen loaded while the close waited; the later cleanup cannot save those projects.
        if (closeProjectsOpenedWhileWaiting)
            targets = Sessions.Sessions.ToArray();

        // The transition keeps the sessions as they are, so the active one is decided once it is held.
        ProjectSession? active = Sessions.ActiveSession.Value;
        if (active is null || !targets.Contains(active))
            active = null;
        ProjectSession? last = active ?? targets.LastOrDefault();
        foreach (ProjectSession session in targets)
        {
            if (!ReferenceEquals(session, last))
            {
                await CloseSessionCoreAsync(session, transition.Context, cancellationToken);
            }
        }

        if (last is not null)
        {
            await CloseSessionCoreAsync(
                last,
                transition.Context,
                cancellationToken,
                beforeCommit: beforeCommit);
        }
        else if (beforeCommit is not null && !await beforeCommit())
        {
            throw new ProjectCloseAbortedException(MessageStrings.OperationFailed);
        }
    }

    // Closes the session of expectedProject, active or not, as the user asked, unless the close is vetoed. False when
    // the project is not loaded or the close was aborted.
    internal Task<bool> TryCloseProjectAsync(
        Project expectedProject,
        ProjectCloseIntent closeIntent,
        CancellationToken cancellationToken = default)
        => TryCloseSessionAsync(expectedProject, closeIntent, unattended: null, cancellationToken);

    // The same for a close no user asked for, which saves the edits and never drops them.
    internal Task<bool> TryCloseUnattendedAsync(
        Project expectedProject,
        UnattendedClose unattended,
        CancellationToken cancellationToken = default)
        => TryCloseSessionAsync(expectedProject, ProjectCloseIntent.SaveChanges, unattended, cancellationToken);

    private async Task<bool> TryCloseSessionAsync(
        Project expectedProject,
        ProjectCloseIntent closeIntent,
        UnattendedClose? unattended,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(expectedProject);
        using BackgroundClose? backgroundClose = unattended?.YieldsToTransitions == true ? new BackgroundClose() : null;
        using CancellationTokenSource? linked = backgroundClose is not null
            ? CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, backgroundClose.YieldCancellation)
            : null;
        CancellationToken closeToken = linked?.Token ?? cancellationToken;
        object owner = backgroundClose is not null ? backgroundClose : this;
        try
        {
            // The session the request targets, which can go away while its export finishes, and the open requests
            // made before this close; one requested meanwhile still shows its own project.
            ProjectSession? target = Sessions.Find(expectedProject);
            long openAttemptsBefore = CurrentOpenAttemptSequence();

            // Unloading a session the editor does not show must not cancel a request to open another project. Which
            // one it is can change while the close waits, as a switch running meanwhile deactivates the active
            // session, so that is decided once the transition is held.
            await using ProjectTransitionScope transition = await BeginCloseTransitionAsync(
                target is null ? [] : [target],
                owner,
                closeToken,
                cancelPendingOpens: false,
                scopedProject: expectedProject,
                cancelOpenAttemptsThrough: openAttemptsBefore);
            if (Sessions.Find(expectedProject) is not { } session
                || (unattended?.CanClose is { } canClose && !canClose(session)))
            {
                return false;
            }

            if (ReferenceEquals(Sessions.ActiveSession.Value, session))
            {
                CancelPendingOpenAttemptExcept(
                    owner,
                    cancelPendingOpens: true,
                    cancelOpenAttemptsThrough: openAttemptsBefore);
            }

            Func<bool>? beforeFinalizing = unattended?.BeforeFinalizing;
            Func<bool>? combinedBeforeFinalizing = backgroundClose is null
                ? beforeFinalizing
                : () => !backgroundClose.IsYieldRequested && (beforeFinalizing is null || beforeFinalizing());

            await CloseSessionCoreAsync(
                session,
                transition.Context,
                closeToken,
                closeIntent,
                beforeFinalizing: combinedBeforeFinalizing,
                reportAutomaticFailure: unattended?.ReportFailure);
            return true;
        }
        catch (ProjectCloseAbortedException)
        {
            return false;
        }
        catch (OperationCanceledException) when (backgroundClose is { IsYieldRequested: true } && !cancellationToken.IsCancellationRequested)
        {
            return false;
        }
    }

    public Task<Project?> CreateProject(int width, int height, Rational framerate, int samplerate, string name, string location)
    {
        return CreateProject(width, height, framerate, samplerate, name, location, beforeOpening: null);
    }

    // beforeOpening runs once the project files are written and before the project opens, inside the same
    // transition, so the editor opens only after it completes. Its token is canceled when another project
    // transition is requested meanwhile; the project then opens without waiting for the rest of the step.
    internal async Task<Project?> CreateProject(
        int width,
        int height,
        Rational framerate,
        int samplerate,
        string name,
        string location,
        Func<Project, CancellationToken, Task>? beforeOpening,
        SpeakerLayout channelLayout = SpeakerLayout.Stereo)
    {
        var creation = new ProjectCreation();
        await using ProjectTransitionScope? transition = await BeginCreationTransitionAsync(creation);
        if (transition is null)
            return null;

        return await CreateProjectCoreAsync(
            width,
            height,
            framerate,
            samplerate,
            name,
            location,
            beforeOpening,
            channelLayout,
            creation.PreparationCancellation,
            transition.Context);
    }

    // Makes a project named name in location as a copy of the project in a template package, and opens it. As in
    // CreateProject, the copy, beforeOpening and the open run inside one creation transition: version control can
    // record the first version only there, and a project switch requested meanwhile comes after the new project.
    // Failures are shown to the user.
    internal async Task<Project?> CreateProjectFromTemplate(
        string packagePath,
        string name,
        string location,
        Func<Project, CancellationToken, Task>? beforeOpening)
    {
        var creation = new ProjectCreation();
        await using ProjectTransitionScope? transition = await BeginCreationTransitionAsync(creation);
        if (transition is null)
            return null;

        VerifyTransition(transition.Context);
        await App.WaitLoadingExtensions();

        return await CreateAndActivateAsync(
            name,
            location,
            async () =>
            {
                string file = await ProjectPackageService.Current.CreateFromTemplateAsync(packagePath, location, name);
                using (OpenSharedMediaFoldersScope())
                    return CoreSerializer.RestoreFromUri<Project>(UriHelper.CreateFromPath(file));
            },
            beforeOpening,
            creation.PreparationCancellation,
            transition.Context,
            () => _logger.LogInformation("Created a project from the template {Template}. Name: {Name}, Location: {Location}",
                packagePath, name, location),
            ex => _logger.LogError(ex, "Unable to create a project from the template {Template}. Name: {Name}, Location: {Location}",
                packagePath, name, location));
    }

    // Loads the project at file unless a session holds it already, and activates it when activate is set. A switch
    // deactivates the active session instead of closing it. On failure the previous session is active again, with
    // the very model, tabs and history it had, and a project read here is unloaded again. showsOpening covers the
    // editor area while a project is read to become active; an operation that shows its own activity, as a
    // version-control reopen does, leaves it unset.
    private async Task<ProjectSession?> OpenProjectCoreAsync(
        string file,
        ProjectTransitionContext transition,
        bool activate = true,
        bool showsOpening = false)
    {
        VerifyTransition(transition);
        await App.WaitLoadingExtensions();

        using Activity? activity = Telemetry.StartActivity();
        using UsageTelemetry.Operation? usage = UsageTelemetry.Current?.Begin("project.open");
        ProjectSession? previous = null;
        ProjectSession? loaded = null;
        // Covers the editor area while a project is read from its file to become active, which can take long for a
        // large project and leaves no project to show once the previous one is deactivated.
        IDisposable? openingActivity = null;
        try
        {
            if (Opening is { } opening)
            {
                foreach (Func<string, Task> handler in opening.GetInvocationList())
                {
                    await handler(file);
                }
            }

            ProjectSession? target = Sessions.Find(file);
            // A loaded session is activated as it is, even when its file has gone meanwhile.
            if (target is null && !File.Exists(file))
            {
                ReportUnavailableProjectFile(file);
                usage?.Complete("skipped");
                return null;
            }

            // Selecting the active project from Recents must not replace in-memory edits with a snapshot read from
            // its file, and neither may selecting any other loaded project: its session is reused as it is.
            if (target is not null && ReferenceEquals(target, Sessions.ActiveSession.Value))
            {
                TryAddToRecentProjects(file);
                usage?.Complete("skipped");
                return target;
            }

            Uri projectUri = UriHelper.CreateFromPath(file);
            if (!activate)
            {
                // A newer request takes the activation. This one still loads its project, which stays in the
