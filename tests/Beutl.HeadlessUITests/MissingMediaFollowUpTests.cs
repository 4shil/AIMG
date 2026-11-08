using Avalonia.Headless.NUnit;
using Beutl.Audio;
using Beutl.Editor;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Components.MissingMediaTab.ViewModels;
using Beutl.Editor.VersionControl;
using Beutl.Engine;
using Beutl.Extensibility;
using Beutl.Graphics;
using Beutl.Graphics3D.Models;
using Beutl.IO;
using Beutl.Language;
using Beutl.Media;
using Beutl.Media.Decoding;
using Beutl.Media.Source;
using Beutl.ProjectSystem;
using Beutl.Serialization;
using Beutl.Services;
using Beutl.Testing.Headless;
using Beutl.ViewModels.Dock;

namespace Beutl.HeadlessUITests;

public partial class MissingMediaTests
{
    [AvaloniaTest]
    public async Task Ordinary_edits_do_not_schedule_media_reads_but_reference_edits_do()
    {
        await TestReset.ResetShellAsync();
        var editor = await CreateEditorAsync();
        string directory = NewDirectory(); string path = Path.Combine(directory, "image.png");
        File.WriteAllBytes(path, s_png);
        var element = AddImage(editor.Scene, path);
        editor.HistoryManager.Commit();
        await editor.WaitForMediaFingerprintsAsync(); await editor.WaitForMissingMediaAsync();
        int captures = 0;
        editor.CaptureMediaFingerprints = (_, _) => { captures++; return Task.CompletedTask; };
        try
        {
            element.Name.Value = "Renamed clip"; element.Start.Value = MediaTime.FromSeconds(2);
            editor.HistoryManager.Commit();
            await editor.WaitForMediaFingerprintsAsync(); await editor.WaitForMissingMediaAsync();
            Assert.That(captures, Is.Zero);
            ((SourceImage)element.Objects.Single()).Source.Value = ImageSource.Open(Path.Combine(directory, "missing.png"));
            editor.HistoryManager.Commit();
            await editor.WaitForMediaFingerprintsAsync();
            Assert.That(captures, Is.EqualTo(1));
        }
        finally { await TestReset.ResetShellAsync(); }
    }

    [AvaloniaTest]
    public async Task Ordinary_hash_scans_reuse_completed_hashes_and_forced_checks_reread_bytes()
    {
        string path = Path.Combine(NewDirectory(), "image.png"); File.WriteAllBytes(path, s_png);
        var scene = new Scene(); AddImage(scene, path);
        var service = new MissingMediaService(TestShell.FontManager, TestShell.Decoders); await service.UpdateFingerprintsAsync(scene);
        string previous = scene.MediaFingerprints[new Uri(path).AbsoluteUri].Sha256;
        DateTime time = File.GetLastWriteTimeUtc(path);
        byte[] changed = s_png.ToArray(); changed[^1] ^= 1;
        File.WriteAllBytes(path, changed); File.SetLastWriteTimeUtc(path, time);
        using (var locked = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            await service.UpdateFingerprintsAsync(scene, force: false);
            Assert.That(scene.MediaFingerprints[new Uri(path).AbsoluteUri].Sha256, Is.EqualTo(previous));
        }
        await service.UpdateFingerprintsAsync(scene, force: true);
        Assert.That(scene.MediaFingerprints[new Uri(path).AbsoluteUri].Sha256, Is.Not.EqualTo(previous));
    }

    [AvaloniaTest]
    public async Task Ordinary_missing_checks_reuse_validations_but_refresh_rechecks_readability()
    {
        string directory = NewDirectory(); string path = Path.Combine(directory, "image.png");
        File.WriteAllBytes(path, s_png);
        var scene = new Scene(); AddImage(scene, path);
        var service = new MissingMediaService(TestShell.FontManager, TestShell.Decoders);
        Assert.That(await service.FindMissingAsync(scene, revalidateExisting: false), Is.Empty);
        // Native decoders need not honor .NET sharing flags on Unix. Changed
        // bytes exercise the cached check and explicit refresh on every platform.
        File.WriteAllText(path, "This is no longer a readable image.");
        AddImage(scene, Path.Combine(directory, "missing.png"));
        Assert.That((await service.FindMissingAsync(scene, revalidateExisting: false)).Select(item => item.Name),
            Is.EqualTo(new[] { "missing.png" }));
        Assert.That((await service.FindMissingAsync(scene)).Select(item => item.Name),
            Is.EquivalentTo(new[] { "image.png", "missing.png" }));
    }

    private static Element AddVideo(Scene scene, string path, MediaTime start = default)
    {
        var element = new Element { Start = { Value = start }, Length = { Value = MediaTime.FromSeconds(3) } };
        if (scene.Uri != null) element.Uri = new Uri(Path.Combine(Path.GetDirectoryName(scene.Uri.LocalPath)!, $"{element.Id.Value}.belm"));
        element.Objects.Add(new SourceVideo { Source = { Value = VideoSource.Open(path) } });
        scene.Children.Add(element);
        return element;
    }

