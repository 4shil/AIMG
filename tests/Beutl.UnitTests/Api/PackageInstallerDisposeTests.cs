using System.Diagnostics;
using System.Net;
using Beutl.Api;
using Beutl.Api.Clients;
using Beutl.Api.Objects;
using Beutl.Api.Services;
using Beutl.Testing.Headless;
using Beutl.UnitTests.TestInfrastructure;

namespace Beutl.UnitTests.Api;

[TestFixture]
[NonParallelizable]
public sealed class PackageInstallerDisposeTests
{
    private readonly List<(BeutlApiApplication App, HttpClient HttpClient)> _applications = [];

    [SetUp]
    public void SetUp()
    {
        Assert.That(Helper.AppRoot, Is.EqualTo(BeutlHomeIsolation.CurrentHome));
    }

    [TearDown]
    public async Task TearDown()
    {
        foreach ((BeutlApiApplication app, HttpClient httpClient) in _applications)
        {
            await app.DisposeAsync();
            httpClient.Dispose();
        }

        _applications.Clear();
    }

    [Test]
    public async Task DisposeAsync_DrainsInFlightOperations_BeforeDisposingResources()
    {
        var handler = new BlockingHandler();
        var installer = CreateInstaller(handler);

        var context = new PackageInstallContext(
            "Beutl.Package.DisposeTest", "1.0.0", "https://example.com/package.nupkg");
        Task download = installer.DownloadPackageFile(context, cancellationToken: CancellationToken.None);

        await handler.Entered.WaitAsync(TimeSpan.FromSeconds(10));

        Task dispose = installer.DisposeAsync().AsTask();
        // DisposeAsync reaches its first incomplete await before returning. The handler is
        // already blocked, so no wall-clock delay is needed to observe the drain wait.
        try
        {
            Assert.That(dispose.IsCompleted, Is.False, "disposal must wait for the in-flight download");
            Assert.That(handler.Disposed, Is.False);
        }
        finally
        {
            handler.Release();
        }
        await dispose.WaitAsync(TimeSpan.FromSeconds(10));
        await download.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.That(handler.Disposed, Is.True, "the owned HttpClient must be disposed after draining");
    }

    [Test]
    public async Task DisposeAsync_DrainsCompositeInstallOperations()
    {
        using var handler = new BlockingHandler();
        handler.Release();
        var installer = CreateInstaller(handler);

        var operationStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseOperation = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task operation = installer.TrackInstallOperationAsync(async () =>
        {
            operationStarted.TrySetResult();
            await releaseOperation.Task;
        });
        await operationStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Task dispose = installer.DisposeAsync().AsTask();
        try
        {
            Assert.That(dispose.IsCompleted, Is.False, "disposal must wait for the composite operation");
        }
        finally
        {
            releaseOperation.TrySetResult();
        }
        await Task.WhenAll(operation, dispose).WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Test]
    public async Task DisposeAsync_AllowsNestedPhases_OfAnAdmittedTransaction()
    {
        using var handler = new BlockingHandler();
        handler.Release();
        var installer = CreateInstaller(handler);

        var phaseStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releasePhase = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        bool nestedPhaseRan = false;
        Task operation = installer.TrackInstallOperationAsync(async () =>
        {
            phaseStarted.TrySetResult();
            await releasePhase.Task;
            // Disposal has started by now; a nested phase must still be admitted.
            await installer.DownloadPackageFile(
                new PackageInstallContext(
                    "Beutl.Package.NestedPhase", "1.0.0", "https://example.com/package.nupkg"),
                cancellationToken: CancellationToken.None);
            nestedPhaseRan = true;
        });
        await phaseStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Task dispose = installer.DisposeAsync().AsTask();
        releasePhase.TrySetResult();

        await Task.WhenAll(operation, dispose).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.That(nestedPhaseRan, Is.True, "the nested phase must run while the transaction is drained");
    }

    [Test]
    public async Task DisposeAsync_ReentrantFromCallback_DrainsTheTransaction()
    {
        var installer = CreateInstaller();

        Task? dispose = null;
        Task operation = installer.TrackInstallOperationAsync(async () =>
        {
            // A re-entrant DisposeAsync must drain this transaction.
            dispose = installer.DisposeAsync().AsTask();
            await Task.Delay(1).ConfigureAwait(false);
        });

        await operation.WaitAsync(TimeSpan.FromSeconds(5));
        await dispose!.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Test]
    public async Task TrackInstallOperationAsync_PropagatesFaultedTransaction()
    {
        var installer = CreateInstaller();

        Task operation = installer.TrackInstallOperationAsync(async () =>
        {
            await Task.Delay(1).ConfigureAwait(false);
            throw new InvalidOperationException("install failed");
        });

        await Assert.CatchAsync<InvalidOperationException>(async () =>
            await operation.WaitAsync(TimeSpan.FromSeconds(5)));
    }

    [Test]
    public async Task DisposeAsync_DrainsPhaseRegisteredWhileDisposalIsRunning()
    {
        var handler = new BlockingHandler();
        var installer = CreateInstaller(handler);

        var phaseStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releasePhase = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task phase = installer.DownloadPackageFile(
            new PackageInstallContext("Beutl.Package.RacePhase", "1.0.0", "https://example.com/package.nupkg"),
            cancellationToken: CancellationToken.None);
        // The phase is registered before the network call; disposal must drain it.
        Task dispose = installer.DisposeAsync().AsTask();
        await handler.Entered.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.That(dispose.IsCompleted, Is.False,
            "disposal must wait for the phase that was admitted while disposal started");

        handler.Release();
        await Task.WhenAll(phase, dispose).WaitAsync(TimeSpan.FromSeconds(10));
    }

