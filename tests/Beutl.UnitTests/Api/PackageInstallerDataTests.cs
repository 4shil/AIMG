using System.Runtime.Versioning;
using Beutl.Api.Services;
using NuGet.Packaging.Core;
using NuGet.Versioning;

namespace Beutl.UnitTests.Api;

[TestFixture]
[NonParallelizable]
public partial class PackageInstallerDataTests : PackageInstallerFixture
{
    [Test]
    public void FailedCommitRecord_PreservesPublishedPayloadAndRecoversRegistration()
    {
        const string name = "Beutl.Package.DataTest.CommitRecord";
        LocalPackage old = CreateDataPackage(name, [PackageKinds.MaterialTag, PackageKinds.TemplateTag], "1.0.0",
            [("materials/item.txt", "old"), ("templates/item.txt", "old")]);
        LocalPackage current = CreateDataPackage(name, [PackageKinds.MaterialTag, PackageKinds.TemplateTag], "2.0.0",
            [("materials/item.txt", "new"), ("templates/item.txt", "new")]);
        _installer.InstallDataPackage(old);
        _repository.UpgradePackagesAndDeferNotifications(new PackageIdentity(name, NuGetVersion.Parse("1.0.0")))();
        string? staging = null;
        _installer.AfterDataInstallStep = step =>
        {
            if (step != "registered") return;
            staging = Directory.GetDirectories(Helper.AppRoot, ".data-install-*").Single();
            Track(staging);
            Directory.CreateDirectory(Path.Combine(staging, "install.json.tmp"));
        };
        using (var deployment = _installer.PrepareDataPackage(current, CancellationToken.None))
            Assert.DoesNotThrow(() => deployment.Commit(() => _repository.UpgradePackagesAndDeferNotifications(new PackageIdentity(name, NuGetVersion.Parse("2.0.0")))()));
        _installer.AfterDataInstallStep = null;
        Assert.That(staging, Is.Not.Null);
        Assert.That(File.ReadAllText(Path.Combine(MaterialsDirectoryOf(name), "item.txt")), Is.EqualTo("new"));
        Assert.That(_repository.ExistsPackage(name, "2.0.0"), Is.True);
        Assert.Throws<IOException>(() => _installer.InstallDataPackage(current), "Pending recovery must prevent another publication.");
        Assert.Throws<IOException>(() => _installer.UninstallDataPackage(name));

        Directory.Delete(Path.Combine(staging!, "install.json.tmp"));
        PackageInstaller.RecoverDataPackageInstalls(_repository);
        Assert.That(Directory.Exists(staging), Is.False);
        Assert.That(File.ReadAllText(Path.Combine(TemplatesDirectoryOf(name), "item.txt")), Is.EqualTo("new"));
        Assert.That(_repository.ExistsPackage(name, "2.0.0"), Is.True);
    }

    [Test]
    public void RegistrationFailure_RestoresBothPayloadsAndCleansJournal()
    {
        const string name = "Beutl.Package.DataTest.RegistrationRollback";
        LocalPackage old = CreateDataPackage(name, [PackageKinds.MaterialTag, PackageKinds.TemplateTag], "1.0.0",
            [("materials/item.txt", "old"), ("templates/item.txt", "old")]);
        LocalPackage current = CreateDataPackage(name, [PackageKinds.MaterialTag, PackageKinds.TemplateTag], "2.0.0",
            [("materials/item.txt", "new"), ("templates/item.txt", "new")]);
        _installer.InstallDataPackage(old);
        using (var deployment = _installer.PrepareDataPackage(current, CancellationToken.None))
            Assert.Throws<IOException>(() => deployment.Commit(() => throw new IOException("Registration failed.")));
        Assert.That(File.ReadAllText(Path.Combine(MaterialsDirectoryOf(name), "item.txt")), Is.EqualTo("old"));
        Assert.That(File.ReadAllText(Path.Combine(TemplatesDirectoryOf(name), "item.txt")), Is.EqualTo("old"));
        Assert.That(Directory.GetDirectories(Helper.AppRoot, ".data-install-*"), Is.Empty);
    }

