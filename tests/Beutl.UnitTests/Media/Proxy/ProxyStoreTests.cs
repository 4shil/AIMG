using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Serialization;
using Beutl.Media;
using Beutl.Media.Proxy;
using Beutl.UnitTests.Engine.Graphics.Rendering;

namespace Beutl.UnitTests.Media.Proxy;

[TestFixture]
public sealed class ProxyStoreTests
{
    private static readonly JsonSerializerOptions s_jsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
    };

    [Test]
    public void Register_RoundTripsAndPersistsContractShape()
    {
        string root = ProxyTestScope.CreateRoot();
        var store = new ProxyStore(root);
        ProxyEntry entry = CreateEntry(root, "quarter.mp4");

        store.Register(entry);

        var reloaded = new ProxyStore(root);
        ProxyEntry? persisted = reloaded.TryGet(entry.Source, entry.Preset);
        string indexJson = File.ReadAllText(Path.Combine(root, "index.json"));
        Assert.Multiple(() =>
        {
            Assert.That(persisted, Is.EqualTo(entry));
            Assert.That(indexJson, Does.Contain($"\"version\": {ProxyStoreIndex.CurrentVersion}"));
            Assert.That(indexJson, Does.Contain("\"preset\": \"Quarter\""));
            Assert.That(indexJson, Does.Contain("\"state\": \"Ready\""));
        });
    }

    [Test]
    public void Register_RejectsPathKeyFingerprintSource()
    {
        string root = ProxyTestScope.CreateRoot();
        var store = new ProxyStore(root);
        string proxyPath = Path.Combine(root, "hash", "quarter.mp4");
        Directory.CreateDirectory(Path.GetDirectoryName(proxyPath)!);
        File.WriteAllBytes(proxyPath, [5, 6, 7]);

        var now = DateTime.UtcNow;
        // A path-key source (ForPathKey => FileSizeBytes 0) is invalid for persistence even though the
        // proxy file itself is valid, so Register must reject it rather than store a mismatched fingerprint.
        var entry = new ProxyEntry(
            ProxyFingerprint.ForPathKey(Path.Combine(root, "clip.mov")),
            ProxyPreset.Quarter,
            ProxyState.Ready,
            "hash/quarter.mp4",
            3,
            new PixelSize(1920, 1080),
            new PixelSize(480, 270),
            now,
            now,
            null);

        Assert.That(() => store.Register(entry), Throws.ArgumentException);
    }

    [Test]
    public void Delete_RemovesIndexEntryAndProxyFile()
    {
        string root = ProxyTestScope.CreateRoot();
        var store = new ProxyStore(root);
        ProxyEntry entry = CreateEntry(root, "quarter.mp4");
        store.Register(entry);

        bool deleted = store.Delete(entry.Source, entry.Preset);

        Assert.Multiple(() =>
        {
            Assert.That(deleted, Is.True);
            Assert.That(store.TryGet(entry.Source, entry.Preset), Is.Null);
            Assert.That(File.Exists(Path.Combine(root, entry.ProxyFileRelative)), Is.False);
        });
    }

    [Test]
    public void Delete_PinnedProxy_StaysCountedAndIsReclaimedAfterUnpin()
    {
        string root = ProxyTestScope.CreateRoot();
        var store = new ProxyStore(root);
        ProxyEntry entry = CreateEntry(root, "quarter.mp4");
        store.Register(entry);
        string path = Path.Combine(root, entry.ProxyFileRelative);
        var resolver = new ProxyResolver(store);
        var resolution = new ProxyResolution(path, entry.Source, entry.Preset,
            entry.OriginalLogicalFrameSize, entry.ProxyDecodedFrameSize);
        using IDisposable pin = resolver.Pin(resolution);
        using var reader = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);

        Assert.That(store.Delete(entry.Source, entry.Preset), Is.True);
        Assert.Multiple(() =>
        {
            Assert.That(store.TryGet(entry.Source, entry.Preset), Is.Null);
            Assert.That(File.Exists(path), Is.True);
            Assert.That(reader.ReadByte(), Is.EqualTo(5));
            Assert.That(store.GetTotalBytes(), Is.EqualTo(entry.ProxyFileSizeBytes));
            Assert.That(store.GetTotalBytes(new HashSet<string> { entry.Source.AbsolutePath }), Is.EqualTo(entry.ProxyFileSizeBytes));
        });

        reader.Dispose();
        pin.Dispose();
        Assert.That(() => File.Exists(path), Is.False.After(2000, 10));
        Assert.That(() => store.GetTotalBytes(), Is.Zero.After(2000, 10));
    }

    [Test]
    public async Task Delete_DegradedPersistence_KeepsBytesUntilRemovalIsPersisted()
    {
        string root = ProxyTestScope.CreateRoot();
        var store = new ProxyStore(root);
        ProxyEntry entry = CreateEntry(root, "quarter.mp4");
        store.Register(entry);
        string path = Path.Combine(root, entry.ProxyFileRelative);

        string indexPath = Path.Combine(root, "index.json");
        string savedIndex = indexPath + ".saved";
        File.Move(indexPath, savedIndex);
        Directory.CreateDirectory(indexPath);
        try
        {
            Assert.That(store.Delete(entry.Source, entry.Preset), Is.True);
            Assert.Multiple(() =>
            {
                Assert.That(store.IsPersistenceDegraded, Is.True);
                Assert.That(store.TryGet(entry.Source, entry.Preset), Is.Null);
                Assert.That(File.Exists(path), Is.True);
                Assert.That(store.GetTotalBytes(), Is.EqualTo(entry.ProxyFileSizeBytes));
                Assert.That(JsonSerializer.Deserialize<ProxyStoreIndex>(File.ReadAllText(savedIndex), s_jsonOptions)!.Entries, Has.Member(entry));
            });
        }
        finally
        {
            Directory.Delete(indexPath);
            File.Move(savedIndex, indexPath);
        }

        await store.FlushAsync(CancellationToken.None);
        Assert.Multiple(() =>
        {
            Assert.That(File.Exists(path), Is.False);
            Assert.That(store.GetTotalBytes(), Is.Zero);
            Assert.That(new ProxyStore(root).TryGet(entry.Source, entry.Preset), Is.Null);
        });
    }

    // A regeneration re-Registers a replacement (same deterministic proxy filename) between Delete's
    // index removal and its out-of-lock file unlink. Modeled here by a second live entry resolving to the
    // same proxy file: Delete must drop only its own index entry and leave the shared file for the
    // survivor, not unlink the bytes the replacement's entry still points at.
    [Test]
    public void Delete_PreservesProxyFileStillReferencedByAnotherEntry()
    {
        string root = ProxyTestScope.CreateRoot();
        var store = new ProxyStore(root);
        ProxyEntry entry = CreateEntry(root, "quarter.mp4");
        ProxyEntry replacement = CreateEntry(root, "quarter.mp4");
        store.Register(entry);
        store.Register(replacement);

        bool deleted = store.Delete(entry.Source, entry.Preset);

        Assert.Multiple(() =>
        {
            Assert.That(deleted, Is.True);
            Assert.That(store.TryGet(entry.Source, entry.Preset), Is.Null);
            Assert.That(store.TryGet(replacement.Source, replacement.Preset), Is.Not.Null);
            Assert.That(File.Exists(Path.Combine(root, entry.ProxyFileRelative)), Is.True);
        });
    }

    [Test]
    public async Task ReconcileAsync_DropsMissingEntriesAndDeletesOnlyOldGeneratedProxyTmpFiles()
    {
        string root = ProxyTestScope.CreateRoot();
        var store = new ProxyStore(root);
        string hashDirectory = new('a', 64);
        ProxyEntry entry = CreateEntry(root, $"{hashDirectory}/quarter.mp4");
        store.Register(entry);
        File.Delete(Path.Combine(root, entry.ProxyFileRelative));
        string tmpPath = Path.Combine(root, hashDirectory, "quarter.mp4.tmp");
        string unrelatedTmpPath = Path.Combine(root, hashDirectory, "clip.tmp.backup.mp4");
        string encodedTmpPath = Path.Combine(root, hashDirectory, $"quarter.{Guid.NewGuid():N}.tmp.mp4");
        string recentEncodedTmpPath = Path.Combine(root, hashDirectory, $"quarter.{Guid.NewGuid():N}.tmp.mp4");
        string nestedGeneratedLookingTmpPath = Path.Combine(root, "nested", hashDirectory, $"quarter.{Guid.NewGuid():N}.tmp.mp4");
        Directory.CreateDirectory(Path.GetDirectoryName(nestedGeneratedLookingTmpPath)!);
        File.WriteAllBytes(tmpPath, [1, 2, 3]);
        File.WriteAllBytes(unrelatedTmpPath, [1, 2, 3]);
        File.WriteAllBytes(encodedTmpPath, [1, 2, 3]);
        File.WriteAllBytes(recentEncodedTmpPath, [1, 2, 3]);
        File.WriteAllBytes(nestedGeneratedLookingTmpPath, [1, 2, 3]);
        File.SetLastWriteTimeUtc(encodedTmpPath, DateTime.UtcNow.AddHours(-25));

        await store.ReconcileAsync(CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(store.TryGet(entry.Source, entry.Preset), Is.Null);
            Assert.That(File.Exists(tmpPath), Is.True);
            Assert.That(File.Exists(unrelatedTmpPath), Is.True);
            Assert.That(File.Exists(encodedTmpPath), Is.False);
            Assert.That(File.Exists(recentEncodedTmpPath), Is.True);
            Assert.That(File.Exists(nestedGeneratedLookingTmpPath), Is.True);
        });
    }

    [Test]
    public async Task ReconcileAsync_DeletesOnlyOldGeneratedProxyBakFiles()
    {
        string root = ProxyTestScope.CreateRoot();
        var store = new ProxyStore(root);
        string hashDirectory = new('c', 64);
        string agedBak = Path.Combine(root, hashDirectory, $"quarter.{Guid.NewGuid():N}.bak.mp4");
        string recentBak = Path.Combine(root, hashDirectory, $"quarter.{Guid.NewGuid():N}.bak.mp4");
        string unrelatedBak = Path.Combine(root, hashDirectory, "clip.bak.backup.mp4");
        Directory.CreateDirectory(Path.Combine(root, hashDirectory));
        foreach (string file in new[] { agedBak, recentBak, unrelatedBak })
            File.WriteAllBytes(file, [1, 2, 3]);
        File.SetLastWriteTimeUtc(agedBak, DateTime.UtcNow.AddHours(-25));

        await store.ReconcileAsync(CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(File.Exists(agedBak), Is.False, "an aged interrupted-regenerate backup should be reclaimed");
            Assert.That(File.Exists(recentBak), Is.True, "a recent backup may still be mid-regenerate; do not race it");
            Assert.That(File.Exists(unrelatedBak), Is.True, "a *.mp4 not matching the backup naming scheme must not be deleted");
        });
    }

    [Test]
    public async Task ReconcileAsync_OrphanCleanup_DeletesOnlyProxyShapedFinalFiles()
    {
        string root = ProxyTestScope.CreateRoot();
        var store = new ProxyStore(root);
        string hashDirectory = new('b', 64);
        DateTime aged = DateTime.UtcNow.AddHours(-25);

        string proxyOrphan = Path.Combine(root, hashDirectory, "quarter.mp4");
        string unrelatedTopLevel = Path.Combine(root, "archive.mp4");
        string wrongName = Path.Combine(root, hashDirectory, "render-final.mp4");
        Directory.CreateDirectory(Path.GetDirectoryName(proxyOrphan)!);
        foreach (string file in new[] { proxyOrphan, unrelatedTopLevel, wrongName })
        {
            File.WriteAllBytes(file, [1, 2, 3]);
            File.SetLastWriteTimeUtc(file, aged);
        }

        await store.ReconcileAsync(CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(File.Exists(proxyOrphan), Is.False, "an aged untracked proxy-shaped file should be reclaimed");
            Assert.That(File.Exists(unrelatedTopLevel), Is.True, "an unrelated *.mp4 under the store root must not be deleted");
            Assert.That(File.Exists(wrongName), Is.True, "an *.mp4 not matching the proxy filename pattern must not be deleted");
        });
    }

    [Test]
    public async Task ReconcileAsync_MarksReadyEntryStaleWhenSourceFingerprintChanges()
    {
        string root = ProxyTestScope.CreateRoot();
        var store = new ProxyStore(root);
        ProxyEntry entry = CreateEntry(root, "quarter.mp4");
        store.Register(entry);
        File.AppendAllBytes(entry.Source.AbsolutePath, [9]);
        File.SetLastWriteTimeUtc(entry.Source.AbsolutePath, DateTime.UtcNow.AddMinutes(1));

        await store.ReconcileAsync(CancellationToken.None);

        Assert.That(store.TryGet(entry.Source, entry.Preset)?.State, Is.EqualTo(ProxyState.Stale));
    }

    [Test]
    public void ReconcileAsync_WhenCancelled_ThrowsOperationCanceled()
    {
        string root = ProxyTestScope.CreateRoot();
        var store = new ProxyStore(root);
        store.Register(CreateEntry(root, "quarter.mp4"));
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        Assert.That(async () => await store.ReconcileAsync(cts.Token),
            Throws.InstanceOf<OperationCanceledException>());
    }

    [Test]
    public void TryTransition_ToNonReadyState_PreservesGeneratedAtUtc()
    {
        string root = ProxyTestScope.CreateRoot();
        var store = new ProxyStore(root);
        DateTime generatedAt = DateTime.UtcNow.AddHours(-3);
        ProxyEntry entry = CreateEntry(root, "quarter.mp4") with { GeneratedAtUtc = generatedAt };
        store.Register(entry);

        bool ok = store.TryTransition(entry.Source, entry.Preset, ProxyState.Stale);

        Assert.Multiple(() =>
        {
            Assert.That(ok, Is.True);
            Assert.That(store.TryGet(entry.Source, entry.Preset)?.GeneratedAtUtc, Is.EqualTo(generatedAt));
        });
    }

    [Test]
    public void TryTransition_IntoReadyState_RefreshesGeneratedAtUtc()
    {
        string root = ProxyTestScope.CreateRoot();
        var store = new ProxyStore(root);
        DateTime generatedAt = DateTime.UtcNow.AddHours(-3);
        ProxyEntry generating = CreateEntry(root, "quarter.mp4") with
        {
            State = ProxyState.Generating,
            GeneratedAtUtc = generatedAt,
        };
        store.Register(generating);

        bool ok = store.TryTransition(generating.Source, generating.Preset, ProxyState.Ready);

        Assert.Multiple(() =>
        {
            Assert.That(ok, Is.True);
            Assert.That(store.TryGet(generating.Source, generating.Preset)?.GeneratedAtUtc, Is.GreaterThan(generatedAt));
        });
    }

    [Test]
    public void Register_WhenIndexUnreadable_PreservesExistingInMemoryEntries()
    {
        string root = ProxyTestScope.CreateRoot();
        var store = new ProxyStore(root);
        ProxyEntry first = CreateEntry(root, "quarter.mp4");
        store.Register(first);

        File.WriteAllText(Path.Combine(root, "index.json"), "{corrupt");

        ProxyEntry second = CreateEntry(root, "half.mp4");
        store.Register(second);

        IReadOnlyList<ProxyEntry> entries = store.Enumerate();
        Assert.Multiple(() =>
        {
            Assert.That(entries, Has.Member(first));
            Assert.That(entries, Has.Member(second));
        });
    }

    [Test]
    public void Construct_WithCorruptIndex_RepairsIndexOnDiskFromSidecars()
    {
        string root = ProxyTestScope.CreateRoot();
        ProxyEntry entry = CreateEntry(root, "hash/quarter.mp4");
        WriteSidecar(root, entry);
        File.WriteAllText(Path.Combine(root, "index.json"), "{not valid json");

        var store = new ProxyStore(root);

        string repairedJson = File.ReadAllText(Path.Combine(root, "index.json"));
        ProxyStoreIndex? repaired = JsonSerializer.Deserialize<ProxyStoreIndex>(repairedJson, s_jsonOptions);

        Assert.Multiple(() =>
        {
            Assert.That(store.TryGet(entry.Source, entry.Preset), Is.EqualTo(entry));
            Assert.That(repaired, Is.Not.Null, "index.json must be valid JSON after the rebuild");
            Assert.That(repaired!.Version, Is.EqualTo(ProxyStoreIndex.CurrentVersion));
            Assert.That(repaired.Entries, Has.Member(entry));
            Assert.That(store.IsPersistenceDegraded, Is.False, "the repaired index must not leave the store degraded");
        });
    }

    // A sidecar adopted by background reconciliation (after services are exposed) must raise Changed
    // so an already-loaded tab/preview reloads the recovered proxy instead of waiting for a manual
    // refresh.
    [Test]
    public async Task ReconcileAsync_AdoptedSidecar_RaisesRegisteredChangedEvent()
    {
        string root = ProxyTestScope.CreateRoot();
        var store = new ProxyStore(root);
        ProxyEntry entry = CreateEntry(root, "hash/quarter.mp4");
        WriteSidecar(root, entry);

        var registered = new List<(ProxyFingerprint Source, ProxyPreset Preset)>();
        store.Changed += (_, e) =>
        {
            if (e.Kind == ProxyStoreChangeKind.Registered)
                registered.Add((e.Source, e.Preset));
        };

        await store.ReconcileAsync(CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(store.TryGet(entry.Source, entry.Preset), Is.EqualTo(entry));
            Assert.That(registered, Does.Contain((entry.Source, entry.Preset)));
        });
    }

    [Test]
    public void LoadIndex_DoesNotRestoreVersion4ProxiesFromIndexOrSidecar()
    {
        string root = ProxyTestScope.CreateRoot();
        ProxyEntry entry = CreateEntry(root, "hash/quarter.mp4");
        var oldIndex = new ProxyStoreIndex
        {
            Version = 4,
            Entries = [entry],
        };
        File.WriteAllText(Path.Combine(root, "index.json"), JsonSerializer.Serialize(oldIndex, s_jsonOptions));
        WriteSidecar(root, entry, oldIndex.Version);

        var store = new ProxyStore(root);
        string indexJson = File.ReadAllText(Path.Combine(root, "index.json"));

        Assert.Multiple(() =>
        {
            Assert.That(store.TryGet(entry.Source, entry.Preset), Is.Null);
            Assert.That(indexJson, Does.Contain($"\"version\": {ProxyStoreIndex.CurrentVersion}"));
            Assert.That(indexJson, Does.Not.Contain(entry.ProxyFileRelative));
        });
    }

    [Test]
    public async Task ReconcileAsync_IgnoresPreviousSourceMetadataVersion()
    {
        string root = ProxyTestScope.CreateRoot();
        ProxyEntry entry = CreateEntry(root, "hash/quarter.mp4");
        WriteSidecar(root, entry, ProxySourceMetadata.CurrentVersion - 1);

        var store = new ProxyStore(root);
        await store.ReconcileAsync(CancellationToken.None);

        Assert.That(store.TryGet(entry.Source, entry.Preset), Is.Null);
    }

    [Test]
    public void Register_AllowsConcurrentDistinctKeys()
    {
        string root = ProxyTestScope.CreateRoot();
        var store = new ProxyStore(root);
        ProxyEntry first = CreateEntry(root, "first.mp4");
        ProxyEntry second = CreateEntry(root, "second.mp4");

        Parallel.Invoke(
            () => store.Register(first),
            () => store.Register(second));

        Assert.Multiple(() =>
        {
            Assert.That(store.TryGet(first.Source, first.Preset), Is.EqualTo(first));
            Assert.That(store.TryGet(second.Source, second.Preset), Is.EqualTo(second));
        });
    }

    [Test]
    public async Task Register_ReplacesTheOtherSnapshot_AndReconcileRecoversSidecars()
    {
        string root = ProxyTestScope.CreateRoot();
        var firstStore = new ProxyStore(root);
        var secondStore = new ProxyStore(root);
        ProxyEntry first = CreateEntry(root, "first/quarter.mp4");
        ProxyEntry second = CreateEntry(root, "second/quarter.mp4");
        WriteSidecar(root, first);
        WriteSidecar(root, second);

        firstStore.Register(first);
        secondStore.Register(second);

        var reloaded = new ProxyStore(root);
        Assert.That(reloaded.TryGet(first.Source, first.Preset), Is.Null);
        await reloaded.ReconcileAsync(CancellationToken.None);
        var reconciled = new ProxyStore(root);
        Assert.Multiple(() =>
        {
            Assert.That(reloaded.TryGet(first.Source, first.Preset), Is.EqualTo(first));
            Assert.That(reloaded.TryGet(second.Source, second.Preset), Is.EqualTo(second));
            Assert.That(reconciled.TryGet(first.Source, first.Preset), Is.EqualTo(first));
            Assert.That(reconciled.TryGet(second.Source, second.Preset), Is.EqualTo(second));
        });
    }

    [Test]
    public void LoadIndex_IgnoresReadyEntryWithInvalidSize()
    {
        string root = ProxyTestScope.CreateRoot();
        ProxyEntry entry = CreateEntry(root, "hash/quarter.mp4") with
        {
            ProxyFileSizeBytes = 0,
        };
        var index = new ProxyStoreIndex { Entries = [entry] };
        File.WriteAllText(Path.Combine(root, "index.json"), JsonSerializer.Serialize(index, s_jsonOptions));

        var store = new ProxyStore(root);

        Assert.That(store.TryGet(entry.Source, entry.Preset), Is.Null);
    }

    [Test]
    public async Task ReconcileAsync_PreservesFailedEntryWithoutProxyFile()
    {
        string root = ProxyTestScope.CreateRoot();
        var store = new ProxyStore(root);
        ProxyEntry ready = CreateEntry(root, "hash/quarter.mp4");
        ProxyEntry failed = ready with
        {
            State = ProxyState.Failed,
            ProxyFileRelative = "hash/failed.mp4",
            ProxyFileSizeBytes = 0,
            OriginalLogicalFrameSize = PixelSize.Empty,
            ProxyDecodedFrameSize = PixelSize.Empty,
            FailureReason = "decode failed",
        };
        store.Register(failed);

        await store.ReconcileAsync(CancellationToken.None);

        Assert.That(store.TryGet(failed.Source, failed.Preset), Is.EqualTo(failed));
    }

    [Test]
    public async Task ReconcileAsync_ReplacesFailedIndexEntryWithRecoveredReadySidecar()
    {
        string root = ProxyTestScope.CreateRoot();
        var store = new ProxyStore(root);
        ProxyEntry ready = CreateEntry(root, "hash/quarter.mp4");
        ProxyEntry failed = ready with
        {
            State = ProxyState.Failed,
            ProxyFileRelative = "hash/failed.mp4",
            ProxyFileSizeBytes = 0,
            OriginalLogicalFrameSize = PixelSize.Empty,
            ProxyDecodedFrameSize = PixelSize.Empty,
            FailureReason = "decode failed",
        };
        store.Register(failed);
        WriteSidecar(root, ready);
