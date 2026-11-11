using System.Text.Json.Nodes;
using Beutl.Editor;
using Beutl.Graphics;
using Beutl.Media;
using Beutl.Media.Source;
using Beutl.ProjectSystem;
using Beutl.Serialization;
using Beutl.UnitTests.TestInfrastructure;

namespace Beutl.UnitTests.Editor;

// A scene's media fingerprints are shared between machines (Git, sync folders) in a file of their own in the
// scene's folder, which the .scene file references while the scene has any. They must change only when a file's
// length or content changes, never because a file's timestamp differs, and the .scene file holds none of them.
[TestFixture]
public class MediaFingerprintPersistenceTests
{
    private const string Conflict = "<<<<<<< ours\n{}\n=======\n{}\n>>>>>>> theirs\n";

    private string _root = null!;

    [SetUp]
    public void SetUp()
    {
        _root = Path.Combine(TestContext.CurrentContext.WorkDirectory, "media-fingerprints-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
    }

    [TearDown]
    public void TearDown()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    [Test]
    public async Task ForcedPass_AfterOnlyATimestampChange_ChangesNeitherFile()
    {
        // The fingerprint file is not written at all. The scene file is written again, as every save does,
        // with the same bytes.
        (Scene scene, string media) = CreateSceneWithImage(_root);
        var service = new MissingMediaService(TestFonts.Manager, new Beutl.Media.Decoding.DecoderRegistry(new()));
        await service.UpdateFingerprintsAsync(scene, force: true);
        CoreSerializer.StoreToUri(scene, scene.Uri!);
        string path = MediaFingerprintFile.GetPath(scene.Uri!.LocalPath);
        byte[] savedScene = File.ReadAllBytes(scene.Uri.LocalPath);
        byte[] savedFingerprints = File.ReadAllBytes(path);

        File.SetLastWriteTimeUtc(media, File.GetLastWriteTimeUtc(media).AddHours(-3));
        await service.UpdateFingerprintsAsync(scene, force: true);
        var replaced = new List<string>();
        bool updated;
        string[] replacedByTheUpdate;
        using (StorageWriteTransaction.InjectFaultsForTesting((step, file) =>
               {
                   if (step == StorageWriteStep.Replace) replaced.Add(file);
               }))
        {
            // The editor's background update after an explicit save, then the next explicit save.
            updated = MediaFingerprintFile.Update(scene.Uri, scene.Id.Value, scene.MediaFingerprints, null);
            replacedByTheUpdate = [.. replaced];
            CoreSerializer.StoreToUri(scene, scene.Uri);
        }

        Assert.Multiple(() =>
        {
            Assert.That(updated, Is.False, "A changed update is what requests a version control snapshot.");
            Assert.That(replacedByTheUpdate, Is.Empty, "The update replaces no file at all.");
            Assert.That(replaced, Has.No.Member(Path.GetFullPath(path)));
            Assert.That(File.ReadAllBytes(path), Is.EqualTo(savedFingerprints));
            Assert.That(File.ReadAllBytes(scene.Uri.LocalPath), Is.EqualTo(savedScene));
        });
    }

    [Test]
    public void Saving_WritesTheFingerprintsToTheirOwnFile_SortedAndWithoutTimestamps()
    {
        var sceneUri = new Uri(Path.Combine(_root, "scene.scene"));
        var scene = new Scene(64, 64, "Scene") { Uri = sceneUri };
        // Arrive in reverse order, as a scan can produce them.
        scene.SetMediaFingerprints(new Dictionary<string, MediaFileFingerprint>
        {
            [MediaUri("model.gltf")] = new MediaFileFingerprint(4, "DD")
            {
                Dependencies = new(StringComparer.Ordinal)
                {
                    ["textures/z.png"] = new MediaFileFingerprint(6, "FF"),
                    ["model.bin"] = new MediaFileFingerprint(5, "EE"),
                },
            },
            [MediaUri("b.png")] = new MediaFileFingerprint(2, "BB"),
            [MediaUri("a.png")] = new MediaFileFingerprint(1, "AA"),
            [MediaUri("B.png")] = new MediaFileFingerprint(3, "CC"),
        });

        CoreSerializer.StoreToUri(scene, sceneUri);
        string path = MediaFingerprintFile.GetPath(sceneUri.LocalPath);
        string text = File.ReadAllText(path);
        JsonObject file = JsonNode.Parse(text)!.AsObject();
        JsonObject fingerprints = file["Fingerprints"]!.AsObject();
        Scene restored = CoreSerializer.RestoreFromUri<Scene>(sceneUri);
        MediaFileFingerprint model = restored.MediaFingerprints[MediaUri("model.gltf")];
        JsonObject sceneFile = ReadJson(sceneUri.LocalPath);

        Assert.Multiple(() =>
        {
            Assert.That(path, Is.EqualTo(Path.Combine(_root, "media-fingerprints.json")));
            Assert.That(sceneFile.ContainsKey("MediaFingerprints"), Is.False);
            Assert.That(sceneFile.Select(pair => pair.Key).TakeLast(3), Is.EqualTo(new[] { "MediaFingerprintFile", "$type", "minAppVersion" }));
            Assert.That(sceneFile["MediaFingerprintFile"]!.GetValue<string>(), Is.EqualTo("media-fingerprints.json"));
            Assert.That(file.Select(pair => pair.Key), Is.EqualTo(new[] { "Version", "Fingerprints", "$type" }));
            Assert.That(file["Version"]!.GetValue<int>(), Is.EqualTo(1));
            Assert.That(file["$type"]!.GetValue<string>(), Is.EqualTo("[Beutl.ProjectSystem]:MediaFingerprintFile"));
            Assert.That(fingerprints.Select(pair => pair.Key), Is.EqualTo(new[] { "B.png", "a.png", "b.png", "model.gltf" }));
            Assert.That(fingerprints["model.gltf"]!["Dependencies"]!.AsObject().Select(pair => pair.Key),
                Is.EqualTo(new[] { "model.bin", "textures/z.png" }));
            Assert.That(text, Does.Not.Contain("LastWriteTimeUtcTicks"));
            Assert.That(text, Does.StartWith(
                "{\n  \"Version\": 1,\n  \"Fingerprints\": {\n    \"B.png\": {\n      \"Length\": 3,\n      \"Sha256\": \"CC\"\n    },"));
            Assert.That(restored.MediaFingerprints, Has.Count.EqualTo(4));
            Assert.That(restored.MediaFingerprints[MediaUri("a.png")], Is.EqualTo(new MediaFileFingerprint(1, "AA")));
            Assert.That((model.Length, model.Sha256), Is.EqualTo((4L, "DD")));
            Assert.That(model.Dependencies!["model.bin"], Is.EqualTo(new MediaFileFingerprint(5, "EE")));
            Assert.That(model.Dependencies["textures/z.png"], Is.EqualTo(new MediaFileFingerprint(6, "FF")));
        });
    }

    [TestCase("clip%20one.mp4")]
    [TestCase("clip%23one.mp4")]
    [TestCase("clip%3Fone.mp4")]
    [TestCase("clip%25one.mp4")]
    public void CrossDriveFingerprint_RoundTripsWithLiteralPercentEscape(string name)
    {
        var fileUri = new Uri("file:///C:/project/media-fingerprints.json");
        Uri mediaUri = UriHelper.CreateFromPath($@"D:\media\{name}", windows: true);
        var fingerprint = new MediaFileFingerprint(42, "ABCDEF");
        var file = new MediaFingerprintFile(new Dictionary<string, MediaFileFingerprint>
        {
            [mediaUri.AbsoluteUri] = fingerprint,
        });

        JsonObject json = CoreSerializer.SerializeToJsonObject(file, new CoreSerializerOptions
        {
            BaseUri = fileUri,
            Mode = CoreSerializationMode.Write,
        });
        var restored = new MediaFingerprintFile();
        CoreSerializer.PopulateFromJsonObject(restored, json, new CoreSerializerOptions { BaseUri = fileUri });

        Assert.Multiple(() =>
        {
            Assert.That(json["Fingerprints"]!.AsObject().Select(pair => pair.Key), Is.EqualTo(new[] { mediaUri.AbsoluteUri }));
            Assert.That(restored.Fingerprints.Keys, Is.EqualTo(new[] { mediaUri.AbsoluteUri }));
            Assert.That(restored.Fingerprints.GetValueOrDefault(mediaUri.AbsoluteUri), Is.EqualTo(fingerprint));
        });
    }

    [Test]
    public void Saving_AbsoluteFingerprintFileReference_RoundTripsWithLiteralPercentEscape()
    {
        string directory = Directory.CreateDirectory(Path.Combine(_root, "scene%20one")).FullName;
        var scene = new Scene(64, 64, "Scene")
        {
            Uri = UriHelper.CreateFromPath(Path.Combine(directory, "scene.scene")),
        };
        string mediaUri = UriHelper.CreateFromPath(Path.Combine(directory, "clip.png")).AbsoluteUri;
        var fingerprint = new MediaFileFingerprint(42, "ABCDEF");
        scene.SetMediaFingerprints(new Dictionary<string, MediaFileFingerprint> { [mediaUri] = fingerprint });

        JsonObject json = CoreSerializer.SerializeToJsonObject(scene, new CoreSerializerOptions
        {
            Mode = CoreSerializationMode.Write | CoreSerializationMode.SaveReferencedObjects,
        });
        JsonNode? reference = json[MediaFingerprintFile.SceneProperty];
        MediaFingerprintFile? restored = MediaFingerprintFile.Load(reference, baseUri: null);

        Assert.Multiple(() =>
        {
            Assert.That(reference!.GetValue<string>(),
                Is.EqualTo(UriHelper.CreateFromPath(MediaFingerprintFile.GetPath(scene.Uri.LocalPath)).AbsoluteUri));
            Assert.That(restored?.Fingerprints.GetValueOrDefault(mediaUri), Is.EqualTo(fingerprint));
        });
    }

    [Test]
    public void ASceneWithoutFingerprints_HasNoFingerprintFileAndNoReference()
    {
        (Scene scene, _) = CreateSceneWithImage(_root);

        CoreSerializer.StoreToUri(scene, scene.Uri!);
        JsonObject embedded = CoreSerializer.SerializeToJsonObject(scene, new CoreSerializerOptions
        {
            BaseUri = scene.Uri,
            Mode = CoreSerializationMode.Write | CoreSerializationMode.EmbedReferencedObjects,
        });
        Scene restored = CoreSerializer.RestoreFromUri<Scene>(scene.Uri!);

        Assert.Multiple(() =>
        {
            Assert.That(scene.MediaFingerprintFile, Is.Null);
            Assert.That(ReadJson(scene.Uri!.LocalPath).ContainsKey("MediaFingerprintFile"), Is.False);
            Assert.That(File.Exists(MediaFingerprintFile.GetPath(scene.Uri.LocalPath)), Is.False);
            Assert.That(embedded.ContainsKey("MediaFingerprintFile"), Is.False);
            Assert.That(restored.MediaFingerprintFile, Is.Null);
            Assert.That(restored.MediaFingerprints, Is.Empty);
        });
    }

    [Test]
    public async Task BackgroundUpdate_WritesNothingWithoutAReference_AndTheNextSaveWritesTheReferenceAndTheFile()
    {
        // An explicit save writes the scene before its media are hashed, so the scene file references no
        // fingerprint file. The scan after it keeps the fingerprints in the scene, and the next save writes them.
        (Scene scene, string media) = CreateSceneWithImage(_root);
        CoreSerializer.StoreToUri(scene, scene.Uri!);
        string path = MediaFingerprintFile.GetPath(scene.Uri!.LocalPath);
        byte[] savedScene = File.ReadAllBytes(scene.Uri.LocalPath);
        await new MissingMediaService(TestFonts.Manager, new Beutl.Media.Decoding.DecoderRegistry(new())).UpdateFingerprintsAsync(scene, force: true);
        bool keptInTheScene = scene.MediaFingerprintFile is not null;

        bool updated = MediaFingerprintFile.Update(scene.Uri, scene.Id.Value, scene.MediaFingerprints, null);
        bool writtenByUpdate = File.Exists(path);
        byte[] sceneAfterUpdate = File.ReadAllBytes(scene.Uri.LocalPath);
        CoreSerializer.StoreToUri(scene, scene.Uri);
        Scene reopened = CoreSerializer.RestoreFromUri<Scene>(scene.Uri);

        Assert.Multiple(() =>
        {
            Assert.That(keptInTheScene, Is.True);
            Assert.That(updated, Is.False);
            Assert.That(writtenByUpdate, Is.False);
            Assert.That(sceneAfterUpdate, Is.EqualTo(savedScene));
            Assert.That(ReadJson(scene.Uri.LocalPath)["MediaFingerprintFile"]!.GetValue<string>(), Is.EqualTo("media-fingerprints.json"));
            Assert.That(ReadFingerprints(path).Select(pair => pair.Key), Is.EqualTo(new[] { "image.png" }));
            Assert.That(reopened.MediaFingerprints.Keys, Is.EqualTo(new[] { new Uri(media).AbsoluteUri }));
        });
    }

    [Test]
    public async Task BackgroundUpdate_RewritesOnlyTheFileTheSceneFileReferences_AndTheNextSaveKeepsBothFiles()
    {
        (Scene scene, string media) = CreateSceneWithImage(_root);
        var service = new MissingMediaService(TestFonts.Manager, new Beutl.Media.Decoding.DecoderRegistry(new()));
        await service.UpdateFingerprintsAsync(scene, force: true);
        CoreSerializer.StoreToUri(scene, scene.Uri!);
        string path = MediaFingerprintFile.GetPath(scene.Uri!.LocalPath);
        byte[] savedScene = File.ReadAllBytes(scene.Uri.LocalPath);
        string savedHash = ReadFingerprints(path)["image.png"]!["Sha256"]!.GetValue<string>();
        // The media file changes on disk, and a scan hashes it again.
        byte[] content = File.ReadAllBytes(media);
        content[^1] ^= 0xff;
        File.WriteAllBytes(media, content);
        await service.UpdateFingerprintsAsync(scene, force: true);

        bool updated = MediaFingerprintFile.Update(scene.Uri, scene.Id.Value, scene.MediaFingerprints, null);
        byte[] afterUpdate = File.ReadAllBytes(path);
        byte[] sceneAfterUpdate = File.ReadAllBytes(scene.Uri.LocalPath);
        CoreSerializer.StoreToUri(scene, scene.Uri);

        Assert.Multiple(() =>
        {
            Assert.That(updated, Is.True);
            Assert.That(ReadFingerprints(path)["image.png"]!["Sha256"]!.GetValue<string>(), Is.Not.EqualTo(savedHash));
            Assert.That(sceneAfterUpdate, Is.EqualTo(savedScene), "The update writes only the fingerprint file.");
            Assert.That(File.ReadAllBytes(path), Is.EqualTo(afterUpdate));
            Assert.That(File.ReadAllBytes(scene.Uri.LocalPath), Is.EqualTo(savedScene));
        });
    }

    [Test]
    public async Task RemovingTheLastFingerprint_DropsTheReferenceAndDeletesTheFileOnTheNextSave()
    {
        (Scene scene, _) = CreateSceneWithImage(_root);
        var service = new MissingMediaService(TestFonts.Manager, new Beutl.Media.Decoding.DecoderRegistry(new()));
        await service.UpdateFingerprintsAsync(scene, force: true);
        CoreSerializer.StoreToUri(scene, scene.Uri!);
        string path = MediaFingerprintFile.GetPath(scene.Uri!.LocalPath);
        bool savedWithFile = File.Exists(path) && ReadJson(scene.Uri.LocalPath).ContainsKey("MediaFingerprintFile");

        // The clip goes, and the next scan drops the fingerprint of its media.
        scene.Children.Clear();
        await service.UpdateFingerprintsAsync(scene, force: true);
        bool keptAfterTheScan = scene.MediaFingerprintFile is not null;
        CoreSerializer.StoreToUri(scene, scene.Uri);

        Assert.Multiple(() =>
        {
            Assert.That(savedWithFile, Is.True);
            Assert.That(keptAfterTheScan, Is.False, "The last fingerprint takes the scene's fingerprint file object with it.");
            Assert.That(ReadJson(scene.Uri.LocalPath).ContainsKey("MediaFingerprintFile"), Is.False);
            Assert.That(File.Exists(path), Is.False, "No orphan stays in the scene's folder.");
        });
    }

    [Test]
    public async Task RepairTool_MatchesRenamedMediaByContent_FromTheFingerprintFile_AfterTheSceneFolderMoves()
    {
        string original = Path.Combine(_root, "original");
        (Scene scene, string media) = CreateSceneWithImage(original);
        await new MissingMediaService(TestFonts.Manager, new Beutl.Media.Decoding.DecoderRegistry(new())).UpdateFingerprintsAsync(scene, force: true);
        CoreSerializer.StoreToUri(scene, scene.Uri!);
        // As on another machine: the folder is copied elsewhere, and there the media file is renamed next to a
        // file of the same size and other content.
        string moved = Path.Combine(_root, "moved");
        CopyDirectory(original, moved);
        string sceneFile = Path.Combine(moved, Path.GetFileName(scene.Uri!.LocalPath));
        string renamed = Path.Combine(moved, "renamed.png");
        File.Move(Path.Combine(moved, Path.GetFileName(media)), renamed);
        byte[] decoy = File.ReadAllBytes(renamed);
        decoy[^1] ^= 0xff;
        File.WriteAllBytes(Path.Combine(moved, "decoy.png"), decoy);

        var service = new MissingMediaService(TestFonts.Manager, new Beutl.Media.Decoding.DecoderRegistry(new()));
        Scene copy = CoreSerializer.RestoreFromUri<Scene>(new Uri(sceneFile));
        MissingMedia missing = (await service.FindMissingAsync(copy)).Single();
        IReadOnlyDictionary<MissingMedia, IReadOnlyList<string>> matches = await service.FindMatchesAsync([missing], moved);

        Assert.Multiple(() =>
        {
            Assert.That(ReadJson(sceneFile).ContainsKey("MediaFingerprints"), Is.False,
                "The fingerprints can only come from the file next to the scene.");
            Assert.That(missing.Fingerprint, Is.Not.Null);
            Assert.That(matches.TryGetValue(missing, out IReadOnlyList<string>? paths) ? paths : null, Is.EqualTo(new[] { renamed }));
        });
    }

    [TestCase("conflict markers")]
    [TestCase("no version")]
    [TestCase("version as text")]
    public async Task AnUnreadableFingerprintFile_DoesNotStopTheSceneFromLoading_AndTheNextSaveReplacesIt(string content)
    {
        (Scene scene, string media) = CreateSceneWithImage(_root);
        var service = new MissingMediaService(TestFonts.Manager, new Beutl.Media.Decoding.DecoderRegistry(new()));
