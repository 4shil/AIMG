using System.Diagnostics;
using System.Text.Json.Nodes;
using Beutl.Configuration;
using Beutl.Editor.Components.OutputTab;
using Beutl.Language;
using Beutl.Serialization;
using Beutl.Services;
using Beutl.Services.PrimitiveImpls;
using Beutl.Testing.Headless;
using Beutl.ViewModels.Tools;

namespace Beutl.HeadlessUITests;

// Two Beutl instances can run on one home, and each holds the output presets it read when it loaded them (#5235). A
// save writes the file as it is on disk with what its own instance changed since it last read or wrote the file, so
// neither undoes what the other added, changed or removed. An instance never takes the other's presets into its list.
[TestFixture]
public sealed class OutputPresetMergeOnSaveTests
{
    // The output of an extension that is not installed here, so its preset does not load.
    private const string NotInstalled = "[Not.Installed]Not.Installed:FancyOutputExtension";

    // Every platform preset of this build. A file that has them all, each already applying its frame size and rates,
    // is one a load neither adds to nor updates, whether or not FFmpeg is installed here.
    private static readonly string[] s_platformKeys =
    [
        "Platform.YouTube_1080p60", "Platform.YouTube_4K60", "Platform.Twitter_1080p", "Platform.Instagram_Reels",
        "Platform.Instagram_Feed", "Platform.TikTok", "Platform.Discord_8MB",
    ];

    private static readonly string s_sceneOutput = TypeFormat.ToString(typeof(SceneOutputExtension));

    private string _directory = null!;

    private string FilePath => Path.Combine(_directory, OutputPresetService.FileName);

    private string LockPath => FilePath + ".lock";

    private string OtherPath => Path.Combine(_directory, "other.json");

