using System.Text.Json;
using System.Text.Json.Nodes;
using Beutl.Agents;

namespace Beutl.Agents.Tests;

public sealed class AgentThreadStoreTests
{
    [Test]
    public async Task OrganizesThreadsAndSearchesPersistedTitlesAndMessageBodies()
    {
        var directory = Directory.CreateTempSubdirectory("beutl-agent-organization-");
        try
        {
            string project = Path.Combine(directory.FullName, "project.beutl");
            var store = new AgentThreadStore(directory.FullName);
            var opening = await store.CreateAsync(project, "codex", "Opening", AgentPermissionMode.Auto);
            var titleOnly = await store.CreateAsync(project, "claude", "Needle reference", AgentPermissionMode.Auto);
            var archived = await store.CreateAsync(project, "claude", "Old cuts", AgentPermissionMode.Auto);
            var now = DateTimeOffset.UtcNow;
            var turn = Guid.NewGuid();
            await store.AppendAsync(project, new AgentUserMessage(opening.Id, turn, now, "Review the first scene",
                Notes: [new AgentReviewNote(Guid.NewGuid(), 1), new AgentReviewNote(Guid.NewGuid(), 2.4, "The wordmark is too close to the edge")]));
            await store.AppendAsync(project, new AgentAssistantMessageCompleted(opening.Id, turn, now,
                new string('a', 80) + " The NEEDLE\n  is in the second scene. " + new string('b', 130)));
            await store.AppendAsync(project, new AgentTurnCompleted(opening.Id, turn, now));
            await store.AppendAsync(project, new AgentUserMessage(archived.Id, turn, now, "Imported needle footage"));
            await store.SetPinnedAsync(project, opening.Id, true);
            await store.SetArchivedAsync(project, archived.Id, true);

            var reopened = new AgentThreadStore(directory.FullName);
            var listed = await reopened.ListAsync(project);
            Assert.Multiple(() =>
            {
                Assert.That(listed[0].Id, Is.EqualTo(opening.Id));
                Assert.That(listed[0].IsPinned, Is.True);
                Assert.That(listed[0].IsUnread, Is.True);
                Assert.That(listed.Single(thread => thread.Id == archived.Id).IsArchived, Is.True);
                var legacy = listed.Single(thread => thread.Id == titleOnly.Id);
                Assert.That(legacy.LastReadAt, Is.Null);
                Assert.That(legacy.IsPinned, Is.False);
                Assert.That(legacy.IsArchived, Is.False);
                Assert.That(legacy.IsUnread, Is.False);
            });

            var search = await reopened.SearchThreadsAsync(project, "  needle ", false);
            Assert.Multiple(() =>
            {
                Assert.That(search.Select(hit => hit.Thread.Id), Is.EqualTo(new[] { opening.Id }));
                Assert.That(search[0].MatchSnippet, Does.StartWith("…").And.Contain("NEEDLE is in the second scene").And.EndWith("…"));
                Assert.That(search[0].MatchSnippet, Has.Length.LessThanOrEqualTo(130));
            });
            Assert.That((await reopened.SearchThreadsAsync(project, "wordmark", false)).Single().MatchSnippet, Is.EqualTo("The wordmark is too close to the edge"));
            Assert.That((await reopened.SearchThreadsAsync(project, "needle", true)).Select(hit => hit.Thread.Id),
                Does.Contain(archived.Id));

            var read = await reopened.MarkReadAsync(project, opening.Id);
            var persisted = (await store.GetAsync(project, opening.Id))!;
            Assert.That(persisted.LastReadAt, Is.EqualTo(read.LastReadAt));
            Assert.That(persisted.IsUnread, Is.False);
            Assert.That(read.UpdatedAt, Is.EqualTo(listed[0].UpdatedAt));
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Test]
    public async Task PersistsSentAttachmentsTurnMetricsAndCheckpointChangesWithLegacyDefaults()
    {
        var directory = Directory.CreateTempSubdirectory("beutl-agent-phase3-store-");
        try
        {
            string project = Path.Combine(directory.FullName, "project.beutl");
            var store = new AgentThreadStore(directory.FullName);
            var thread = await store.CreateAsync(project, "claude", "Opening title", AgentPermissionMode.Auto);
            Guid turn = Guid.NewGuid();
            var now = DateTimeOffset.UtcNow;
            AgentUserAttachment[] attachments =
            [
                new(Path.Combine(directory.FullName, "frame.png"), "Current frame", "image/png", "PNG", true),
                new(Path.Combine(directory.FullName, "notes.txt"), "Pasted text", "text/plain", "30 lines", false),
            ];
            var completed = new AgentTurnCompleted(thread.Id, turn, now, 3460, 1000, 240, 800, "claude-opus");
            var phase = new AgentTurnPhaseChanged(thread.Id, turn, now, AgentTurnPhase.Compacting);
            var usage = new AgentTurnUsageUpdated(thread.Id, turn, now, 1000, 240, 800, "claude-opus");
            AgentTimelineEvent[] entries =
            [
                new AgentUserMessage(thread.Id, turn, now, "Use these references", attachments),
                new AgentUserMessage(thread.Id, turn, now, "A legacy prompt"),
                phase, usage, completed,
                new AgentTurnHistoryRecorded(thread.Id, turn, now, 2, ["Move title", "Add fade"]),
                new AgentTurnHistoryRecorded(thread.Id, turn, now, 1),
                new AgentTurnCompleted(thread.Id, turn, now),
            ];
            foreach (var entry in entries)
                await store.AppendAsync(project, entry);
            var timeline = await new AgentThreadStore(directory.FullName).ReadTimelineAsync(project, thread.Id);
            Assert.Multiple(() =>
            {
                Assert.That(((AgentUserMessage)timeline[0]).Attachments, Is.EqualTo(attachments));
                Assert.That(((AgentUserMessage)timeline[1]).Attachments, Is.Null);
                Assert.That(timeline.Skip(2).Take(3), Is.EqualTo(new AgentTimelineEvent[] { phase, usage, completed }));
                Assert.That(((AgentTurnHistoryRecorded)timeline[5]).Changes, Is.EqualTo(new[] { "Move title", "Add fade" }));
                Assert.That(((AgentTurnHistoryRecorded)timeline[6]).Changes, Is.Null);
                Assert.That(((AgentTurnCompleted)timeline[7]).DurationMs, Is.Null);
            });
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Test]
    public async Task SkipsTranscriptLinesItCannotReadAndKeepsTheRest()
    {
        var directory = Directory.CreateTempSubdirectory("beutl-agent-unreadable-");
        try
        {
            string project = Path.Combine(directory.FullName, "project.beutl");
            var store = new AgentThreadStore(directory.FullName);
            var thread = await store.CreateAsync(project, "claude", "Opening", AgentPermissionMode.Auto);
            Guid turn = Guid.NewGuid();
            var now = DateTimeOffset.UtcNow;
            var prompt = new AgentUserMessage(thread.Id, turn, now, "Review the opening");
            var completed = new AgentTurnCompleted(thread.Id, turn, now, 1200);
            await store.AppendAsync(project, prompt);
            string[] unreadable =
            [
                JsonSerializer.Serialize(new { type = "futureEvent", threadId = thread.Id, turnId = turn, timestamp = now }),
                // A status this build does not know reads as the default instead of hiding the line.
                JsonSerializer.Serialize(new
                {
                    type = "toolCallCompleted", threadId = thread.Id, turnId = turn, timestamp = now, toolCallId = "task", status = "killed"
                }),
                JsonSerializer.Serialize(new { type = "turnCompleted", threadId = thread.Id, turnId = turn, timestamp = now, durationMs = 3420.5 }),
                "{not json",
                "null",
            ];
            string path = Path.Combine(store.ProjectDirectory(project), $"{thread.Id:N}.jsonl");
            await File.AppendAllTextAsync(path, string.Join('\n', unreadable) + "\n");
            await store.AppendAsync(project, completed);

            var timeline = await new AgentThreadStore(directory.FullName).ReadTimelineAsync(project, thread.Id);
            Assert.That(timeline, Is.EqualTo(new AgentTimelineEvent[]
            {
                prompt, new AgentToolCallCompleted(thread.Id, turn, now, "task", default), completed
            }));
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Test]
    public async Task AppendsStreamedEventsWithoutReadingTheIndex()
    {
        var directory = Directory.CreateTempSubdirectory("beutl-agent-deltas-");
        try
        {
            string project = Path.Combine(directory.FullName, "project.beutl");
            var store = new AgentThreadStore(directory.FullName);
            var thread = await store.CreateAsync(project, "codex", "Opening", AgentPermissionMode.Auto);
            Guid turn = Guid.NewGuid();
            var now = DateTimeOffset.UtcNow;
            await store.AppendAsync(project, new AgentUserMessage(thread.Id, turn, now, "Review the opening"));

            // An index that cannot be read shows that these appends never read it.
            await File.WriteAllTextAsync(Path.Combine(store.ProjectDirectory(project), "index.json"), "{");
            var delta = new AgentAssistantTextDelta(thread.Id, turn, now, "Looking at the title", "message");
            var thought = new AgentReasoningDelta(thread.Id, turn, now, "Checking the safe area");
            var tool = new AgentToolCallUpdated(thread.Id, turn, now, "render", AgentToolStatus.Running, "Rendering");
            await store.AppendAsync(project, delta);
            await store.AppendAsync(project, thought);
            await store.AppendAsync(project, tool);

            var timeline = await store.ReadTimelineAsync(project, thread.Id);
            Assert.That(timeline.Skip(1), Is.EqualTo(new AgentTimelineEvent[] { delta, thought, tool }));
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Test]
    public async Task AppendsStreamedEventsWhileTheIndexIsLockedAndFallsBackToItForTheFirstEvent()
    {
        var directory = Directory.CreateTempSubdirectory("beutl-agent-locked-index-");
        try
        {
            string project = Path.Combine(directory.FullName, "project.beutl");
            var store = new AgentThreadStore(directory.FullName);
            var thread = await store.CreateAsync(project, "codex", "Opening", AgentPermissionMode.Auto);
            var fresh = await store.CreateAsync(project, "codex", "Fresh", AgentPermissionMode.Auto);
            Guid turn = Guid.NewGuid();
            var now = DateTimeOffset.UtcNow;
            await store.AppendAsync(project, new AgentUserMessage(thread.Id, turn, now, "Review the opening"));
            var delta = new AgentAssistantTextDelta(thread.Id, turn, now, "Looking at the title", "message");
            var thought = new AgentReasoningDelta(thread.Id, turn, now, "Checking the safe area");
            string index = Path.Combine(store.ProjectDirectory(project), "index.json");

            using (new FileStream(index, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                // Streamed events do not change the index, so a lock on it must not hold them up.
                await store.AppendAsync(project, delta);
                await store.AppendAsync(project, thought);

                // The first event of a thread still takes the full path, which reads the index.
                await Assert.ThatAsync(
                    () => store.AppendAsync(project, new AgentAssistantTextDelta(fresh.Id, turn, now, "First", "message")),
                    Throws.TypeOf<IOException>());
            }

            await store.AppendAsync(project, new AgentAssistantTextDelta(fresh.Id, turn, now, "First", "message"));
            var timeline = await store.ReadTimelineAsync(project, thread.Id);
            var freshTimeline = await store.ReadTimelineAsync(project, fresh.Id);
            var metadata = await store.GetAsync(project, thread.Id);
            Assert.Multiple(() =>
            {
                Assert.That(timeline.Skip(1), Is.EqualTo(new AgentTimelineEvent[] { delta, thought }));
                Assert.That(metadata!.Title, Is.EqualTo("Opening"));
                Assert.That(freshTimeline, Has.Count.EqualTo(1));
            });
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Test]
    public async Task CompactingAnEndedTurnJoinsItsAdjacentDeltasAndKeepsEverythingElse()
    {
        var directory = Directory.CreateTempSubdirectory("beutl-agent-compact-");
        try
        {
            string project = Path.Combine(directory.FullName, "project.beutl");
            var store = new AgentThreadStore(directory.FullName);
            var thread = await store.CreateAsync(project, "codex", "Opening", AgentPermissionMode.Auto);
            Guid earlier = Guid.NewGuid();
            Guid turn = Guid.NewGuid();
            var t = DateTimeOffset.UtcNow;
            var id = thread.Id;
            await store.AppendAsync(project, new AgentAssistantTextDelta(id, earlier, t, "Earlier ", "old"));
            await store.AppendAsync(project, new AgentAssistantTextDelta(id, earlier, t, "reply", "old"));
            AgentTimelineEvent[] stream =
            [
                new AgentUserMessage(id, turn, t, "Trim the intro"),
                new AgentReasoningDelta(id, turn, t.AddSeconds(1), "Checking "),
                new AgentReasoningDelta(id, turn, t.AddSeconds(2), "the cut"),
                new AgentAssistantTextDelta(id, turn, t.AddSeconds(3), "Trimmed ", "first"),
                new AgentAssistantTextDelta(id, turn, t.AddSeconds(4), "the intro.", "first"),
                new AgentToolCallStarted(id, turn, t.AddSeconds(5), "render", "render_still"),
                new AgentAssistantTextDelta(id, turn, t.AddSeconds(6), " Done", "first"),
                new AgentAssistantMessageCompleted(id, turn, t.AddSeconds(7), "Trimmed the intro. Done", "first"),
                new AgentAssistantTextDelta(id, turn, t.AddSeconds(8), "Next, ", "second"),
            ];
            foreach (var entry in stream)
                await store.AppendAsync(project, entry);
            string path = Path.Combine(store.ProjectDirectory(project), $"{id:N}.jsonl");
            string newer = $$"""{"type":"fromANewerBuild","threadId":"{{id}}","turnId":"{{turn}}"}""";
            await File.AppendAllTextAsync(path, newer + "\n");
            await store.AppendAsync(project, new AgentAssistantTextDelta(id, turn, t.AddSeconds(9), "the outro", "second"));
            await store.AppendAsync(project, new AgentTurnCancelled(id, turn, t.AddSeconds(10)));
            string[] before = await File.ReadAllLinesAsync(path);

            await store.CompactTurnAsync(project, id, turn);

            string[] after = await File.ReadAllLinesAsync(path);
            Assert.That(after.Take(2), Is.EqualTo(before.Take(2)), "lines of another turn stay as written");
            Assert.That(after, Does.Contain(newer));
            Assert.That((await store.ReadTimelineAsync(project, id)).Skip(2), Is.EqualTo(new AgentTimelineEvent[]
            {
                stream[0],
                new AgentReasoningDelta(id, turn, t.AddSeconds(1), "Checking the cut"),
                new AgentAssistantTextDelta(id, turn, t.AddSeconds(3), "Trimmed the intro.", "first"),
                stream[5],
                new AgentAssistantMessageCompleted(id, turn, t.AddSeconds(6), "Trimmed the intro. Done", "first"),
                stream[8],
                new AgentAssistantTextDelta(id, turn, t.AddSeconds(9), "the outro", "second"),
                new AgentTurnCancelled(id, turn, t.AddSeconds(10))
            }));
            Assert.That((await store.SearchThreadsAsync(project, "intro. Done", false)).Single().MatchSnippet,
                Is.EqualTo("Trimmed the intro. Done"));

            await store.CompactTurnAsync(project, id, turn);
            Assert.That(await File.ReadAllLinesAsync(path), Is.EqualTo(after));
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    // A command that a turn left in the background ends among the entries of the turns that follow.
    [Test]
    public async Task ForksAndRewindsKeepWhatACommandInTheBackgroundCameToAndNotTheTurnsAroundIt()
    {
        var directory = Directory.CreateTempSubdirectory("beutl-agent-fork-background-");
        try
        {
            string project = Path.Combine(directory.FullName, "project.beutl");
            var store = new AgentThreadStore(directory.FullName);
            var thread = await store.CreateAsync(project, "claude", "Render", AgentPermissionMode.Supervised);
            Guid[] turns = [Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid()];
            var now = DateTimeOffset.UtcNow;
            foreach (Guid turn in turns)
            {
                await store.AppendAsync(project, new AgentTurnStarted(thread.Id, turn, now));
                await store.AppendAsync(project, new AgentUserMessage(thread.Id, turn, now, $"Prompt {Array.IndexOf(turns, turn)}"));
                if (turn == turns[0])
                    await store.AppendAsync(project, new AgentToolCallStarted(thread.Id, turn, now, "render", "Bash", IsBackground: true));
                if (turn == turns[1])
                    await store.AppendAsync(project, new AgentToolCallCompleted(thread.Id, turns[0], now, "render", AgentToolStatus.Completed));
                await store.AppendAsync(project, new AgentTurnCompleted(thread.Id, turn, now));
            }

            var fork = await store.ForkThreadAsync(project, thread.Id, turns[0], "Fork");
            var forked = await store.ReadTimelineAsync(project, fork.Id);
            Assert.Multiple(() =>
            {
                Assert.That(forked.Select(entry => entry.TurnId), Is.All.EqualTo(turns[0]));
                Assert.That(forked.Last(), Is.TypeOf<AgentToolCallCompleted>());
                Assert.That(forked, Has.Count.EqualTo(5));
            });

            var rewound = await store.RewindTurnAsync(project, thread.Id, turns[1]);
            Assert.That(rewound.Timeline.Select(entry => entry with { ThreadId = fork.Id }), Is.EqualTo(forked));
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Test]
    public async Task ForkAndRewindSaveTheRequestedTurnBoundaryAndClearResumeState()
    {
        var directory = Directory.CreateTempSubdirectory("beutl-agent-fork-");
        try
        {
            string project = Path.Combine(directory.FullName, "project.beutl");
            var store = new AgentThreadStore(directory.FullName);
            var thread = await store.CreateAsync(project, "codex", "Opening", AgentPermissionMode.Supervised, "gpt-6.2-sol");
            Guid first = Guid.NewGuid();
            Guid second = Guid.NewGuid();
            var now = DateTimeOffset.UtcNow;
            await store.AppendAsync(project, new AgentSessionStateChanged(thread.Id, null, now, AgentSessionState.Open, "old-session"));
            await store.AppendAsync(project, new AgentTurnStarted(thread.Id, first, now));
            await store.AppendAsync(project, new AgentUserMessage(thread.Id, first, now, "First prompt"));
            await store.AppendAsync(project, new AgentUserMessage(thread.Id, first, now, "Steered prompt"));
            await store.AppendAsync(project, new AgentPermissionRequested(thread.Id, first, now, new("approval", thread.Id, first, "Edit")));
            await store.AppendAsync(project, new AgentTurnCompleted(thread.Id, first, now, 234));
            await store.AppendAsync(project, new AgentTurnHistoryRecorded(thread.Id, first, now, 1, ["Add title"]));
            await store.SetModelAsync(project, thread.Id, thread.Model, "high", CancellationToken.None);
            await store.AppendAsync(project, new AgentTurnStarted(thread.Id, second, now));
            await store.AppendAsync(project, new AgentUserMessage(thread.Id, second, now, "Second prompt"));
            await store.AppendAsync(project, new AgentTurnCompleted(thread.Id, second, now));

            var fork = await store.ForkThreadAsync(project, thread.Id, first, "Fork");
            var beforeFirst = await store.ForkThreadAsync(project, thread.Id, first, "Before first", includeTurn: false);
            var reopened = new AgentThreadStore(directory.FullName);
            var prefix = await reopened.ReadTimelineAsync(project, fork.Id);
            Assert.That(await reopened.ReadTimelineAsync(project, beforeFirst.Id), Is.Empty);
            Assert.Multiple(() =>
            {
                Assert.That(fork.Id, Is.Not.EqualTo(thread.Id));
                Assert.That(fork.Model, Is.EqualTo(thread.Model));
                Assert.That(fork.ExternalSessionId, Is.Null);
                Assert.That(fork.RestorePreviousMessages, Is.True);
                Assert.That(prefix.All(entry => entry.ThreadId == fork.Id && entry.TurnId == first), Is.True);
                Assert.That(prefix.OfType<AgentPermissionRequested>().Single().Request.ThreadId, Is.EqualTo(fork.Id));
                Assert.That(prefix.OfType<AgentUserMessage>().Select(entry => entry.Text), Is.EqualTo(new[] { "First prompt", "Steered prompt" }));
                Assert.That(prefix.Last(), Is.TypeOf<AgentTurnHistoryRecorded>());
            });
            Assert.That((await reopened.GetAsync(project, thread.Id))!.ExternalSessionId, Is.EqualTo("old-session"));
            Assert.That((await reopened.ReadTimelineAsync(project, thread.Id)).OfType<AgentTurnCompleted>(), Has.Exactly(2).Items);

            var rewound = await reopened.RewindTurnAsync(project, thread.Id, second);
            Assert.That(rewound.Thread.ExternalSessionId, Is.Null);
            Assert.That(rewound.Timeline.Last(), Is.TypeOf<AgentThreadModelChanged>());
            Assert.That(rewound.Timeline.SkipLast(1).Select(entry => entry.GetType()), Is.EqualTo(prefix.Select(entry => entry.GetType())));
            Assert.That(await store.GetAsync(project, thread.Id), Is.EqualTo(rewound.Thread));
            Assert.That((await store.ReadTimelineAsync(project, thread.Id)).Where(entry => entry.TurnId.HasValue)
                .Select(entry => entry.TurnId), Is.All.EqualTo(first));
            await Assert.ThatAsync(() => store.RewindTurnAsync(project, thread.Id, second), Throws.TypeOf<KeyNotFoundException>());
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    // Each turn's session point is "session" and the name of the turn.
    [Test]
    public async Task AForkOrRewindGoesOnWhereTheTurnsThatStayEndedInASessionOfTheThreadsProvider()
    {
        var directory = Directory.CreateTempSubdirectory("beutl-agent-fork-point-");
        try
        {
            string project = Path.Combine(directory.FullName, "project.beutl");
            var store = new AgentThreadStore(directory.FullName);
            var now = DateTimeOffset.UtcNow;
            async Task<Guid> Turn(Guid thread, string? name)
            {
                Guid turn = Guid.NewGuid();
                await store.AppendAsync(project, new AgentTurnStarted(thread, turn, now));
                await store.AppendAsync(project, new AgentUserMessage(thread, turn, now, "Prompt"));
                if (name is not null)
                    await store.AppendAsync(project, new AgentSessionStateChanged(thread, turn, now, AgentSessionState.Open, "session", name));
                await store.AppendAsync(project, new AgentTurnCompleted(thread, turn, now));
                return turn;
            }
            async Task<string?> ForkEntry(Guid thread, Guid? turn, bool includeTurn = true)
                => (await store.ForkThreadAsync(project, thread, turn, "Fork", includeTurn)).ForkFrom?.EntryId;

            var plain = await store.CreateAsync(project, "claude", "Plain", AgentPermissionMode.Auto);
            Guid one = await Turn(plain.Id, "one");
            Guid two = await Turn(plain.Id, "two");
            Guid unknown = await Turn(plain.Id, null);
            Assert.Multiple(async () =>
            {
                Assert.That(await ForkEntry(plain.Id, one), Is.EqualTo("one"));
                Assert.That(await ForkEntry(plain.Id, one, includeTurn: false), Is.Null);