    [Test]
    public void HeldPublicationLock_PreventsNewWrites()
    {
        const string name = "Beutl.Package.DataTest.PublicationLock";
        LocalPackage package = CreateDataPackage(name, PackageKinds.MaterialTag, ("materials/item.txt", "new"));
        using var held = new FileStream(Path.Combine(Helper.AppRoot, ".data-install.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        Assert.Throws<IOException>(() => _installer.InstallDataPackage(package));
        Assert.That(Directory.Exists(MaterialsDirectoryOf(name)), Is.False);
    }

    [Test]
    public void CancellationAfterStaging_LeavesPublishedDataAndRegistrationUnchanged()
    {
        const string name = "Beutl.Package.DataTest.CancelStaged";
        LocalPackage old = CreateDataPackage(name, PackageKinds.MaterialTag, "1.0.0", [("materials/data.txt", "old")]);
        LocalPackage current = CreateDataPackage(name, PackageKinds.MaterialTag, "2.0.0", [("materials/data.txt", "new")]);
        _repository.UpgradePackagesAndDeferNotifications(new PackageIdentity(name, NuGetVersion.Parse("1.0.0")))();
        _installer.InstallDataPackage(old);
        using var cancellation = new CancellationTokenSource();
        using (var deployment = _installer.PrepareDataPackage(current, cancellation.Token))
        {
            Assert.That(Directory.GetDirectories(Helper.AppRoot, ".data-install-*"), Is.Not.Empty);
            cancellation.Cancel();
            Assert.Throws<OperationCanceledException>(deployment.Commit);
            Assert.That(File.ReadAllText(Path.Combine(MaterialsDirectoryOf(name), "data.txt")), Is.EqualTo("old"));
            Assert.That(_repository.ExistsPackage(name, "2.0.0"), Is.False);
        }
        Assert.That(Directory.GetDirectories(Helper.AppRoot, ".data-install-*"), Is.Empty);
    }

    [Test]
    public void CancellationAfterPublication_DoesNotRevertACommittedDeployment()
    {
        const string name = "Beutl.Package.DataTest.CancelCommitted";
        LocalPackage package = CreateDataPackage(name, PackageKinds.MaterialTag, ("materials/data.txt", "committed"));
        using var cancellation = new CancellationTokenSource();
        using (var deployment = _installer.PrepareDataPackage(package, cancellation.Token))
        {
            deployment.Commit();
            cancellation.Cancel();
            _repository.UpgradePackagesAndDeferNotifications(new PackageIdentity(name, NuGetVersion.Parse("1.0.0")))();
        }
        Assert.That(File.ReadAllText(Path.Combine(MaterialsDirectoryOf(name), "data.txt")), Is.EqualTo("committed"));
        Assert.That(_repository.ExistsPackage(name, "1.0.0"), Is.True);
    }

    [TestCase("{")]
    [TestCase("null")]
    [TestCase("{}")]
    [TestCase("[]")]
    [TestCase("directory")]
    public void InvalidOwnerMarker_DoesNotAuthorizeLegacyReplacementOrDeletion(string contents)
    {
        const string name = "Beutl.Package.DataTest.InvalidOwner";
        LocalPackage package = CreateDataPackage(name, PackageKinds.MaterialTag, ("materials/new.txt", "package"));
        WriteNuspec(package, PackageKinds.MaterialTag);
        _repository.UpgradePackagesAndDeferNotifications(new PackageIdentity(name, NuGetVersion.Parse("1.0.0")))();
        string directory = MaterialsDirectoryOf(name);
        Directory.CreateDirectory(directory);
        string userFile = Path.Combine(directory, "mine.txt");
        File.WriteAllText(userFile, "user data");
        string marker = Path.Combine(directory, ".beutl-package-owner");
        if (contents == "directory") Directory.CreateDirectory(marker);
        else File.WriteAllText(marker, contents);

        Assert.Throws<IOException>(() => _installer.InstallDataPackage(package));
        Assert.That(_installer.UninstallDataPackage(name), Is.True);
        Assert.That(File.ReadAllText(userFile), Is.EqualTo("user data"));

        // Only actual absence enables the legacy fallback.
        if (contents == "directory") Directory.Delete(marker);
        else File.Delete(marker);
        Assert.DoesNotThrow(() => _installer.InstallDataPackage(package));
        Assert.That(File.Exists(userFile), Is.False);
        Assert.That(File.ReadAllText(Path.Combine(directory, "new.txt")), Is.EqualTo("package"));
    }

    [TestCase(false)]
    [TestCase(true)]
    public void FailedPayloadRepair_PreservesRetryStateAndProcessesOtherPackages(bool clean)
    {
        const string name = "Beutl.Package.DataTest.RepairFailure";
        var oldId = new PackageIdentity(name, NuGetVersion.Parse("1.0.0"));
        var newId = new PackageIdentity(name, NuGetVersion.Parse("2.0.0"));
        LocalPackage old = CreateDataPackage(name, PackageKinds.MaterialTag, "1.0.0", [("materials/item.txt", "old")]);
        LocalPackage current = CreateDataPackage(name, PackageKinds.MaterialTag, "2.0.0", [("materials/item.txt", "new")]);
        WriteNuspec(old, PackageKinds.MaterialTag);
        LocalPackage other = CreateDataPackage(name + ".Other", PackageKinds.MaterialTag, ("materials/other.txt", "other"));
        var otherId = new PackageIdentity(other.Name, NuGetVersion.Parse(other.Version));
        RestoreRegistrations(oldId, newId, otherId);
        _installer.InstallDataPackage(current);
        _installer.InstallDataPackage(other);
        PackageIdentity[] removed = [newId, otherId];
        IReadOnlyList<string> failures;
        using (var blocked = new FileStream(Path.Combine(old.InstalledPath!, "materials/item.txt"), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            if (clean)
            {
                var context = new PackageCleanContext(removed, 1);
                _installer.Clean(context, new Progress<double>());
                failures = context.FailedPackages;
            }
            else
            {
                var context = new PackageUninstallContext(newId, current.InstalledPath) { UnnecessaryPackages = removed };
                _installer.Uninstall(context, new Progress<double>());
                failures = context.FailedPackages;
            }
        }
        Assert.That(failures, Is.EquivalentTo(new[] { current.InstalledPath }));
        Assert.That(Directory.Exists(current.InstalledPath), Is.True);
        Assert.That(_repository.ExistsPackage(name, "2.0.0"), Is.True);
        Assert.That(File.ReadAllText(Path.Combine(MaterialsDirectoryOf(name), "item.txt")), Is.EqualTo("new"));
        Assert.That(Directory.Exists(other.InstalledPath), Is.False);
        Assert.That(Directory.Exists(MaterialsDirectoryOf(other.Name)), Is.False);
    }

    [Test]
    public void UninstallOldIdentityKeepsCurrentPayload()
    {
        const string name = "Beutl.Package.DataTest.UninstallOld";
        var oldId = new PackageIdentity(name, NuGetVersion.Parse("1.0.0"));
        var newId = new PackageIdentity(name, NuGetVersion.Parse("2.0.0"));
        LocalPackage old = CreateDataPackage(name, [PackageKinds.MaterialTag], "1.0.0", [("materials/a.png", "old")]);
        LocalPackage current = CreateDataPackage(name, [PackageKinds.MaterialTag], "2.0.0", [("materials/a.png", "new")]);
        _repository.UpgradePackagesAndDeferNotifications(newId)();
        _installer.InstallDataPackage(current);
        _installer.Uninstall(new PackageUninstallContext(oldId, old.InstalledPath) { UnnecessaryPackages = [oldId] }, new Progress<double>());
        Assert.That(_repository.ExistsPackage(newId), Is.True);
        Assert.That(File.Exists(Path.Combine(MaterialsDirectoryOf(name), "a.png")), Is.True, "Current version still owns this material");
    }

    [Test]
    public void FailedInstallKeepsPreviousPayload()
    {
        const string name = "Beutl.Package.DataTest.InstallFailure";
        LocalPackage old = CreateDataPackage(name, [PackageKinds.MaterialTag], "1.0.0", [("materials/a.png", "old")]);
        LocalPackage current = CreateDataPackage(name, [PackageKinds.MaterialTag], "2.0.0", [("materials/a.png", "new")]);
        _installer.InstallDataPackage(old);
        string unreadable = Path.Combine(current.InstalledPath!, "materials", "a.png");
        using (new FileStream(unreadable, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            Assert.Throws<IOException>(() => _installer.InstallDataPackage(current));
        }
        Assert.That(File.Exists(Path.Combine(MaterialsDirectoryOf(name), "a.png")), Is.True, "Failed update must preserve the installed material");
    }

    [Test]
    public void FailedSecondPayloadPublicationRestoresFirstPayload()
    {
        const string name = "Beutl.Package.DataTest.PublishRollback";
        LocalPackage old = CreateDataPackage(name, PackageKinds.MaterialTag, ("materials/a.png", "old"));
        _installer.InstallDataPackage(old);
        LocalPackage current = CreateDataPackage(name, [PackageKinds.MaterialTag, PackageKinds.TemplateTag],
            "2.0.0", [("materials/a.png", "new"), ("templates/title.json", "new")]);
        string obstruction = TemplatesDirectoryOf(name);
        Directory.CreateDirectory(Path.GetDirectoryName(obstruction)!);
        File.WriteAllText(obstruction, "existing file");
        try
        {
            Assert.Throws<IOException>(() => _installer.InstallDataPackage(current));
            Assert.Multiple(() =>
            {
                Assert.That(File.ReadAllText(Path.Combine(MaterialsDirectoryOf(name), "a.png")), Is.EqualTo("old"));
                Assert.That(File.ReadAllText(obstruction), Is.EqualTo("existing file"));
                Assert.That(Directory.GetDirectories(BeutlEnvironment.GetHomeDirectoryPath(), ".data-install-*"), Is.Empty);
            });
        }
        finally
        {
            File.Delete(obstruction);
        }
    }

    [Test]
    public void FailedSecondPayloadStagingKeepsBothPreviousPayloads()
    {
        const string name = "Beutl.Package.DataTest.StageRollback";
        string[] tags = [PackageKinds.MaterialTag, PackageKinds.TemplateTag];
        LocalPackage old = CreateDataPackage(name, tags, "1.0.0", [("materials/a.png", "old"), ("templates/title.json", "old")]);
        _installer.InstallDataPackage(old);
        LocalPackage current = CreateDataPackage(name, tags, "2.0.0", [("materials/a.png", "new"), ("templates/title.json", "new")]);
        using (new FileStream(Path.Combine(current.InstalledPath!, "templates", "title.json"), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            Assert.Throws<IOException>(() => _installer.InstallDataPackage(current));
        Assert.Multiple(() =>
        {
            Assert.That(File.ReadAllText(Path.Combine(MaterialsDirectoryOf(name), "a.png")), Is.EqualTo("old"));
            Assert.That(File.ReadAllText(Path.Combine(TemplatesDirectoryOf(name), "title.json")), Is.EqualTo("old"));
        });
    }

    [Test]
    public void MaterialInstallAndUninstall_PreserveUnownedTemplateDirectory()
    {
        const string name = "Beutl.Package.DataTest.Unowned";
        LocalPackage package = CreateDataPackage(name, PackageKinds.MaterialTag, ("materials/a.png", "package"));
        string userDirectory = TemplatesDirectoryOf(name);
        Directory.CreateDirectory(userDirectory);
        string userFile = Path.Combine(userDirectory, "mine.json");
        File.WriteAllText(userFile, "user template");
        _installer.InstallDataPackage(package);
        Assert.That(File.ReadAllText(userFile), Is.EqualTo("user template"));
        _installer.UninstallDataPackage(name);
        Assert.That(File.ReadAllText(userFile), Is.EqualTo("user template"));
    }

    [TestCase("2.0.0", false)]
    [TestCase("2.0", false)]
    [TestCase("2.0.0", true)]
    public void RemovingPublishedVersion_RestoresSurvivingVersionPayload(string ownerVersion, bool missingSurvivor)
    {
        const string name = "Beutl.Package.DataTest.Downgrade";
        var oldId = new PackageIdentity(name, NuGetVersion.Parse("1.0.0"));
        var newId = new PackageIdentity(name, NuGetVersion.Parse("2.0.0"));
        LocalPackage old = CreateDataPackage(name, [PackageKinds.MaterialTag], "1.0.0", [("materials/a.png", "old")]);
        LocalPackage current = CreateDataPackage(name, [PackageKinds.MaterialTag], "2.0.0", [("materials/a.png", "new")]);
        WriteNuspec(old, PackageKinds.MaterialTag);
        RestoreRegistrations(oldId, newId);
        _installer.InstallDataPackage(current);
        File.WriteAllText(Path.Combine(MaterialsDirectoryOf(name), ".beutl-package-owner"),
            System.Text.Json.JsonSerializer.Serialize(new { Name = name, Version = ownerVersion }));
        if (missingSurvivor) Directory.Delete(old.InstalledPath!, true);
        _installer.Uninstall(new PackageUninstallContext(newId, current.InstalledPath) { UnnecessaryPackages = [newId] }, new Progress<double>());
        if (missingSurvivor)
            Assert.That(Directory.Exists(MaterialsDirectoryOf(name)), Is.False);
        else
            Assert.That(File.ReadAllText(Path.Combine(MaterialsDirectoryOf(name), "a.png")), Is.EqualTo("old"));
    }

    [Test]
    public void RemovingPublishedVersion_ReportsFailure_WhileTheOwnerFileCannotBeRead()
    {
        const string name = "Beutl.Package.DataTest.DowngradeRetry";
        var oldId = new PackageIdentity(name, NuGetVersion.Parse("1.0.0"));
        var newId = new PackageIdentity(name, NuGetVersion.Parse("2.0.0"));
        LocalPackage old = CreateDataPackage(name, [PackageKinds.MaterialTag], "1.0.0", [("materials/a.png", "old")]);
        LocalPackage current = CreateDataPackage(name, [PackageKinds.MaterialTag], "2.0.0", [("materials/a.png", "new")]);
        WriteNuspec(old, PackageKinds.MaterialTag);
        RestoreRegistrations(oldId, newId);
        _installer.InstallDataPackage(current);
        string payload = Path.Combine(MaterialsDirectoryOf(name), "a.png");

        using (HoldOwnerFile(MaterialsDirectoryOf(name)))
            Assert.That(RemovePackage(false, newId, current.InstalledPath!, 0), Is.Not.Empty);
        Assert.Multiple(() =>
        {
            Assert.That(_repository.ExistsPackage(newId), Is.True);
            Assert.That(File.ReadAllText(payload), Is.EqualTo("new"));
        });

        Assert.That(RemovePackage(false, newId, current.InstalledPath!, 0), Is.Empty);
        Assert.That(File.ReadAllText(payload), Is.EqualTo("old"));
    }

    [TestCase(new[] { PackageKinds.MaterialTag }, PackageKind.Material)]
    [TestCase(new[] { "fonts", PackageKinds.TemplateTag }, PackageKind.Template)]
    [TestCase(new[] { "blur", "effect" }, PackageKind.Extension)]
    // LocalPackage yields [""] for a nuspec with no <tags> element.
    [TestCase(new[] { "" }, PackageKind.Extension)]
    [TestCase(null, PackageKind.Extension)]
    // "material" is an ordinary tag plenty of unrelated packages carry (e.g. Material
    // Design themes), so only the prefixed marker classifies a package.
    [TestCase(new[] { "material", "design", "theme" }, PackageKind.Extension)]
    [TestCase(new[] { PackageKinds.TemplateTag, PackageKinds.MaterialTag }, PackageKind.Both)]
    public void GetPackageKind_ReadsTheReservedTags(string[]? tags, PackageKind expected)
    {
        Assert.That(tags.GetPackageKind(), Is.EqualTo(expected));
    }

    [Test]
    public void VisibleTags_DropsOnlyTheReservedTags()
    {
        Assert.That(
            new[] { PackageKinds.MaterialTag, "fonts", "cc0" }.VisibleTags(),
            Is.EqualTo(new[] { "fonts", "cc0" }));
    }

    [Test]
    public void ToQueryValue_MatchesTheServerVocabulary()
    {
        Assert.Multiple(() =>
        {
            Assert.That(PackageKindFilter.All.ToQueryValue(), Is.EqualTo("all"));
            Assert.That(PackageKindFilter.Extension.ToQueryValue(), Is.EqualTo("extension"));
            Assert.That(PackageKindFilter.Material.ToQueryValue(), Is.EqualTo("material"));
            Assert.That(PackageKindFilter.Template.ToQueryValue(), Is.EqualTo("template"));
        });
    }

    [Test]
    public void InstallDataPackage_CopiesTemplatesIntoTheWatchedDirectory()
    {
        LocalPackage package = CreateDataPackage(
            "Beutl.Package.DataTest.Templates",
            PackageKinds.TemplateTag,
            ("templates/title.json", "{}"),
            ("templates/lower-thirds/name.json", "{}"));

        _installer.InstallDataPackage(package);

        string root = TemplatesDirectoryOf(package.Name);
        Assert.Multiple(() =>
        {
            Assert.That(File.Exists(Path.Combine(root, "title.json")), Is.True);
            Assert.That(
                File.Exists(Path.Combine(root, "lower-thirds", "name.json")), Is.True,
                "nested template files must survive the copy");
        });
    }

    [Test]
    public void InstallDataPackage_CopiesMaterialsRecursively()
    {
        LocalPackage package = CreateDataPackage(
            "Beutl.Package.DataTest.Materials",
            PackageKinds.MaterialTag,
            ("materials/logo.png", "png"),
            ("materials/audio/sting.wav", "wav"));

        _installer.InstallDataPackage(package);

        string root = MaterialsDirectoryOf(package.Name);
        Assert.Multiple(() =>
        {
            Assert.That(File.Exists(Path.Combine(root, "logo.png")), Is.True);
            Assert.That(File.Exists(Path.Combine(root, "audio", "sting.wav")), Is.True);
            Assert.That(
                Directory.Exists(TemplatesDirectoryOf(package.Name)), Is.False,
                "a material package must not create a templates directory");
        });
    }

    [Test]
    public void InstallDataPackage_CopiesBothPayloads_WhenBothKindsAreTagged()
    {
        LocalPackage package = CreateDataPackage(
            "Beutl.Package.DataTest.Both",
            [PackageKinds.MaterialTag, PackageKinds.TemplateTag],
            "1.0.0",
            [("materials/logo.png", "png"), ("templates/title.json", "{}")]);

        _installer.InstallDataPackage(package);

        Assert.Multiple(() =>
        {
            Assert.That(File.Exists(Path.Combine(MaterialsDirectoryOf(package.Name), "logo.png")), Is.True);
            Assert.That(File.Exists(Path.Combine(TemplatesDirectoryOf(package.Name), "title.json")), Is.True);
        });
    }

    [Test]
    public void InstallDataPackage_DropsFilesTheNewVersionNoLongerShips()
    {
        const string Name = "Beutl.Package.DataTest.Update";
        LocalPackage first = CreateDataPackage(
