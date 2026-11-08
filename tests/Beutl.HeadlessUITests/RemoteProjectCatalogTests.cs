using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using Avalonia.Headless.NUnit;
using Beutl.Agents;
using Beutl.RemoteControl;
using Beutl.Services;
using Beutl.Testing.Headless;
using SkiaSharp;

namespace Beutl.HeadlessUITests;

// The project list a phone opens on (#5525).
[TestFixture]
[NonParallelizable] // the end-to-end test uses the shared test app configuration
public sealed class RemoteProjectCatalogTests
{
    private static readonly TimeSpan s_timeout = TimeSpan.FromSeconds(10);
    private string _directory = null!;

    [SetUp]
    public void SetUp() => _directory = Path.Combine(Path.GetTempPath(), "beutl-remote-projects", Guid.NewGuid().ToString("N"));

    [TearDown]
    public void TearDown()
    {
        if (Directory.Exists(_directory)) Directory.Delete(_directory, recursive: true);
    }

    [Test]
    public async Task Projects_are_listed_from_their_files_without_loading_them()
    {
        var sources = new FakeSources();
        Guid id = Guid.NewGuid();
        string opening = WriteProject("Opening", id, selected: "Opening/Ending.scene");
        string plain = WriteProject("Plain", Guid.NewGuid());
        string missing = Path.Combine(_directory, "Gone", "Gone.bep");
        WriteThumbnail(sources.GetThumbnailPath(opening), 480, 270);
        sources.Recent.AddRange([opening, plain, missing, opening]);
        sources.Open.Add(plain);
        sources.Threads[opening] =
        [
            Thread(unread: true),
            Thread(unread: false),
            Thread(unread: true) with { IsArchived = true },
        ];
        sources.Active.Add(new AgentThreadActivity(opening, Guid.NewGuid(), Guid.NewGuid(), IsWaitingForUser: false));
        sources.Active.Add(new AgentThreadActivity(opening, Guid.NewGuid(), Guid.NewGuid(), IsWaitingForUser: true));
        using var catalog = new RemoteProjectCatalog(sources);

        var list = (await catalog.ListAsync(CancellationToken.None)).Projects;

        Assert.That(list.Select(project => project.Name), Is.EqualTo(new[] { "Opening", "Plain", "Gone" }), "duplicates are listed once");
        RemoteProject first = list[0];
        Assert.Multiple(() =>
        {
            Assert.That(first.Id, Is.EqualTo(id.ToString("D")));
            Assert.That(first.Path, Is.EqualTo(opening));
            Assert.That(first.IsMissing, Is.False);
            Assert.That(first.Scene, Is.EqualTo(new RemoteSceneSummary(3840, 2160, "24000/1001", 12)), "the selected scene");
            Assert.That(first.ThreadCount, Is.EqualTo(2), "archived threads are left out");
            Assert.That(first.UnreadThreadCount, Is.EqualTo(1));
            Assert.That(first.AgentState, Is.EqualTo(RemoteAgentState.NeedsApproval));
            Assert.That(first.IsOpen, Is.False);
            Assert.That(first.ThumbnailVersion, Is.Not.Null);
            Assert.That(first.LastEditedAt, Is.EqualTo(new DateTimeOffset(File.GetLastWriteTimeUtc(sources.GetThumbnailPath(opening)), TimeSpan.Zero)));
        });
        Assert.Multiple(() =>
        {
            Assert.That(list[1].Scene, Is.EqualTo(new RemoteSceneSummary(1920, 1080, "30/1", 5)), "the first scene when none is saved");
            Assert.That(list[1].IsOpen, Is.True);
            Assert.That(list[1].AgentState, Is.EqualTo(RemoteAgentState.Idle));
            Assert.That(list[1].ThumbnailVersion, Is.Null);
            Assert.That(list[2].IsMissing, Is.True);
            Assert.That(list[2].Scene, Is.Null);
            Assert.That(list[2].LastEditedAt, Is.Null);
            Assert.That(list[2].Id, Is.Not.Empty);
        });
    }

