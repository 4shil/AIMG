using Beutl.Editor.VersionControl;

namespace Beutl.Services;

// The reservation of the project's files: outputs, project-file writes and editor file opens may overlap one
// another, and a worktree mutation runs only while none of them does. Each workspace has its own, so a save, an
// export or a version-control operation in one project neither waits for nor blocks an unrelated one. Projects whose
// files can overlap (one folder inside the other's, or inside the other's Git worktree) share the reservation: a
// mutation of one waits for the other's work, and the other's work waits for the mutation. That holds across the main
// windows too, and a mutation also keeps clear of the files another window opens a project from.
internal sealed partial class EditorWorkspace
{
    // Shared by every workspace of the application, so a workspace can check the ones it overlaps atomically.
    private object _workspaceOperationSync => Owner.WorkspaceOperationSync;
    private readonly SemaphoreSlim _projectFileWriteGate = new(1, 1);
    private TaskCompletionSource? _worktreeMutationCompletion;
    private int _activeOutputOperations;
    private int _activeProjectFileWrites;
    private int _activeEditorFileOpens;
    private int _editorFileOpenHolds;
    private bool _worktreeMutationActive;
    private int _activeCloseBarriers;
    private TaskCompletionSource? _closeBarriersDrained;

    // Whether this project's own files are being replaced. A mutation of an overlapping project still holds back the
    // reservations taken here.
    internal bool IsWorktreeMutationActive
    {
        get
        {
            lock (_workspaceOperationSync)
            {
                return _worktreeMutationActive;
            }
        }
    }

    internal bool HasActiveOutputOperations
    {
        get
        {
            lock (_workspaceOperationSync)
            {
                return _activeOutputOperations != 0;
            }
        }
    }

    // The folder of the project, canonical, or null for the editor service's own workspace.
    private readonly string? _projectDirectory;
    private string? _repositoryRoot;

    // A folder that cannot be resolved, such as one under a folder that may not be listed, keeps its spelling.
    private static string CanonicalFolder(string folder)
    {
        try
        {
            return Path.TrimEndingDirectorySeparator(FilePathComparison.ResolveCanonicalPath(folder));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
        }
    }

    // The Git worktree the project's version control works in, canonical; set by the coordinator tracking it.
    internal void SetRepositoryRoot(string? repositoryRoot)
    {
        string? canonical = repositoryRoot is null ? null : CanonicalFolder(repositoryRoot);

        lock (_workspaceOperationSync)
        {
            _repositoryRoot = canonical;
        }
    }

    // Whether a reservation of this workspace already holds off work in other: the same workspace, or one whose
    // folder or repository overlaps, which shares its reservations.
    internal bool SharesReservationsWith(EditorWorkspace other)
    {
        lock (_workspaceOperationSync)
        {
            return ReferenceEquals(other, this) || Overlaps(other);
        }
    }

    // Whether a mutation of one of the two workspaces can replace files the other uses. Called holding the lock.
    private bool Overlaps(EditorWorkspace other)
    {
        if (ReferenceEquals(other, this) || _projectDirectory is null || other._projectDirectory is null)
            return false;

        return Contains(_repositoryRoot ?? _projectDirectory, other._projectDirectory)
               || Contains(other._repositoryRoot ?? other._projectDirectory, _projectDirectory);
    }

    private static bool Contains(string scope, string directory)
        => FilePathComparison.IsSameOrDescendantCanonicalPath(scope, directory);

    // Whether a mutation of this workspace can replace files of a project in directory, which is canonical, or the
    // other way round. The project is not loaded, so nothing is known of its repository. Called holding the lock.
    internal bool OverlapsDirectory(string directory)
        => _projectDirectory is not null
           && (Contains(_repositoryRoot ?? _projectDirectory, directory) || Contains(directory, _projectDirectory));

    // Whether a mutation of this workspace that runs can replace such files. Called holding the lock.
    internal bool HasMutationAround(string directory) => _worktreeMutationActive && OverlapsDirectory(directory);

    // Completes with the mutation that runs. Called holding the lock.
    internal Task WorktreeMutationEnded => _worktreeMutationCompletion?.Task ?? Task.CompletedTask;

