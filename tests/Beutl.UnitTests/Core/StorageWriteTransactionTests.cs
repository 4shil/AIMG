using Beutl.ProjectSystem;
using Beutl.Serialization;
using Beutl.UnitTests.TestInfrastructure;

namespace Beutl.UnitTests.Core;

[TestFixture]
public class StorageWriteTransactionTests
{
    private string _directory = null!;

    [SetUp]
    public void SetUp()
    {
        _directory = Path.Combine(Path.GetTempPath(), "beutl-storage-transaction-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_directory);
    }

    [TearDown]
    public void TearDown() => Directory.Delete(_directory, true);

    [Test]
    public void StoreToUri_SkipsUnchangedBytes_ButWritesChangedAndMissingFiles()
    {
        string path = PathOf("unchanged.belm");
        var element = new Element { Name = { Value = "before" }, Uri = new Uri(path) };
        CoreSerializer.StoreToUri(element, element.Uri);
        File.SetLastWriteTimeUtc(path, new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc));
        DateTime lastWrite = File.GetLastWriteTimeUtc(path);
        byte[] original = File.ReadAllBytes(path);
        int replacements = 0;
        using var faults = StorageWriteTransaction.InjectFaultsForTesting((step, target) =>
        {
            if (step == StorageWriteStep.Replace && target == path) replacements++;
        });

        CoreSerializer.StoreToUri(element, element.Uri);

        Assert.That(replacements, Is.Zero);
        Assert.That(File.GetLastWriteTimeUtc(path), Is.EqualTo(lastWrite));
        Assert.That(File.ReadAllBytes(path), Is.EqualTo(original));

        element.Name.Value = "after";
        CoreSerializer.StoreToUri(element, element.Uri);
        Assert.That(replacements, Is.EqualTo(1));
        Assert.That(CoreSerializer.RestoreFromUri<Element>(element.Uri).Name.Value, Is.EqualTo("after"));

        File.Delete(path);
        CoreSerializer.StoreToUri(element, element.Uri);
        Assert.That(replacements, Is.EqualTo(2));
        Assert.That(CoreSerializer.RestoreFromUri<Element>(element.Uri).Name.Value, Is.EqualTo("after"));
        Assert.That(Directory.GetFiles(_directory, "*.tmp"), Is.Empty);
    }

    [Test]
    public void StoreToUri_UnchangedSceneStillSavesChangedElementAndUpdatesProjectStamp()
    {
        var project = new Project { Uri = new Uri(PathOf("project.bep")) };
        var scene = new Scene { Uri = new Uri(PathOf("scene.scene")) };
        var element = new Element { Uri = new Uri(PathOf("element.belm")), Name = { Value = "before" } };
        scene.Children.Add(element);
        project.Items.Add(scene);
        CoreSerializer.StoreToUri(project, project.Uri);
        byte[] projectBytes = File.ReadAllBytes(project.Uri.LocalPath);
        File.SetLastWriteTimeUtc(project.Uri.LocalPath, new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc));
        DateTime projectStamp = File.GetLastWriteTimeUtc(project.Uri.LocalPath);
        var replaced = new List<string>();
        using var faults = StorageWriteTransaction.InjectFaultsForTesting((step, path) =>
        {
            if (step == StorageWriteStep.Replace) replaced.Add(path);
        });

        element.Name.Value = "after";
        CoreSerializer.StoreToUri(project, project.Uri);