    [SetUp]
    public void SetUp()
    {
        _directory = Path.Combine(BeutlHomeIsolation.CurrentHome!, $"output-presets-merge-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_directory);
    }

    [TearDown]
    public void TearDown() => Directory.Delete(_directory, recursive: true);

    // The key behavior, and what #5235 reported: B holds the presets as they were before A's save, and its own save
    // wrote them back over A's.
    [Test]
    public void A_preset_added_in_one_instance_survives_one_added_in_the_other()
    {
        (OutputPresetService a, OutputPresetService b) = StartTwo(Entry("Web", "web"));

        Add(a, "Mobile", "mobile");
        Add(b, "Archive", "archive");

        Assert.That(
            UserPresets(Start()),
            Is.EqualTo(new[] { ("Web", "web"), ("Mobile", "mobile"), ("Archive", "archive") }));
    }

    // Taking the other's presets in would change the list under the user, and settings sync, which reads the presets
    // of its instance and follows its saves, would record them as edits made here.
    [Test]
    public void An_instance_keeps_its_own_list_and_raises_only_its_own_save()
    {
        (OutputPresetService a, OutputPresetService b) = StartTwo(Entry("Web", "web"));
        int saved = 0;
        b.Saved += () => saved++;

        Add(a, "Mobile", "mobile");
        Add(b, "Archive", "archive");

        Assert.Multiple(() =>
        {
            Assert.That(UserPresets(b), Is.EqualTo(new[] { ("Web", "web"), ("Archive", "archive") }));
            Assert.That(UserEntries(b.ReadEntries()!), Is.EqualTo(new[] { ("Web", "web"), ("Archive", "archive") }));
            Assert.That(saved, Is.EqualTo(1));
        });
    }

    // A load only reads the file, so it shares it for reading and can run while the other instance reads it too
    // (#5254). Before the fix it opened the file for writing with no sharing, which failed against another read and
    // left this instance with the default presets.
    [Test]
    public void A_load_reads_the_file_while_another_instance_reads_it()
    {
        Seed(Entry("Web", "web"));

        OutputPresetService service;
        using (new FileStream(FilePath, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            service = Start();
        }

        Assert.That(service.ReadEntries(), Is.Not.Null, "the file was restored");
        Assert.That(UserPresets(service), Is.EqualTo(new[] { ("Web", "web") }));
    }

    [Test]
    public void A_preset_added_in_one_instance_survives_every_later_save_of_the_other()
    {
        (OutputPresetService a, OutputPresetService b) = StartTwo(Entry("Web", "web"));
        Add(a, "Mobile", "mobile");

        // B never holds the preset, so each of its saves has to find it in the file again.
        Add(b, "Archive", "archive");
        Add(b, "Master", "master");
        Rename(b, Find(b, "Archive"), "Archive 4K");
        Remove(b, Find(b, "Master"));

        Assert.That(
            UserPresets(Start()),
            Is.EqualTo(new[] { ("Web", "web"), ("Mobile", "mobile"), ("Archive 4K", "archive") }));
    }

    [Test]
    public void A_preset_removed_in_one_instance_is_not_written_back_by_the_other()
    {
        (OutputPresetService a, OutputPresetService b) = StartTwo(Entry("Web", "web"), Entry("Archive", "archive"));

        Remove(a, Find(a, "Archive"));
        Add(b, "Mobile", "mobile");

        Assert.That(UserPresets(Start()), Is.EqualTo(new[] { ("Web", "web"), ("Mobile", "mobile") }));
    }

    [Test]
    public void A_preset_removed_in_one_instance_while_the_other_added_one_is_removed()
    {
        (OutputPresetService a, OutputPresetService b) = StartTwo(Entry("Web", "web"), Entry("Archive", "archive"));

        Add(a, "Mobile", "mobile");
        Remove(b, Find(b, "Archive"));

        Assert.That(UserPresets(Start()), Is.EqualTo(new[] { ("Web", "web"), ("Mobile", "mobile") }));
    }

    [Test]
    public void A_preset_both_instances_removed_is_gone()
    {
        (OutputPresetService a, OutputPresetService b) = StartTwo(Entry("Web", "web"), Entry("Archive", "archive"));

        Remove(a, Find(a, "Archive"));
        Remove(b, Find(b, "Archive"));

        Assert.That(UserPresets(Start()), Is.EqualTo(new[] { ("Web", "web") }));
    }

    [Test]
    public void A_preset_renamed_in_one_instance_keeps_its_place_among_what_the_other_saved()
    {
        (OutputPresetService a, OutputPresetService b) =
            StartTwo(Entry("Web", "web"), Entry("Archive", "archive"), Entry("Master", "master"));

        Add(a, "Mobile", "mobile");
        Rename(b, Find(b, "Archive"), "Archive 4K");

        Assert.That(
            UserEntries(),
            Is.EqualTo(new[] { ("Web", "web"), ("Archive 4K", "archive"), ("Master", "master"), ("Mobile", "mobile") }));
    }

    // The file no longer has the preset as B knows it, so B's rename has to find what A made of it. It is the entry
    // B never had that differs from B's only in its name.
    [Test]
    public void When_both_instances_rename_one_preset_the_later_save_wins()
    {
        (OutputPresetService a, OutputPresetService b) = StartTwo(Entry("Web", "web"), Entry("Archive", "archive"));

        Rename(a, Find(a, "Web"), "Web A");
        Rename(b, Find(b, "Web"), "Web B");

        Assert.That(UserEntries(), Is.EqualTo(new[] { ("Web B", "web"), ("Archive", "archive") }));
    }

    [Test]
    public void A_rename_that_a_later_one_replaced_is_not_written_back()
    {
        (OutputPresetService a, OutputPresetService b) = StartTwo(Entry("Web", "web"));
        Rename(a, Find(a, "Web"), "Web A");
        Rename(b, Find(b, "Web"), "Web B");

        Add(a, "Mobile", "mobile");

        Assert.That(UserEntries(), Is.EqualTo(new[] { ("Web B", "web"), ("Mobile", "mobile") }));
    }

    // What A added is no version of the preset B renamed, though it is the only entry B does not know. A preset that
    // the other instance removed and this one changed comes back as this one has it.
    [Test]
    public void A_rename_never_replaces_another_preset_the_other_instance_added()
    {
        (OutputPresetService a, OutputPresetService b) = StartTwo(Entry("Web", "web"));
        Remove(a, Find(a, "Web"));
        Add(a, "Mobile", "mobile");

        Rename(b, Find(b, "Web"), "Web B");

        Assert.That(UserEntries(), Is.EqualTo(new[] { ("Mobile", "mobile"), ("Web B", "web") }));
    }

    // Names are not unique in this store, as after "Convert to preset" twice, so an entry is found by all it holds.
    [Test]
    public void Of_two_presets_with_one_name_the_one_that_was_edited_changes()
    {
        (OutputPresetService a, OutputPresetService b) = StartTwo(Entry("Web", "one"), Entry("Web", "two"));
        Add(a, "Mobile", "mobile");

        Rename(b, b.Items.First(item => Marker(item) == "two"), "Web 2");
        (string, string)[] renamed = UserEntries();
        Remove(b, Find(b, "Web"));

        Assert.Multiple(() =>
        {
            Assert.That(renamed, Is.EqualTo(new[] { ("Web", "one"), ("Web 2", "two"), ("Mobile", "mobile") }));
            Assert.That(UserEntries(), Is.EqualTo(new[] { ("Web 2", "two"), ("Mobile", "mobile") }));
        });
    }

    // Of two presets that hold the same, one added here is added although the file has an equal one.
    [Test]
    public void A_preset_the_user_has_twice_is_written_twice()
    {
        (OutputPresetService a, OutputPresetService b) = StartTwo(Entry("Web", "web"));
        Add(a, "Mobile", "mobile");

        Add(b, "Copy", "copy");
        Add(b, "Copy", "copy");
        (string, string)[] added = UserEntries();
        Remove(b, Find(b, "Copy"));

        Assert.Multiple(() =>
        {
            Assert.That(added, Is.EqualTo(new[] { ("Web", "web"), ("Mobile", "mobile"), ("Copy", "copy"), ("Copy", "copy") }));
            Assert.That(UserEntries(), Is.EqualTo(new[] { ("Web", "web"), ("Mobile", "mobile"), ("Copy", "copy") }));
        });
    }

    // Both instances make the same edit when settings sync brings each the same change. The second save finds the
    // file without the entry it gave up, and the equal entry that is still there is the one both keep.
    [Test]
    public void Of_two_equal_presets_the_one_both_instances_kept_stays_when_both_rename_the_other()
    {
        (OutputPresetService a, OutputPresetService b) = StartTwo(Entry("Copy", "copy"), Entry("Copy", "copy"));

        Rename(a, a.Items.Last(item => item.Name.Value == "Copy"), "Renamed");
        Rename(b, b.Items.Last(item => item.Name.Value == "Copy"), "Renamed");

        Assert.That(UserEntries(), Is.EqualTo(new[] { ("Copy", "copy"), ("Renamed", "copy") }));
    }

    // A preset of an extension that is not installed is no preset in either list, and stays where the file has it.
    [Test]
    public void An_entry_that_did_not_load_survives_the_saves_of_both_instances()
    {
        (OutputPresetService a, OutputPresetService b) =
            StartTwo(Entry("Fancy", "fancy", extension: NotInstalled), Entry("Web", "web"));

        Add(a, "Mobile", "mobile");
        Add(b, "Archive", "archive");
        Remove(b, Find(b, "Web"));
        Add(a, "Master", "master");

        Assert.Multiple(() =>
        {
            Assert.That(
                UserEntries(),
                Is.EqualTo(new[] { ("Fancy", "fancy"), ("Mobile", "mobile"), ("Archive", "archive"), ("Master", "master") }));
            Assert.That(FileEntries()[s_platformKeys.Length]!["Extension"]!.GetValue<string>(), Is.EqualTo(NotInstalled));
        });
    }

    [Test]
    public void A_save_writes_the_whole_list_when_the_file_is_gone()
    {
        (OutputPresetService a, OutputPresetService b) = StartTwo(Entry("Web", "web"));
        Add(a, "Mobile", "mobile");
        File.Delete(FilePath);

        Add(b, "Archive", "archive");

        Assert.That(UserPresets(Start()), Is.EqualTo(new[] { ("Web", "web"), ("Archive", "archive") }));
    }

    [TestCase("[{\"Name\": \"cut off", TestName = "{m}(cut off)")]
    [TestCase("{\"Name\": \"Web\"}", TestName = "{m}(not an array)")]
    [TestCase("[{\"Name\": \"A\", \"Name\": \"B\"}]", TestName = "{m}(repeated key)")]
    [TestCase("", TestName = "{m}(empty)")]
    public void A_save_writes_the_whole_list_when_the_file_cannot_be_read(string text)
    {
        (OutputPresetService a, OutputPresetService b) = StartTwo(Entry("Web", "web"));
        Add(a, "Mobile", "mobile");
        File.WriteAllText(FilePath, text);

        Assert.DoesNotThrow(() => Add(b, "Archive", "archive"));

        Assert.That(UserPresets(Start()), Is.EqualTo(new[] { ("Web", "web"), ("Archive", "archive") }));
    }

    // The other instance may be in the middle of its save. The file is read only once the lock is taken, or the
    // save would take the content from before the other's write for the file it knows and write its list over it.
    [Test]
    public void A_save_that_waited_for_the_lock_keeps_what_was_written_meanwhile()
    {
        (OutputPresetService a, OutputPresetService b) = StartTwo(Entry("Web", "web"));
        byte[] read = File.ReadAllBytes(FilePath);
        Add(a, "Mobile", "mobile");
        byte[] written = File.ReadAllBytes(FilePath);
        // Back to what both read, so that A's save falls into the time B waits.
        File.WriteAllBytes(FilePath, read);
        Task save;
        using (new FileStream(LockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
        {
            save = Task.Run(() => Add(b, "Archive", "archive"));
            // Long enough for the save to reach the lock, and well within the time it waits for it.
            Thread.Sleep(100);
            File.WriteAllBytes(FilePath, written);
        }

        save.Wait();

        Assert.That(
            UserPresets(Start()),
            Is.EqualTo(new[] { ("Web", "web"), ("Mobile", "mobile"), ("Archive", "archive") }));
    }

    // A save can run on the UI thread, so it waits for the lock only so long.
    [Test]
    public void A_save_goes_on_without_the_lock_when_another_holds_it_for_too_long()
    {
        (OutputPresetService a, OutputPresetService b) = StartTwo(Entry("Web", "web"));
        Add(a, "Mobile", "mobile");
        TimeSpan waited;
        using (new FileStream(LockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
        {
            long started = Stopwatch.GetTimestamp();
            Add(b, "Archive", "archive");
            waited = Stopwatch.GetElapsedTime(started);
        }

        Assert.Multiple(() =>
        {
            Assert.That(
                UserPresets(Start()),
                Is.EqualTo(new[] { ("Web", "web"), ("Mobile", "mobile"), ("Archive", "archive") }));
            Assert.That(waited, Is.GreaterThan(TimeSpan.FromMilliseconds(500)), "it waits for the lock first");
            Assert.That(waited, Is.LessThan(TimeSpan.FromSeconds(10)), "but not for as long as the lock is held");
        });
    }

    [Test]
    public void A_save_goes_on_without_the_lock_when_the_lock_file_cannot_be_created()
    {
        (OutputPresetService a, OutputPresetService b) = StartTwo(Entry("Web", "web"));
        // A directory in the way keeps the lock file from being opened, as a folder that cannot be written does.
        Directory.CreateDirectory(LockPath);

        Add(a, "Mobile", "mobile");
        Add(b, "Archive", "archive");

        Assert.That(
            UserPresets(Start()),
            Is.EqualTo(new[] { ("Web", "web"), ("Mobile", "mobile"), ("Archive", "archive") }));
    }

    // Deleting it would let an instance that waits for it and one that creates it anew each hold a lock.
    [Test]
    public void A_save_leaves_its_lock_file_behind_and_free()
    {
        Seed();

        Add(Start(), "Mobile", "mobile");

        Assert.That(File.Exists(LockPath), Is.True);
        Assert.DoesNotThrow(
            () => new FileStream(LockPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None).Dispose());
    }

    // Without the lock, a save can read the file before the other instance's save and replace it after.
    [Test]
    public void Two_instances_that_save_at_the_same_time_lose_no_preset()
    {
        (OutputPresetService a, OutputPresetService b) = StartTwo();

        // Few enough that neither instance waits for the other's whole run, which would outlast the wait for the lock.
        Parallel.Invoke(
            () =>
            {
                for (int i = 1; i <= 10; i++)
                    Add(a, $"A {i}", "a");
            },
            () =>
            {
                for (int i = 1; i <= 10; i++)
                    Add(b, $"B {i}", "b");
            });

        (string Name, string Marker)[] saved = UserPresets(Start());
        Assert.Multiple(() =>
        {
            Assert.That(
                saved.Where(preset => preset.Marker == "a").Select(preset => preset.Name),
                Is.EqualTo(Enumerable.Range(1, 10).Select(i => $"A {i}")));
            Assert.That(
                saved.Where(preset => preset.Marker == "b").Select(preset => preset.Name),
                Is.EqualTo(Enumerable.Range(1, 10).Select(i => $"B {i}")));
        });
    }

    // Settings sync replaces the entries of its instance, which do not have what the other instance added.
    [Test]
    public void Entries_that_settings_sync_replaces_keep_what_the_other_instance_added()
    {
        (OutputPresetService a, OutputPresetService b) = StartTwo(Entry("Web", "web"));
        Add(a, "Mobile", "mobile");
        int saved = 0;
        b.Saved += () => saved++;