    // The workspaces this one is checked against: those of its window and of the other windows. A second editor service
    // on the registry of the same window, as a test makes one, stands beside this one and is no other window. Called
    // holding the lock.
    private IEnumerable<EditorWorkspace> Neighbors
        => Owner.Sessions.Ledger.Workspaces.Where(other =>
            ReferenceEquals(other.Owner, Owner) || !ReferenceEquals(other.Owner.Sessions, Owner.Sessions));

    // Another loaded project whose files a mutation of this workspace can replace, in this window or another one, or
    // null.
    internal Project? FindOverlappingLoadedProject()
    {
        lock (_workspaceOperationSync)
        {
            foreach (EditorWorkspace other in Neighbors)
            {
                if (other.Project.Value is { } project && Overlaps(other))
                    return project;
            }
        }

        return null;
    }

    // The worktree mutation that holds back work here: this workspace's own, or one of an overlapping workspace.
    // Called holding the lock.
    private EditorWorkspace? FindBlockingMutation()
    {
        if (_worktreeMutationActive)
            return this;

        foreach (EditorWorkspace other in Neighbors)
        {
            if (other._worktreeMutationActive && Overlaps(other))
                return other;
        }

        return null;
    }

    internal IDisposable? TryBeginOutputOperation()
    {
        // The session is busy from before the reservation until after it ends, so no moment shows it reserved but
        // idle. The activity is taken and ended outside the lock, as ending the last lease runs the idle callback.
        IDisposable activity = Activity.Begin(SessionActivityKind.Output);
        lock (_workspaceOperationSync)
        {
            if (FindBlockingMutation() is null)
            {
                _activeOutputOperations++;
                return new WorkspaceOperationLease(this, WorkspaceOperationKind.Output, activity);
            }
        }

        activity.Dispose();
        return null;
    }

    IDisposable? IOutputOperationLeaseProvider.TryBeginOutputOperation()
    {
        return TryBeginOutputOperation();
    }

    // Keeps a worktree mutation from starting while a file is opened in an editor, or created and
    // opened, and fails while one runs. Opens may overlap each other, outputs and project-file writes.
    internal IDisposable? TryBeginEditorFileOpen()
    {
        IDisposable activity = Activity.Begin(SessionActivityKind.EditorFileOpen);
        lock (_workspaceOperationSync)
        {
            if (FindBlockingMutation() is null && _editorFileOpenHolds == 0)
            {
                _activeEditorFileOpens++;
                return new WorkspaceOperationLease(this, WorkspaceOperationKind.EditorFileOpen, activity);
            }
        }

        activity.Dispose();
        return null;
    }

    // Holds new editor file opens off until disposed, without waiting for this project's outputs and writes, as
    // deleting another project's files does; null while a file open runs.
    internal IDisposable? TryHoldEditorFileOpens()
    {
        lock (_workspaceOperationSync)
        {
            if (_activeEditorFileOpens != 0)
                return null;

            _editorFileOpenHolds++;
        }

        return Disposable.Create(() =>
        {
            lock (_workspaceOperationSync)
            {
                _editorFileOpenHolds--;
            }
        });
    }

    // Keeps every close of the project waiting while a package export or asset apply works on its model and files.
    // Callers take it only while holding a project transition, so a close, which holds one too, that finds none
    // running cannot have one start before it commits. The handle can be disposed from any thread, and disposing it
    // again does nothing.
    internal IDisposable BeginCloseBarrier(SessionActivityKind activityKind)
    {
        IDisposable activity = Activity.Begin(activityKind);
        lock (_workspaceOperationSync)
        {
            _activeCloseBarriers++;
        }

        int ended = 0;
        return Disposable.Create(() =>
        {
            if (Interlocked.Exchange(ref ended, 1) != 0)
                return;

            TaskCompletionSource? drained = null;
            lock (_workspaceOperationSync)
            {
                if (--_activeCloseBarriers == 0)
                {
                    drained = _closeBarriersDrained;
                    _closeBarriersDrained = null;
                }
            }

            drained?.TrySetResult();
            activity.Dispose();
        });
    }

    internal IDisposable BeginPackageExport() => BeginCloseBarrier(SessionActivityKind.Output);

    // Whether a package export or an asset apply works on this project. Such work begins only inside a project
    // transition, so a close that finds none while holding one cannot have any start before it commits. The close
    // checks this to wait outside the transition while one runs.
    internal bool HasActiveCloseBarriers
    {
        get
        {
            lock (_workspaceOperationSync)
