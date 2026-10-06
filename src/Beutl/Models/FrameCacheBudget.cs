using System.Reactive.Linq;
using Beutl.Configuration;

namespace Beutl.Models;

/// <summary>
/// One frame cache limit shared by every registered <see cref="FrameCacheManager"/> in the process.
/// </summary>
/// <remarks>
/// Managers register themselves on construction and notify the budget after changing their entries. The
/// budget lock may be held while taking a manager lock to inspect or evict its entries, but a manager lock
/// is never held while taking the budget lock, and neither lock is held while raising
/// <see cref="FrameCacheManager.BlocksUpdated"/>.
/// </remarks>
public sealed class FrameCacheBudget : IDisposable
{
    private sealed class Registration(FrameCacheManager manager)
    {
        public FrameCacheManager Manager { get; } = manager;

        // Editors are on screen until their owner says otherwise: a manager made without an editor,
        // such as in a test, is treated as one that is on screen.
        public bool OnScreen { get; set; } = true;
    }

    private const int MaxEvictionAttempts = 16;
    private readonly object _lock = new();
    private readonly List<Registration> _registrations = [];
    private readonly IDisposable? _maxSizeSubscription;
    private long _limit;
    private bool _disposed;
    private bool _retryScheduled;

    public FrameCacheBudget(long maxSizeBytes)
    {
        _limit = Math.Max(0, maxSizeBytes);
    }

    public FrameCacheBudget(IObservable<long> maxSize)
    {
        ArgumentNullException.ThrowIfNull(maxSize);
        _maxSizeSubscription = maxSize.Subscribe(OnMaxSizeChanged);
    }

    public FrameCacheBudget(EditorConfig editorConfig)
        : this((editorConfig ?? throw new ArgumentNullException(nameof(editorConfig)))
            .FrameCacheMaxSize.GetObservable()
            .Select(value => (long)(value * 1024 * 1024)))
    {
    }

    public long MaxSize
    {
        get
        {
            lock (_lock)
                return _limit;
        }
        set
        {
            long limit = Math.Max(0, value);
            lock (_lock)
                _limit = limit;
            Enforce();
        }
    }

    public long MaxSizeBytes
    {
        get => MaxSize;
        set => MaxSize = value;
    }

    public long Limit
    {
        get => MaxSize;
        set => MaxSize = value;
    }

    /// <summary>All bytes held by the registered caches, including locked frames.</summary>
    public long CalculateByteCount()
    {
        lock (_lock)
        {
            long total = 0;
            foreach (Registration registration in _registrations)
                total += registration.Manager.TotalByteCount;
            return total;
        }
    }

    public long Usage => CalculateByteCount();

    public long TotalByteCount => CalculateByteCount();

    public void Register(FrameCacheManager manager)
    {
        ArgumentNullException.ThrowIfNull(manager);
        lock (_lock)
        {
            if (_disposed || Find(manager) is not null)
                return;

            _registrations.Add(new Registration(manager));
        }
    }

    public void Unregister(FrameCacheManager manager)
    {
        ArgumentNullException.ThrowIfNull(manager);
        lock (_lock)
        {
            _registrations.RemoveAll(registration => ReferenceEquals(registration.Manager, manager));
        }
    }

    /// <summary>
    /// Tells the budget whether an editor is on screen. Moving an editor to the background drops its
    /// frames immediately, and during eviction the frames of background editors are dropped first.
    /// </summary>
    public void SetOnScreen(FrameCacheManager manager, bool onScreen)
    {
        ArgumentNullException.ThrowIfNull(manager);
        bool clear = false;
        lock (_lock)
        {
            if (_disposed || Find(manager) is not { } registration)
                return;
            if (registration.OnScreen == onScreen)
                return;

            registration.OnScreen = onScreen;
            clear = !onScreen;
        }

        if (clear && !manager.IsDisposed)
            manager.Clear();
    }

    public void NotifyChanged(FrameCacheManager manager)
    {
        ArgumentNullException.ThrowIfNull(manager);
        var changed = new List<FrameCacheManager>();
        bool completed;
        lock (_lock)
        {
            if (_disposed || Find(manager) is null)
                return;

            completed = EnforceUnderLock(changed);
        }

        Publish(changed);
        if (!completed)
            ScheduleEnforcementRetry();
    }

    public void ClearAllEditorCaches()
    {
        FrameCacheManager[] managers;
        lock (_lock)
        {
            managers = [.. _registrations.Select(static registration => registration.Manager)];
        }

        foreach (FrameCacheManager manager in managers)
        {
            if (!manager.IsDisposed)
                manager.Clear();
        }
    }

    public void ClearAll() => ClearAllEditorCaches();

    public void Dispose()
    {
        lock (_lock)
        {
            _disposed = true;
            _registrations.Clear();
        }

        _maxSizeSubscription?.Dispose();
    }

    private Registration? Find(FrameCacheManager manager)
    {
        foreach (Registration registration in _registrations)
        {
            if (ReferenceEquals(registration.Manager, manager))
                return registration;
        }

        return null;
    }

    private void OnMaxSizeChanged(long maxSizeBytes)
    {
        lock (_lock)
            _limit = Math.Max(0, maxSizeBytes);
        Enforce();
    }

    private void Enforce()
    {
        var changed = new List<FrameCacheManager>();
        bool completed;
        lock (_lock)
        {
            if (_disposed)
                return;

            completed = EnforceUnderLock(changed);
        }

        Publish(changed);
        if (!completed)
            ScheduleEnforcementRetry();
    }

    // Under _lock. Managers are locked one at a time inside their methods, never the other way around.
    // Returns false when concurrent accesses kept invalidating candidates and another pass is needed.
    private bool EnforceUnderLock(List<FrameCacheManager> changed)
    {
        long total = CalculateByteCountUnderLock();
        if (total <= _limit)
            return true;