    [AvaloniaTest]
    public async Task A_check_decodes_a_file_again_only_after_it_changes()
    {
        var decoder = new RestoredMediaDecoder();
        TestShell.Decoders.Register(decoder);
        try
        {
            string path = Path.Combine(NewDirectory(), "clip.relink-video");
            File.WriteAllText(path, "video");
            var scene = new Scene(); AddVideo(scene, path);
            var service = new MissingMediaService(TestShell.FontManager, TestShell.Decoders);
            Assert.That(await service.FindMissingAsync(scene), Is.Empty);
            Assert.That(await service.FindMissingAsync(scene), Is.Empty);
            Assert.That(decoder.OpenCount, Is.EqualTo(1));
            File.WriteAllText(path, "changed video");
            Assert.That(await service.FindMissingAsync(scene), Is.Empty);
            Assert.That(decoder.OpenCount, Is.EqualTo(2));
            File.Delete(path);
            Assert.That((await service.FindMissingAsync(scene)).Single().Name, Is.EqualTo("clip.relink-video"));
        }
        finally { TestShell.Decoders.Unregister(decoder); }
    }

    [AvaloniaTest]
    public async Task A_check_reports_a_file_that_became_unreadable_with_the_same_size_and_time()
    {
        string path = Path.Combine(NewDirectory(), "image.png"); File.WriteAllBytes(path, s_png);
        var scene = new Scene(); AddImage(scene, path);
        var service = new MissingMediaService(TestShell.FontManager, TestShell.Decoders);
        Assert.That(await service.FindMissingAsync(scene), Is.Empty);
        if (OperatingSystem.IsWindows())
        {
            using var locked = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None);
            Assert.That((await service.FindMissingAsync(scene)).Single().Name, Is.EqualTo("image.png"));
        }
        else
        {
            UnixFileMode mode = File.GetUnixFileMode(path);
            File.SetUnixFileMode(path, UnixFileMode.None);
            try
            {
                try
                {
                    File.OpenRead(path).Dispose();
                    Assert.Ignore("This account can read files without permission bits.");
                }
                catch (UnauthorizedAccessException) { }
                Assert.That((await service.FindMissingAsync(scene)).Single().Name, Is.EqualTo("image.png"));
            }
            finally { File.SetUnixFileMode(path, mode); }
        }
    }

    [AvaloniaTest]
    public async Task A_repair_decodes_only_its_replacement_and_only_once()
    {
        await TestReset.ResetShellAsync();
        var decoder = new RestoredMediaDecoder();
        TestShell.Decoders.Register(decoder);
        try
        {
            var editor = await CreateEditorAsync();
            string directory = NewDirectory();
            string present = Path.Combine(directory, "present.relink-video"); File.WriteAllText(present, "present");
            string replacement = Path.Combine(directory, "replacement.relink-video"); File.WriteAllText(replacement, "replacement");
            using (editor.HistoryManager.SuppressRecording())
            {
                // Away from the playhead, so that rendering the preview opens neither.
                MediaTime start = MediaTime.FromSeconds(100);
                AddVideo(editor.Scene, present, start);
                AddVideo(editor.Scene, Path.Combine(directory, "missing.relink-video"), start);
            }
            await editor.OpenMissingMediaAsync();
            var tool = editor.FindToolTab<MissingMediaViewModel>()!;
            int opened = decoder.OpenCount;
            await tool.SetReplacementAsync(tool.Rows.Single(), replacement);
            await tool.WaitForCandidatesAsync();
            Assert.That(await tool.ApplyAsync(), Is.True, tool.Error.Value);
            Assert.That(tool.Rows, Is.Empty);
            Assert.That(decoder.OpenCount - opened, Is.EqualTo(1));
        }
        finally
        {
            await TestReset.ResetShellAsync();
            TestShell.Decoders.Unregister(decoder);
        }
    }

    [AvaloniaTest]
    [TestCase(false)]
    [TestCase(true)]
    public async Task Choosing_a_file_for_one_kind_also_replaces_the_other_kinds_of_the_same_file(bool fileLacksTheOtherKind)
    {
        await TestReset.ResetShellAsync();
        var decoder = new RestoredMediaDecoder { VideoOnly = fileLacksTheOtherKind };
        TestShell.Decoders.Register(decoder);
        try
        {
            var editor = await CreateEditorAsync();
            string directory = NewDirectory();
            string missing = Path.Combine(directory, "missing.relink-video");
            string replacement = Path.Combine(directory, "replacement.relink-video"); File.WriteAllText(replacement, "replacement");
            using (editor.HistoryManager.SuppressRecording())
            {
                AddVideo(editor.Scene, missing, MediaTime.FromSeconds(100)).Objects
                    .Add(new SourceSound { Source = { Value = SoundSource.Open(missing) } });
            }
            using var vm = new MissingMediaViewModel(editor);
            var searched = new List<MissingMediaKind>();
            vm.FindCandidateMatches = (items, _, _) =>
            {
                searched.AddRange(items.Select(item => item.Kind));
                return Task.FromResult<IReadOnlyDictionary<MissingMedia, IReadOnlyList<string>>>(
                    new Dictionary<MissingMedia, IReadOnlyList<string>>());
            };
            MissingMediaRowViewModel video = vm.Rows.Single(row => row.Media.Kind == MissingMediaKind.Video);
            MissingMediaRowViewModel sound = vm.Rows.Single(row => row.Media.Kind == MissingMediaKind.Sound);
            string candidate = Path.Combine(directory, "candidate.relink-video");
            sound.CandidatePath.Value = candidate;

            await vm.SetReplacementAsync(video, replacement);
            await vm.WaitForCandidatesAsync();

            Assert.Multiple(() =>
            {
                Assert.That(video.ReplacementPath.Value, Is.EqualTo(replacement));
                Assert.That(sound.ReplacementPath.Value, Is.EqualTo(fileLacksTheOtherKind ? null : replacement));
                Assert.That(sound.CandidatePath.Value, Is.EqualTo(fileLacksTheOtherKind ? candidate : null));
                // Only a row still without a file is left for the search, which reads whole files.
                Assert.That(searched, fileLacksTheOtherKind ? Is.EqualTo(new[] { MissingMediaKind.Sound }) : Is.Empty);
                Assert.That(sound.Status.Value, Is.EqualTo(fileLacksTheOtherKind ? MissingMediaStrings.Missing : MissingMediaStrings.Ready));
                Assert.That(vm.Error.Value, Is.Null);
            });
        }
        finally
        {
            await TestReset.ResetShellAsync();
            TestShell.Decoders.Unregister(decoder);
        }
    }

    [AvaloniaTest]
    public async Task A_repair_leaves_the_editor_and_its_tab_free_during_the_snapshot()
    {
        await TestReset.ResetShellAsync();
        try
        {
            var editor = await CreateEditorAsync();
            string directory = NewDirectory();
            string replacement = Path.Combine(directory, "replacement.png"); File.WriteAllBytes(replacement, s_png);
            using (editor.HistoryManager.SuppressRecording()) AddImage(editor.Scene, Path.Combine(directory, "missing.png"));
            var snapshot = new TaskCompletionSource();
            CancellationToken snapshotToken = default;
            var session = new Moq.Mock<IProjectVersionControlSession>();
            session.Setup(value => value.NotifySavedAsync(Moq.It.IsAny<IProjectFileWriteLease?>(), Moq.It.IsAny<CancellationToken>()))
                .Callback((IProjectFileWriteLease? _, CancellationToken token) => snapshotToken = token)
                .Returns(snapshot.Task);
            var context = TestShell.CreateEditorContextMock();
            context.Setup(x => x.GetService(typeof(Beutl.Configuration.GlobalConfiguration))).Returns(TestShell.Configuration);
            context.Setup(x => x.GetService(typeof(Beutl.Media.FontManager))).Returns(TestShell.FontManager);
            context.Setup(x => x.GetService(typeof(Beutl.Media.Decoding.DecoderRegistry))).Returns(TestShell.Decoders);
            context.Setup(x => x.GetService(typeof(Beutl.Services.INotificationService))).Returns(TestShell.Notifications);
            context.Setup(value => value.GetService(Moq.It.IsAny<Type>())).Returns((Type type)
                => type == typeof(IProjectVersionControlCoordinator) ? session.Object : editor.GetService(type));
            using var vm = new MissingMediaViewModel(context.Object);
            Assert.That(editor.OpenToolTab(vm), Is.True);
            await vm.SetReplacementAsync(vm.Rows.Single(), replacement);
            await vm.WaitForCandidatesAsync();

            Task<bool> apply = vm.ApplyAsync();
            bool enabled, busy, rowsLeft, completed, closable, canceledByClosing;
            try
            {
                await HeadlessTestHelpers.WaitUntilAsync(() => session.Invocations.Count > 0);
                (enabled, busy, rowsLeft, completed) = (editor.IsEnabled.Value, vm.IsBusy.Value, vm.Rows.Count > 0, apply.IsCompleted);
                closable = editor.DockHost.Factory.EnumerateTools().Single(item => item.ToolContext == vm).CanClose;
                editor.CloseToolTab(vm);
                canceledByClosing = snapshotToken.IsCancellationRequested;
            }
            finally { snapshot.SetResult(); }

            Assert.That(await apply, Is.True);
            Assert.Multiple(() =>
            {
                Assert.That(enabled, Is.True);