        Assert.That(replaced, Is.EquivalentTo(new[] { element.Uri.LocalPath, project.Uri.LocalPath }));
        Assert.That(File.GetLastWriteTimeUtc(project.Uri.LocalPath), Is.GreaterThan(projectStamp));
        Assert.That(File.ReadAllBytes(project.Uri.LocalPath), Is.EqualTo(projectBytes));
        Assert.That(CoreSerializer.RestoreFromUri<Element>(element.Uri).Name.Value, Is.EqualTo("after"));
    }

    [Test]
    public void Commit_KeepsEveryReplacementAndCreatedFile()
    {
        string existing = CreateFile("existing.json", "before");
        string created = PathOf("created.json");

        using (StorageWriteTransaction transaction = StorageWriteTransaction.Begin())
        {
            Replace(existing, "after");
            Replace(created, "new");
            transaction.Commit();
        }

        Assert.Multiple(() =>
        {
            Assert.That(File.ReadAllText(existing), Is.EqualTo("after"));
            Assert.That(File.ReadAllText(created), Is.EqualTo("new"));
            Assert.That(StorageWriteTransaction.Current, Is.Null);
            Assert.That(Directory.GetFiles(_directory, "*.tmp"), Is.Empty);
        });
    }

    [TestCase(UnixFileMode.UserRead | UnixFileMode.UserWrite)]
    [TestCase(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead)]
    [TestCase(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.GroupWrite)]
    public void StoreToUri_KeepsTemporaryBytesPrivateAndPreservesCurrentPermissions(UnixFileMode expectedMode)
    {
        if (OperatingSystem.IsWindows())
        {
            Assert.Ignore("Unix permissions are required.");
            return;
        }
        string path = PathOf("private.bep");
        var project = new Project { Name = { Value = "before" }, Uri = new Uri(path) };
        CoreSerializer.StoreToUri(project, project.Uri);
        File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        bool inspected = false;
        using var faults = StorageWriteTransaction.InjectFaultsForTesting((step, target) =>
        {
            if (OperatingSystem.IsWindows() || step != StorageWriteStep.Replace || target != path) return;
            string temporary = Directory.GetFiles(_directory, "private.bep.*.tmp").Single();
            Assert.That(File.GetUnixFileMode(temporary), Is.EqualTo(UnixFileMode.UserRead | UnixFileMode.UserWrite));
            Assert.That(File.ReadAllText(temporary), Does.Contain("after"));
            // The publisher must observe a permission change made while serialization ran.
            File.SetUnixFileMode(path, expectedMode);
            inspected = true;
        });
        project.Name.Value = "after";

        CoreSerializer.StoreToUri(project, project.Uri);

        Assert.That(inspected, Is.True);
        Assert.That(File.GetUnixFileMode(path), Is.EqualTo(expectedMode));
        Assert.That(CoreSerializer.RestoreFromUri<Project>(project.Uri).Name.Value, Is.EqualTo("after"));
        Assert.That(Directory.GetFiles(_directory, "*.tmp"), Is.Empty);
    }

    [TestCase(false)]
    [TestCase(true)]
    public void Rollback_RestoresOriginalBytesAndPermissions(bool destinationRemoved)
    {
        if (OperatingSystem.IsWindows())
        {
            Assert.Ignore("Unix permissions are required.");
            return;
        }
        string path = CreateFile("private.json", "original");
        const UnixFileMode mode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.GroupWrite;
        File.SetUnixFileMode(path, mode);
        using var transaction = StorageWriteTransaction.Begin();
        Replace(path, "changed");
        if (destinationRemoved) File.Delete(path);
        else File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);

        Assert.That(transaction.Rollback(), Is.True);

        Assert.That(File.ReadAllText(path), Is.EqualTo("original"));
        Assert.That(File.GetUnixFileMode(path), Is.EqualTo(mode));
        Assert.That(Directory.GetFiles(_directory, "*.tmp"), Is.Empty);
    }

    [Test]
    public void AutoSave_PreservesPrivateElementPermissions()
    {
        if (OperatingSystem.IsWindows())
        {
            Assert.Ignore("Unix permissions are required.");
            return;
        }
        string path = PathOf("private.belm");
        var scene = new Beutl.ProjectSystem.Scene(64, 64, "scene");
        var element = new Beutl.ProjectSystem.Element { Uri = new Uri(path), Length = { Value = MediaTime.FromSeconds(2) } };
        scene.Children.Add(element);
        CoreSerializer.StoreToUri(element, element.Uri);
        const UnixFileMode mode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        File.SetUnixFileMode(path, mode);
        element.Start.Value = MediaTime.FromSeconds(1);
        using var autoSave = new Beutl.Editor.AutoSaveService();

        autoSave.SaveObjects([element]);

        Assert.That(File.GetUnixFileMode(path), Is.EqualTo(mode));
        Assert.That(CoreSerializer.RestoreFromUri<Beutl.ProjectSystem.Element>(element.Uri).Start.Value,
            Is.EqualTo(MediaTime.FromSeconds(1)));
    }

    [Test]
    public void Rollback_RestoresReplacedBytesAndRemovesCreatedFiles()
    {
        string existing = CreateFile("existing.json", "before");
        string created = PathOf("nested", "created.json");
        bool restored;

        using (StorageWriteTransaction transaction = StorageWriteTransaction.Begin())
        {
            Replace(existing, "first");
            Replace(existing, "second");
            Directory.CreateDirectory(Path.GetDirectoryName(created)!);
            Replace(created, "new", overwrite: false);
            Replace(created, "newer");
            restored = transaction.Rollback();
        }

        Assert.Multiple(() =>
        {
            Assert.That(restored, Is.True);
            Assert.That(File.ReadAllText(existing), Is.EqualTo("before"));
            Assert.That(File.Exists(created), Is.False);
            Assert.That(StorageWriteTransaction.Current, Is.Null);
            Assert.That(Directory.GetFiles(_directory, "*.tmp", SearchOption.AllDirectories), Is.Empty);
        });
    }

    [TestCase(false)]
    [TestCase(true)]
    public void Rollback_RestoresADeletedFileLikeAReplacedOne(bool restoreFails)
    {
        string path = CreateFile("deleted.json", "before");
        const UnixFileMode mode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead;
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(path, mode);
        using IDisposable faults = StorageWriteTransaction.InjectFaultsForTesting((step, file) =>
        {
            if (restoreFails && step == StorageWriteStep.Restore && file == path)
                throw new IOException("The folder is locked.");
        });
        bool restored;

        using (StorageWriteTransaction transaction = StorageWriteTransaction.Begin())
        {
            StorageWriteTransaction.Delete(path);
            Assert.That(File.Exists(path), Is.False);
            restored = transaction.Rollback();
        }

        Assert.Multiple(() =>
        {
            Assert.That(restored, Is.EqualTo(!restoreFails), "A failed restore is part of the rollback's result.");
            Assert.That(File.Exists(path), Is.EqualTo(!restoreFails));
            if (!restoreFails)
            {
                Assert.That(File.ReadAllText(path), Is.EqualTo("before"));
                if (!OperatingSystem.IsWindows()) Assert.That(File.GetUnixFileMode(path), Is.EqualTo(mode));
            }
        });
    }

    [Test]
    public void Rollback_RestoresTheOriginalBytesOfAFileJournaledThroughTwoSpellings()
    {
        // A link stands in for another case on a case-insensitive volume: two spellings, one file.
        string realDirectory = Directory.CreateDirectory(PathOf("real")).FullName;
        string aliasDirectory = PathOf("alias");
        SymbolicLinks.CreateOrIgnore(aliasDirectory, realDirectory, directory: true);

        string existing = CreateFile(Path.Combine("real", "existing.belm"), "before");
        string existingAlias = Path.Combine(aliasDirectory, "existing.belm");
        string created = Path.Combine(realDirectory, "created.belm");
        string createdAlias = Path.Combine(aliasDirectory, "created.belm");

        using (StorageWriteTransaction transaction = StorageWriteTransaction.Begin())
        {
            Replace(existing, "first");
            Replace(existingAlias, "second");
            Replace(created, "new", overwrite: false);
            Replace(createdAlias, "newer");
            Assert.That(transaction.Rollback(), Is.True);
        }

        Assert.Multiple(() =>
        {
            Assert.That(File.ReadAllText(existing), Is.EqualTo("before"));
            Assert.That(File.Exists(created), Is.False);
        });
    }

    [Test]
    public void Rollback_RestoresTheCompatibilityGateAfterEveryOtherFile()
    {
        string gate = CreateFile("project.bep", "gate-before");
        string first = CreateFile("first.belm", "first-before");
        string second = CreateFile("second.belm", "second-before");
        var restorations = new List<string>();
        using IDisposable faults = StorageWriteTransaction.InjectFaultsForTesting((step, path) =>
        {
            if (step == StorageWriteStep.Restore)
                restorations.Add(path);
        });

        using (StorageWriteTransaction transaction = StorageWriteTransaction.Begin())
        {
            Replace(first, "first-after");
            Replace(gate, "gate-after", isCompatibilityGate: true);
            Replace(second, "second-after");
            Assert.That(transaction.Rollback(), Is.True);
        }

        Assert.Multiple(() =>
        {
            // Newest first, except the gate, which waits for every other file.
            Assert.That(restorations, Is.EqualTo(new[] { second, first, gate }));
            Assert.That(File.ReadAllText(gate), Is.EqualTo("gate-before"));
            Assert.That(File.ReadAllText(first), Is.EqualTo("first-before"));
            Assert.That(File.ReadAllText(second), Is.EqualTo("second-before"));
        });
    }

    [Test]
    public void Rollback_RetainsTheCompatibilityGateWhenAnotherFileCannotBeRestored()
    {
        string gate = CreateFile("project.bep", "gate-before");
        string unrestorable = CreateFile("first.belm", "first-before");
        string restorable = CreateFile("second.belm", "second-before");
        string created = PathOf("third.belm");
        using IDisposable faults = StorageWriteTransaction.InjectFaultsForTesting((step, path) =>
        {
            if (step == StorageWriteStep.Restore && path == unrestorable)
                throw new IOException("The sidecar is locked.");
        });

        using (StorageWriteTransaction transaction = StorageWriteTransaction.Begin())
        {
            Replace(gate, "gate-after", isCompatibilityGate: true);
            Replace(unrestorable, "first-after");
            Replace(restorable, "second-after");
            Replace(created, "third");
            Assert.That(transaction.Rollback(), Is.False);
        }

        Assert.Multiple(() =>
        {
            Assert.That(File.ReadAllText(gate), Is.EqualTo("gate-after"));
            Assert.That(File.ReadAllText(unrestorable), Is.EqualTo("first-after"));
            Assert.That(File.ReadAllText(restorable), Is.EqualTo("second-before"));
            Assert.That(File.Exists(created), Is.False);
        });
    }

    [Test]
    public void Rollback_ReportsACompatibilityGateThatCannotBeRestored()
    {
        string gate = CreateFile("project.bep", "gate-before");
        string sidecar = CreateFile("element.belm", "sidecar-before");
        using IDisposable faults = StorageWriteTransaction.InjectFaultsForTesting((step, path) =>
        {
            if (step == StorageWriteStep.Restore && path == gate)
                throw new IOException("The project file is locked.");
        });

        using (StorageWriteTransaction transaction = StorageWriteTransaction.Begin())
        {
            Replace(gate, "gate-after", isCompatibilityGate: true);
            Replace(sidecar, "sidecar-after");
            Assert.That(transaction.Rollback(), Is.False);
        }

        Assert.Multiple(() =>
        {
            Assert.That(File.ReadAllText(gate), Is.EqualTo("gate-after"));
            Assert.That(File.ReadAllText(sidecar), Is.EqualTo("sidecar-before"));
        });
    }

    [Test]
    public void StoreToUri_TreatsAProjectFileAsTheCompatibilityGate()
    {
        string projectPath = CreateFile("project.bep", "project-before");
        string sidecar = CreateFile("element.belm", "sidecar-before");
        var project = new Project { Uri = new Uri(projectPath) };
        using IDisposable faults = StorageWriteTransaction.InjectFaultsForTesting((step, path) =>
        {
            if (step == StorageWriteStep.Restore && path == sidecar)
                throw new IOException("The sidecar is locked.");
        });

        using (StorageWriteTransaction transaction = StorageWriteTransaction.Begin())
        {
            CoreSerializer.StoreToUri(project, project.Uri, CoreSerializationMode.Write);
            Replace(sidecar, "sidecar-after");
            Assert.That(transaction.Rollback(), Is.False);
        }

        Assert.That(File.ReadAllText(projectPath), Is.Not.EqualTo("project-before"));
    }

    [Test]
    public void FailedMoves_AreNotJournaled()
    {
        string collision = CreateFile("collision.belm", "theirs");