    [Test]
    public async Task A_thumbnail_is_resized_under_the_message_cap_and_not_sent_again()
    {
        var sources = new FakeSources();
        Guid id = Guid.NewGuid();
        string project = WriteProject("Opening", id);
        WriteThumbnail(sources.GetThumbnailPath(project), 1024, 576);
        sources.Recent.Add(project);
        using var catalog = new RemoteProjectCatalog(sources);
        string version = (await catalog.ListAsync(CancellationToken.None)).Projects[0].ThumbnailVersion!;

        RemoteThumbnail thumbnail = await catalog.GetThumbnailAsync(new RemoteThumbnailParams(id.ToString("D"), 160), CancellationToken.None);
        byte[] jpeg = Convert.FromBase64String(thumbnail.Jpeg!);
        using SKBitmap decoded = SKBitmap.Decode(jpeg);
        Assert.Multiple(() =>
        {
            Assert.That(thumbnail.Version, Is.EqualTo(version));
            Assert.That((thumbnail.Width, thumbnail.Height), Is.EqualTo((160, 90)));
            Assert.That((decoded.Width, decoded.Height), Is.EqualTo((160, 90)));
            Assert.That(jpeg[..2], Is.EqualTo(new byte[] { 0xFF, 0xD8 }), "a JPEG");
        });

        RemoteThumbnail full = await catalog.GetThumbnailAsync(new RemoteThumbnailParams(id.ToString("D"), 4096), CancellationToken.None);
        Assert.That((full.Width, full.Height), Is.EqualTo((1024, 576)), "never larger than the file");
        Assert.That(full.Jpeg!.Length, Is.LessThanOrEqualTo(RemoteProjectCatalog.MaxThumbnailBase64Bytes));

        RemoteThumbnail cached = await catalog.GetThumbnailAsync(new RemoteThumbnailParams(id.ToString("D"), 160, version), CancellationToken.None);
        Assert.That(cached, Is.EqualTo(new RemoteThumbnail(version, 0, 0)), "the phone has this version");

        var unknown = await Assert.ThrowsAsync<RemoteRpcException>(() =>
            catalog.GetThumbnailAsync(new RemoteThumbnailParams(Guid.NewGuid().ToString("D"), 160), CancellationToken.None));
        Assert.That(unknown!.Code, Is.EqualTo(RemoteErrorCodes.ProjectNotFound));
    }

    [Test]
    public async Task A_file_lookup_reads_only_the_projects_own_IDs()
    {
        var sources = new FakeSources();
        Guid id = Guid.NewGuid();
        string project = WriteProject("Opening", id);
        sources.Recent.Add(project);
        using var catalog = new RemoteProjectCatalog(sources);

        string file = await catalog.GetFileAsync(id.ToString("D"), CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(file, Is.EqualTo(project));
            Assert.That(sources.StateReads, Is.Zero, "no open projects or agent activity");
            Assert.That(sources.ThreadListReads, Is.Zero, "no thread index");
            Assert.That(sources.ThumbnailReads, Is.Zero, "no thumbnail stat");
        });