    [Test]
    public async Task TrackedGenericPhase_PreservesCancellationState()
    {
        using var handler = new BlockingHandler();
        handler.Release();
        var installer = CreateInstaller(out BeutlApiApplication app, handler);

        var owner = new Profile(ApiTestAuthentication.CreateProfileResponse(), app);
        var package = new Package(owner, CreatePackageResponse(), app);
        var release = new Release(
            package,
            new ReleaseResponse
            {
                Id = "release-id",
                Version = "1.0.0",
                Title = "Release",
                Description = "Description",
                TargetVersion = null,
                FileId = null,
                FileUrl = null,
            },
            app);
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        Task<PackageInstallContext> phase = installer.PrepareForInstall(release, cancellationToken: cancellation.Token);

        Assert.That(phase.IsCanceled, Is.True,
            "a canceled tracked phase must surface as a canceled task, not a faulted one");
    }

    [Test]
    public async Task DisposeAsync_StopsWaitingAtTheDrainDeadline_WhenAnOperationNeverCompletes()
    {
        var installer = CreateInstaller(shortDeadline: true);

        // Keep the operation pending through the deadline, then release it during cleanup.
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task operation = installer.TrackInstallOperationAsync(() => release.Task);
        try
        {
            var stopwatch = Stopwatch.StartNew();
            Task dispose = installer.DisposeAsync().AsTask();
            Assert.That(dispose.IsCompleted, Is.False, "disposal must first wait for the drain deadline");
            TimeSpan completedAfter = await CaptureCompletionTime(dispose, stopwatch)
                .WaitAsync(TimeSpan.FromSeconds(10));
            stopwatch.Stop();

            Assert.That(completedAfter, Is.GreaterThanOrEqualTo(TimeSpan.FromMilliseconds(100)),
                "disposal must remain pending for the initial part of its 500 ms drain deadline");
            Assert.That(operation.IsCompleted, Is.False);
            Assert.That(stopwatch.Elapsed, Is.LessThan(TimeSpan.FromSeconds(5)),
                "disposal must stop waiting at the drain deadline even when an operation never completes");
        }
        finally
        {
            release.TrySetResult();
            await operation.WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    [Test]
    public async Task DisposeAsync_DrainsSynchronousOperations_UntilCompletion()
    {
        var installer = CreateInstaller();

        var operationStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseOperation = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        bool operationCompleted = false;

        Task syncOperation = Task.Run(() =>
            installer.TrackSyncOperation(() =>
            {
                operationStarted.TrySetResult();
                releaseOperation.Task.Wait();
                operationCompleted = true;
            }));

        await operationStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Task dispose = installer.DisposeAsync().AsTask();
        try
        {
            Assert.That(dispose.IsCompleted, Is.False,
                "disposal must wait for the admitted synchronous operation");
        }
        finally
        {
            releaseOperation.TrySetResult();
        }
        await Task.WhenAll(syncOperation, dispose).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.That(operationCompleted, Is.True);
    }

    [Test]
    public async Task DisposeAsync_AdmitsNestedSynchronousPhases_OfAnAdmittedTransaction()
    {
        var installer = CreateInstaller();

        var phaseStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releasePhase = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        bool nestedPhaseRan = false;
        Task operation = installer.TrackInstallOperationAsync(async () =>
        {
            phaseStarted.TrySetResult();
            await releasePhase.Task;
            // Disposal has started by now; a nested synchronous phase must still be admitted.
            installer.TrackSyncOperation(() => nestedPhaseRan = true);
        });
        await phaseStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Task dispose = installer.DisposeAsync().AsTask();
        releasePhase.TrySetResult();

        await Task.WhenAll(operation, dispose).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.That(nestedPhaseRan, Is.True,
            "the nested synchronous phase must run while the transaction is drained");
    }

    [Test]
    public async Task DisposeAsync_CompletesNormally_WhenASynchronousOperationThrows()
    {
        var installer = CreateInstaller();

        // The lifetime proxy must not fault when the operation throws: the caller observes
        // the exception directly, and a faulted proxy would surface later as an unobserved
        // task exception when the drain loop removes it.
        Assert.Throws<InvalidOperationException>(() =>
            installer.TrackSyncOperation(() => throw new InvalidOperationException("sync phase failed")));

        await installer.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Test]
    public async Task PrepareForInstall_StringOverload_RejectsAdmissionAfterDisposal()
    {
        var installer = CreateInstaller();
        await installer.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));

        // The string-based overload must be admitted like every other synchronous entry
        // point, so a cached installer cannot mint a context after disposal completed.
        Assert.Throws<ObjectDisposedException>(() =>
            installer.PrepareForInstall("Beutl.Package.PostDisposal", "1.0.0"));
    }

    [Test]
    public async Task DisposeAsync_StartsDraining_WhenTheTransactionBlocksBeforeItsFirstAwait()
    {
        var installer = CreateInstaller(shortDeadline: true);

        var operationStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseOperation = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        // The delegate blocks synchronously before its first incomplete await, so the