        var unknown = await Assert.ThrowsAsync<RemoteRpcException>(() =>
            catalog.GetFileAsync(Guid.NewGuid().ToString("D"), CancellationToken.None));
        Assert.That(unknown!.Code, Is.EqualTo(RemoteErrorCodes.ProjectNotFound));
    }

    [Test]
    public async Task A_lookup_does_not_depend_on_the_projects_scenes()
    {
        var sources = new FakeSources();
        Guid id = Guid.NewGuid();
        string project = WriteProject("Opening", id);
        sources.Recent.Add(project);
        string scenes = Path.Combine(_directory, "Opening", "Opening");
        File.Delete(Path.Combine(scenes, "Main.scene"));
        File.Delete(Path.Combine(scenes, "Ending.scene"));
        using var catalog = new RemoteProjectCatalog(sources);

        Assert.That(await catalog.GetFileAsync(id.ToString("D"), CancellationToken.None), Is.EqualTo(project),
            "an ID lookup does not read a scene to answer");
    }

    [Test]
    public async Task A_cancelled_lookup_stops_before_the_recent_list_is_read()
    {
        var sources = new FakeSources();
        string project = WriteProject("Opening", Guid.NewGuid());
        sources.Recent.Add(project);
        using var catalog = new RemoteProjectCatalog(sources);
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.CatchAsync<OperationCanceledException>(() =>
            catalog.GetFileAsync(Guid.NewGuid().ToString("D"), cts.Token));
        Assert.That(sources.RecentReads, Is.Zero, "no UI-thread read is queued for a cancelled lookup");
    }

    [Test]
    public async Task Changes_after_a_list_are_sent_once_per_burst()
    {
        var sources = new FakeSources();
        string opening = WriteProject("Opening", Guid.NewGuid());
        string plain = WriteProject("Plain", Guid.NewGuid());
        sources.Recent.AddRange([opening, plain]);
        using var catalog = new RemoteProjectCatalog(sources, TimeSpan.FromMilliseconds(20));
        var changes = new ConcurrentQueue<RemoteProjectsChanged>();
        catalog.Changed += changes.Enqueue;

        sources.Raise(null);
        await Task.Delay(100);
        Assert.That(changes, Is.Empty, "nothing is sent before a phone has the list");

        var list = (await catalog.ListAsync(CancellationToken.None)).Projects;
        sources.Active.Add(new AgentThreadActivity(opening, Guid.NewGuid(), Guid.NewGuid(), IsWaitingForUser: false));
        sources.Raise(opening);
        sources.Raise(opening);
        sources.Raise(null);
        await HeadlessTestHelpers.WaitUntilAsync(() => !changes.IsEmpty, pump: false);
        await Task.Delay(100);
        Assert.That(changes, Has.Count.EqualTo(1), "a burst sends one message");
        changes.TryDequeue(out var started);
        Assert.Multiple(() =>
        {
            Assert.That(started!.Changed.Select(project => (project.Name, project.AgentState)),
                Is.EqualTo(new[] { ("Opening", RemoteAgentState.Working) }));
            Assert.That(started.Removed, Is.Empty);
            Assert.That(started.Order, Is.EqualTo(list.Select(project => project.Id)));
        });

        sources.Threads[plain] = [Thread(unread: true)];
        sources.Raise(plain);
        await HeadlessTestHelpers.WaitUntilAsync(() => !changes.IsEmpty, pump: false);
        changes.TryDequeue(out var thread);
        Assert.That(thread!.Changed.Select(project => (project.Name, project.ThreadCount, project.UnreadThreadCount)),
            Is.EqualTo(new[] { ("Plain", 1, 1) }), "a new thread renews only that project's counts");

        sources.Recent.Reverse();
        sources.Raise(null);
        await HeadlessTestHelpers.WaitUntilAsync(() => !changes.IsEmpty, pump: false);
        changes.TryDequeue(out var reordered);
        Assert.That(reordered!.Changed, Is.Empty);
        Assert.That(reordered.Order, Is.EqualTo(list.Select(project => project.Id).Reverse()));

        sources.Recent.Remove(opening);
        sources.Open.Add(plain);
        sources.Raise(null);
        await HeadlessTestHelpers.WaitUntilAsync(() => !changes.IsEmpty, pump: false);
        changes.TryDequeue(out var removed);
        Assert.Multiple(() =>
        {
            Assert.That(removed!.Removed, Is.EqualTo(new[] { list[0].Id }));
            Assert.That(removed.Changed.Select(project => (project.Name, project.IsOpen)), Is.EqualTo(new[] { ("Plain", true) }));
        });
    }

    [Test]
    public async Task Copies_file_references_and_older_projects_are_listed_as_the_editor_reads_them()
    {
        var sources = new FakeSources();
        Guid id = Guid.NewGuid();
        string original = WriteProject("Original", id);
        string copy = WriteProject("Copy", id);
        // A scene referenced by a file URI, in a project that keeps its rate as an older version did.
        string legacy = Path.Combine(_directory, "Legacy", "Legacy.bep");
        string scene = Path.Combine(_directory, "Legacy", "Scenes", "Main.scene");
        Directory.CreateDirectory(Path.GetDirectoryName(scene)!);
        File.WriteAllText(scene, new JsonObject { ["Width"] = 1280, ["Height"] = 720, ["Duration"] = "00:00:02" }.ToJsonString());
        File.WriteAllText(legacy, new JsonObject
        {
            ["Id"] = Guid.NewGuid().ToString(),
            ["items"] = new JsonArray(new Uri(scene).AbsoluteUri),
            ["variables"] = new JsonObject { ["framerate"] = "24" },
        }.ToJsonString());
        WriteThumbnail(sources.GetThumbnailPath(copy), 320, 180);
        sources.Recent.AddRange([original, copy, legacy]);
        using var catalog = new RemoteProjectCatalog(sources, TimeSpan.FromMilliseconds(20));
        var changes = new ConcurrentQueue<RemoteProjectsChanged>();
        catalog.Changed += changes.Enqueue;

        var list = (await catalog.ListAsync(CancellationToken.None)).Projects;
        Assert.Multiple(() =>
        {
            Assert.That(list.Select(project => project.Id).Distinct().Count(), Is.EqualTo(3), "a copy gets an ID of its own");
            Assert.That(list[0].Id, Is.EqualTo(id.ToString("D")));
            Assert.That(list[2].Scene, Is.EqualTo(new RemoteSceneSummary(1280, 720, "24/1", 2)));
        });
        RemoteThumbnail thumbnail = await catalog.GetThumbnailAsync(new RemoteThumbnailParams(list[1].Id, 160), CancellationToken.None);
        Assert.That(thumbnail.Width, Is.EqualTo(160), "the copy's own thumbnail");

        // A second phone listing while a change waits does not hide it from the first.
        sources.Open.Add(copy);
        sources.Raise(null);
        await catalog.ListAsync(CancellationToken.None);
        await HeadlessTestHelpers.WaitUntilAsync(() => !changes.IsEmpty, pump: false);
        Assert.That(changes.Single().Changed.Select(project => (project.Name, project.IsOpen)), Is.EqualTo(new[] { ("Copy", true) }));
    }

    [Test]
    public async Task A_change_while_the_first_list_is_read_is_sent_once_it_is_listed()
    {
        var sources = new FakeSources();
        string plain = WriteProject("Plain", Guid.NewGuid());
        sources.Recent.Add(plain);
        using var catalog = new RemoteProjectCatalog(sources, TimeSpan.FromMilliseconds(20));
        var changes = new ConcurrentQueue<RemoteProjectsChanged>();
        catalog.Changed += changes.Enqueue;
        // A thread starts while the first list reads the thread index.
        sources.OnListThreads = (file, read) =>
        {
            sources.OnListThreads = null;
            sources.Threads[file] = [Thread(unread: true)];
            sources.Raise(file);
            return read;
