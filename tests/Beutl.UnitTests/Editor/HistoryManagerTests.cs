using System.Collections.Specialized;
using Beutl.Editor;
using Beutl.Editor.Operations;

namespace Beutl.UnitTests.Editor;

public class HistoryManagerTests
{
    [Test]
    public void IndexedMergingKeepsRemainingOperationsAfterANoopRemoval()
    {
        var transaction = new HistoryTransaction(1);
        var first = new Beutl.ProjectSystem.Element();
        var second = new Beutl.ProjectSystem.Element();
        var third = new Beutl.ProjectSystem.Element();
        void Add(CoreObject target, string before, string after)
            => transaction.AddOperation(new UpdatePropertyValueOperation<string>(target, "Name", after, before)
            {
                SequenceNumber = _sequenceGenerator.GetNext(),
            });

        Add(first, "a", "b");
        Add(second, "a", "b");
        Add(third, "a", "b");
        Add(second, "b", "a");
        Add(third, "b", "c");
        Assert.That(transaction.OperationCount, Is.EqualTo(2));
        Assert.That(((UpdatePropertyValueOperation<string>)transaction.Operations[1]).NewValue, Is.EqualTo("c"));
        Add(second, "a", "d");
        Assert.That(transaction.OperationCount, Is.EqualTo(3));
        Assert.That(((UpdatePropertyValueOperation<string>)transaction.Operations[2]).Object, Is.SameAs(second));
        Add(first, "b", "a");
        Add(third, "c", "a");
        Add(second, "d", "a");
        Assert.That(transaction.HasOperations, Is.False);
    }

    [TestCase(false)]
    [TestCase(true)]
    public void PartialHistoryFailure_RetryDoesNotRepeatSuccessfulOperations(bool redo)
    {
        using var manager = new HistoryManager(_sequenceGenerator);
        void RecordAtomic(Action apply, Action revert) => manager.Record(new AtomicOperation(apply, revert)
        {
            SequenceNumber = _sequenceGenerator.GetNext(),
        });
        int value = 2;
        bool fail = true;
        void FailsOnce()
        {
            if (!fail) return;
            fail = false;
            throw new InvalidOperationException("retryable failure before mutation");
        }
        if (redo)
        {
            RecordAtomic(() => value++, () => value--);
            RecordAtomic(() => { FailsOnce(); value++; }, () => value--);
        }
        else
        {
            RecordAtomic(() => value++, () => { FailsOnce(); value--; });
            RecordAtomic(() => value++, () => value--);
        }
        manager.Commit("non-idempotent operations");
        if (redo) Assert.That(manager.Undo(), Is.True);
        Assert.Throws<InvalidOperationException>(() => { if (redo) manager.Redo(); else manager.Undo(); });
        Assert.That(value, Is.EqualTo(1));
        Assert.That(redo ? manager.Redo() : manager.Undo(), Is.True);
        Assert.That(value, Is.EqualTo(redo ? 2 : 0));
        Assert.That(redo ? manager.Undo() : manager.Redo(), Is.True);
        Assert.That(value, Is.EqualTo(redo ? 0 : 2));
    }

    [TestCase(false, false)]
    [TestCase(false, true)]
    [TestCase(true, false)]
    [TestCase(true, true)]
    public void UnknownPartialFailure_PreservesHistoryAndAllowsReplayOfNewEdits(bool redo, bool jump)
    {
        using var manager = new HistoryManager(_sequenceGenerator);
        CreateValueOperation(manager, 1, 0);
        manager.Commit("Earlier operation");
        HistoryTransaction earlier = manager.PeekUndo()!;
        var failure = new IOException("partial mutation");
        manager.Record(
            () => { _root.Value++; if (redo) throw failure; },
            () => { _root.Value--; if (!redo) throw failure; });
        _root.Value = 2;
        manager.Commit("unsafe operation");
        HistoryTransaction unsafeTransaction = manager.PeekUndo()!;
        CreateValueOperation(manager, 3, 2);
        manager.Commit("Later operation");
        HistoryTransaction later = manager.PeekUndo()!;
        HistoryEntry[] entries = manager.GetEntriesSnapshot();
        if (!jump)
        {
            manager.Undo();
            if (redo)
                manager.Undo();
        }
        else if (redo)
        {
            manager.JumpTo(0);
        }

        var states = new List<HistoryState>();
        using var subscription = manager.StateChanged.Subscribe(states.Add);
        var exception = Assert.Throws<HistoryReplayException>(() =>
        {
            if (jump) manager.JumpTo(redo ? 3 : 0);
            else if (redo) manager.Redo();
            else manager.Undo();
        });
        int survivingValue = redo ? 2 : 1;
        int boundary = redo ? 1 : 2;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(exception!.InnerException, Is.SameAs(failure));
            Assert.That(_root.Value, Is.EqualTo(survivingValue));
            Assert.That(manager.CurrentIndex, Is.EqualTo(boundary));
            Assert.That(manager.UndoCount, Is.EqualTo(boundary));
            Assert.That(manager.RedoCount, Is.EqualTo(3 - boundary));
            Assert.That(manager.PeekUndo(), Is.SameAs(redo ? earlier : unsafeTransaction));
            Assert.That(manager.PeekRedo(), Is.SameAs(redo ? unsafeTransaction : later));
            Assert.That(manager.HasPendingOperations, Is.False);
            Assert.That(manager.Entries, Is.EqualTo(entries));
            Assert.That(states, Is.EqualTo(new[] { new HistoryState(false, false, boundary, 3 - boundary) }));
        }
        Assert.DoesNotThrow(() => manager.Commit());
        Assert.DoesNotThrow(() => manager.Rollback());
        Assert.DoesNotThrow(() => manager.ExecuteInTransaction(() => { }));
        Assert.That(manager.Undo(), Is.False);
        Assert.That(manager.Redo(), Is.False);
        for (int index = 0; index < entries.Length; index++)
        {
            Assert.That(manager.WouldJumpToMove(index), Is.False);
            Assert.That(manager.JumpTo(index), Is.False);
        }
        Assert.That(_root.Value, Is.EqualTo(survivingValue));
        Assert.That(manager.Entries, Is.EqualTo(entries));

        CreateValueOperation(manager, 10, survivingValue);
        Assert.DoesNotThrow(() => manager.Commit("New edit"));
        Assert.That(states[^1], Is.EqualTo(new HistoryState(true, false, boundary + 1, 0)));
        Assert.That(manager.Entries.Take(boundary + 1), Is.EqualTo(entries.Take(boundary + 1)));
        Assert.That(manager.WouldJumpToMove(0), Is.False);
        Assert.That(manager.JumpTo(0), Is.False, "An unreachable jump must not undo even the safe new edit.");
        Assert.That(_root.Value, Is.EqualTo(10));
        Assert.That(manager.Undo(), Is.True);
        Assert.That(_root.Value, Is.EqualTo(survivingValue));
        Assert.That(manager.CanUndo, Is.False);
        Assert.That(manager.Undo(), Is.False);
        Assert.That(manager.Redo(), Is.True);
        Assert.That(_root.Value, Is.EqualTo(10));

        CreateValueOperation(manager, 20, 10);
        manager.Commit("Another edit");
        Assert.That(manager.WouldJumpToMove(boundary), Is.True);
        Assert.That(manager.JumpTo(boundary), Is.True);
        Assert.That(_root.Value, Is.EqualTo(survivingValue));
        Assert.That(manager.JumpTo(boundary + 2), Is.True);
        Assert.That(_root.Value, Is.EqualTo(20));
    }

    [TestCase("Rollback")]
    [TestCase("Undo")]
    [TestCase("Redo")]
    [TestCase("JumpTo")]
    public void UnknownPendingFailure_PreservesBothStacksAndNotifies(string action)
    {
        using var manager = new HistoryManager(_sequenceGenerator);
        CreateValueOperation(manager, 1, 0);
        manager.Commit("Undo entry");
        CreateValueOperation(manager, 2, 1);
        manager.Commit("Redo entry");
        manager.Undo();
        HistoryEntry[] entries = manager.GetEntriesSnapshot();
        HistoryTransaction undo = manager.PeekUndo()!;
        HistoryTransaction redo = manager.PeekRedo()!;
        manager.Record(() => _root.Value++, () => { _root.Value--; throw new IOException("partial rollback"); });
        _root.Value++;

        var states = new List<HistoryState>();
        using var subscription = manager.StateChanged.Subscribe(states.Add);
        Assert.Throws<HistoryReplayException>(() =>
        {
            switch (action)
            {
                case "Rollback": manager.Rollback(); break;
                case "Undo": manager.Undo(); break;
                case "Redo": manager.Redo(); break;
                case "JumpTo": manager.JumpTo(0); break;
            }
        });
        using (Assert.EnterMultipleScope())
        {
            Assert.That(_root.Value, Is.EqualTo(1));
            Assert.That(manager.UndoCount, Is.EqualTo(1));
            Assert.That(manager.RedoCount, Is.EqualTo(1));
            Assert.That(manager.PeekUndo(), Is.SameAs(undo));
            Assert.That(manager.PeekRedo(), Is.SameAs(redo));
            Assert.That(manager.HasPendingOperations, Is.False);
            Assert.That(manager.Entries, Is.EqualTo(entries));
            Assert.That(states, Is.EqualTo(new[] { new HistoryState(false, false, 1, 1) }));
        }
        Assert.That(manager.Undo(), Is.False);
        Assert.That(manager.Redo(), Is.False);
        Assert.That(manager.JumpTo(0), Is.False);
        Assert.That(manager.JumpTo(2), Is.False);

        CreateValueOperation(manager, 10, 1);
        Assert.DoesNotThrow(() => manager.Commit("New edit"));
        Assert.That(manager.Undo(), Is.True);
        Assert.That(_root.Value, Is.EqualTo(1));
        Assert.That(manager.Undo(), Is.False);
        Assert.That(manager.Redo(), Is.True);
        Assert.That(_root.Value, Is.EqualTo(10));
    }

    [Test]
    public void UnknownFailure_BlockedJumpDoesNotDiscardPendingEdit()
    {
        using var manager = new HistoryManager(_sequenceGenerator);
        manager.Record(() => { }, () => throw new IOException("unknown undo failure"));
        manager.Commit("unsafe operation");
        Assert.Throws<HistoryReplayException>(() => manager.Undo());

        CreateValueOperation(manager, 10, 0);
        Assert.That(manager.WouldJumpToMove(0), Is.False);
        Assert.That(manager.JumpTo(0), Is.False);
        Assert.That(manager.HasPendingOperations, Is.True);
        Assert.That(_root.Value, Is.EqualTo(10));
        manager.Commit("Pending edit");
        Assert.That(manager.Undo(), Is.True);
        Assert.That(_root.Value, Is.Zero);
        Assert.That(manager.Undo(), Is.False);
    }

    [Test]
    public void UnknownFailure_SecondFailureAdvancesBoundaryAndExplicitClearResetsIt()
    {
        using var manager = new HistoryManager(_sequenceGenerator);
        for (int i = 0; i < 2; i++)
        {
            manager.Record(() => { }, () => throw new IOException("unknown undo failure"));
            manager.Commit("unsafe operation");
            Assert.Throws<HistoryReplayException>(() => manager.Undo());
            Assert.That(manager.CurrentIndex, Is.EqualTo(i + 1));
            Assert.That(manager.Entries, Has.Count.EqualTo(i + 2));
            Assert.That(manager.Undo(), Is.False);
        }

        CreateValueOperation(manager, 10, 0);
        manager.Commit("New edit");
        Assert.That(manager.JumpTo(1), Is.False);
        Assert.That(manager.JumpTo(2), Is.True);
        Assert.That(_root.Value, Is.Zero);
        manager.Clear();
        Assert.That(manager.Entries.Single().IsInitial, Is.True);
        Assert.That(manager.CurrentIndex, Is.Zero);
        CreateValueOperation(manager, 20, 0);
        manager.Commit("Edit after clear");
        Assert.That(manager.Undo(), Is.True);
        Assert.That(_root.Value, Is.Zero);
        Assert.That(manager.Redo(), Is.True);
        Assert.That(_root.Value, Is.EqualTo(20));
    }

    [Test]
    public void AtomicUndoFailureKeepsHistory()
    {
        using var manager = new HistoryManager(_sequenceGenerator);
        manager.Record(new AtomicOperation(() => { }, () => throw new InvalidOperationException("probe"))
        {
            SequenceNumber = _sequenceGenerator.GetNext(),
        });
        manager.Commit("probe");
        Assert.Throws<InvalidOperationException>(() => manager.Undo());
        Assert.That(manager.UndoCount, Is.EqualTo(1), "Failed undo must retain the transaction");
    }

    [Test]
    public void AtomicRedoFailureKeepsHistory()
    {
        using var manager = new HistoryManager(_sequenceGenerator);
        manager.Record(new AtomicOperation(() => throw new InvalidOperationException("probe"), () => { })
        {
            SequenceNumber = _sequenceGenerator.GetNext(),
        });
        manager.Commit("probe");
        manager.Undo();
        Assert.Throws<InvalidOperationException>(() => manager.Redo());
        Assert.That(manager.RedoCount, Is.EqualTo(1), "Failed redo must retain the transaction");
    }

    [Test]
    public void PartialAtomicUndoFailureNotifiesAndKeepsTheEntry()
    {
        using var manager = new HistoryManager(_sequenceGenerator);
        int value = 2;
        manager.Record(new AtomicOperation(() => { }, () => throw new InvalidOperationException("failure"))
        {
            SequenceNumber = _sequenceGenerator.GetNext(),
        });
        manager.Record(() => value = 2, () => value = 1);
        manager.Commit("partial");
        HistoryState? observed = null;
        using var subscription = manager.StateChanged.Subscribe(state => observed = state);
        Assert.Throws<InvalidOperationException>(() => manager.Undo());
        Assert.Multiple(() =>
        {
            Assert.That(value, Is.EqualTo(1));
            Assert.That(manager.UndoCount, Is.EqualTo(1));
            Assert.That(manager.RedoCount, Is.Zero);
            Assert.That(manager.Entries.Count, Is.EqualTo(2));
            Assert.That(observed?.UndoCount, Is.EqualTo(1));
        });
    }

    private TestCoreObject _root = null!;
    private OperationSequenceGenerator _sequenceGenerator = null!;

    [SetUp]
    public void Setup()
    {
        _root = new TestCoreObject();
        _sequenceGenerator = new OperationSequenceGenerator();
    }

    [Test]
    public void Constructor_ShouldInitializeWithCorrectDefaults()
    {
        using var manager = new HistoryManager(_sequenceGenerator);

        Assert.Multiple(() =>
        {
            Assert.That(manager.CanUndo, Is.False);
            Assert.That(manager.CanRedo, Is.False);
            Assert.That(manager.UndoCount, Is.EqualTo(0));
            Assert.That(manager.RedoCount, Is.EqualTo(0));
        });
    }

    [Test]
    public void Constructor_ShouldThrowArgumentNullException_WhenSequenceGeneratorIsNull()
    {
        Assert.Throws<ArgumentNullException>(() => new HistoryManager(null!));
    }

    [Test]
    public void Record_ShouldThrowArgumentNullException_WhenOperationIsNull()
    {
        using var manager = new HistoryManager(_sequenceGenerator);

        Assert.Throws<ArgumentNullException>(() => manager.Record((ChangeOperation)null!));
    }

    [Test]
    public void Commit_ShouldPushCurrentTransactionToUndoStack()
    {
        using var manager = new HistoryManager(_sequenceGenerator);
        var operation = CreateTestOperation();

        manager.Record(operation);
        manager.Commit("Test Operation");

        Assert.Multiple(() =>
        {
            Assert.That(manager.CanUndo, Is.True);
            Assert.That(manager.CanRedo, Is.False);
            Assert.That(manager.UndoCount, Is.EqualTo(1));
            Assert.That(manager.PeekUndo()?.DisplayName, Is.EqualTo("Test Operation"));
        });
    }

    [Test]
    public void Commit_ShouldNotPushEmptyTransaction()
    {
        using var manager = new HistoryManager(_sequenceGenerator);

        manager.Commit("Empty");

        Assert.Multiple(() =>
        {
            Assert.That(manager.CanUndo, Is.False);
            Assert.That(manager.UndoCount, Is.EqualTo(0));
        });
    }

    [Test]
    public void Commit_ShouldClearRedoStack()
    {
        using var manager = new HistoryManager(_sequenceGenerator);
        manager.Record(CreateTestOperation());
        manager.Commit("First");
        manager.Undo();
        Assert.That(manager.CanRedo, Is.True);

        manager.Record(CreateTestOperation());
        manager.Commit("Second");

        Assert.That(manager.CanRedo, Is.False);
    }

    [Test]
    public void Rollback_ShouldRevertCurrentTransaction()
    {
        using var manager = new HistoryManager(_sequenceGenerator);
        _root.Value = 0;

        var operation = CustomOperation.Create(
            () => _root.Value = 100,
            () => _root.Value = 0,
            _sequenceGenerator);

        manager.Record(operation);
        operation.Apply();
        Assert.That(_root.Value, Is.EqualTo(100));

        manager.Rollback();

        Assert.Multiple(() =>
        {
            Assert.That(_root.Value, Is.EqualTo(0));
            Assert.That(manager.CanUndo, Is.False);
        });
    }

    [Test]
    public void Rollback_WhenRevertFails_RetainsThePendingTransactionForRetry()
    {
        using var manager = new HistoryManager(_sequenceGenerator);
        bool failFirstRevert = true;
        var operation = new AtomicOperation(
            () => _root.Value = 100,
            () =>
            {
                if (failFirstRevert)
                {
                    failFirstRevert = false;
                    throw new InvalidOperationException("Injected revert failure");
                }
                _root.Value = 0;
            })
        { SequenceNumber = _sequenceGenerator.GetNext() };
        operation.Apply();
        manager.Record(operation);

        Assert.Throws<InvalidOperationException>(() => manager.Rollback());
        using (Assert.EnterMultipleScope())
        {
            Assert.That(_root.Value, Is.EqualTo(100));
            Assert.That(manager.HasPendingOperations, Is.True);
        }

        Assert.DoesNotThrow(() => manager.Rollback());
        using (Assert.EnterMultipleScope())
        {
            Assert.That(_root.Value, Is.Zero);
            Assert.That(manager.HasPendingOperations, Is.False);
        }
    }

    [TestCase(false)]
    [TestCase(true)]
    public void HistoryMove_WithUncommittedOperations_RevertsOnlyThoseOperations(bool redo)
    {
        using var manager = new HistoryManager(_sequenceGenerator);
        CreateValueOperation(manager, 1, 0);
        manager.Commit("Undo entry");
        CreateValueOperation(manager, 2, 1);
        manager.Commit("Redo entry");
        manager.Undo();
        HistoryTransaction undo = manager.PeekUndo()!;
        HistoryTransaction next = manager.PeekRedo()!;
        CreateValueOperation(manager, 10, 1);
        var states = new List<HistoryState>();
        using var subscription = manager.StateChanged.Subscribe(states.Add);

        bool moved = redo ? manager.Redo() : manager.Undo();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(moved, Is.True);
            Assert.That(_root.Value, Is.EqualTo(1));
            Assert.That(manager.HasPendingOperations, Is.False);
            Assert.That(manager.PeekUndo(), Is.SameAs(undo));
            Assert.That(manager.PeekRedo(), Is.SameAs(next));
            Assert.That(states, Is.EqualTo(new[] { new HistoryState(true, true, 1, 1) }));
        }

        Assert.That(redo ? manager.Redo() : manager.Undo(), Is.True);
        Assert.That(_root.Value, Is.EqualTo(redo ? 2 : 0));
    }

    [Test]
    public void Undo_ShouldRevertLastCommittedTransaction()
    {
        using var manager = new HistoryManager(_sequenceGenerator);
        _root.Value = 0;

        var operation = CustomOperation.Create(
            () => _root.Value = 100,
            () => _root.Value = 0,
            _sequenceGenerator);

        operation.Apply();
        manager.Record(operation);
        manager.Commit("Set Value");

        var result = manager.Undo();

        Assert.Multiple(() =>
        {
            Assert.That(result, Is.True);
            Assert.That(_root.Value, Is.EqualTo(0));
            Assert.That(manager.CanUndo, Is.False);
            Assert.That(manager.CanRedo, Is.True);
        });
    }

    [Test]
    public void Undo_ShouldReturnFalse_WhenNoUndoAvailable()
    {
        using var manager = new HistoryManager(_sequenceGenerator);

        var result = manager.Undo();

        Assert.That(result, Is.False);
    }

    [Test]
    public void Redo_ShouldReapplyLastUndoneTransaction()
    {
        using var manager = new HistoryManager(_sequenceGenerator);
        _root.Value = 0;

        var operation = CustomOperation.Create(
            () => _root.Value = 100,
            () => _root.Value = 0,
            _sequenceGenerator);

        operation.Apply();
        manager.Record(operation);
        manager.Commit("Set Value");
        manager.Undo();

        var result = manager.Redo();

        Assert.Multiple(() =>
        {
            Assert.That(result, Is.True);
            Assert.That(_root.Value, Is.EqualTo(100));
            Assert.That(manager.CanUndo, Is.True);
            Assert.That(manager.CanRedo, Is.False);
        });
    }

    [Test]
    public void Redo_ShouldReturnFalse_WhenNoRedoAvailable()
    {
        using var manager = new HistoryManager(_sequenceGenerator);

        var result = manager.Redo();

        Assert.That(result, Is.False);
    }

    [Test]
    public void Clear_ShouldRemoveAllHistory()
    {
        using var manager = new HistoryManager(_sequenceGenerator);
        manager.Record(CreateTestOperation());
        manager.Commit("First");
        manager.Record(CreateTestOperation());
        manager.Commit("Second");
        manager.Undo();

        manager.Clear();

        Assert.Multiple(() =>
        {
            Assert.That(manager.CanUndo, Is.False);
            Assert.That(manager.CanRedo, Is.False);
            Assert.That(manager.UndoCount, Is.EqualTo(0));
            Assert.That(manager.RedoCount, Is.EqualTo(0));
        });
    }

    [Test]
    public void PeekUndo_ShouldReturnLastTransaction()
    {
        using var manager = new HistoryManager(_sequenceGenerator);
        manager.Record(CreateTestOperation());
        manager.Commit("First");
        manager.Record(CreateTestOperation());
        manager.Commit("Second");

        var transaction = manager.PeekUndo();

        Assert.That(transaction?.DisplayName, Is.EqualTo("Second"));
    }

    [Test]
    public void PeekUndo_ShouldReturnNull_WhenNoUndoAvailable()
    {
        using var manager = new HistoryManager(_sequenceGenerator);

        var transaction = manager.PeekUndo();

        Assert.That(transaction, Is.Null);
    }

    [Test]
    public void PeekRedo_ShouldReturnLastUndoneTransaction()
    {
        using var manager = new HistoryManager(_sequenceGenerator);
        manager.Record(CreateTestOperation());
        manager.Commit("First");
        manager.Undo();

        var transaction = manager.PeekRedo();

        Assert.That(transaction?.DisplayName, Is.EqualTo("First"));
    }

    [Test]
    public void PeekRedo_ShouldReturnNull_WhenNoRedoAvailable()
    {
        using var manager = new HistoryManager(_sequenceGenerator);

        var transaction = manager.PeekRedo();

        Assert.That(transaction, Is.Null);
    }

    [Test]
    public void ExecuteInTransaction_ShouldCommitOnSuccess()
    {
        using var manager = new HistoryManager(_sequenceGenerator);
        _root.Value = 0;

        manager.ExecuteInTransaction(() =>
        {
            var operation = CustomOperation.Create(
                () => _root.Value = 100,
                () => _root.Value = 0,
                _sequenceGenerator);
            operation.Apply();
            manager.Record(operation);
        }, "Transaction");

        Assert.Multiple(() =>
        {
            Assert.That(manager.CanUndo, Is.True);
            Assert.That(manager.PeekUndo()?.DisplayName, Is.EqualTo("Transaction"));
        });
    }

    [Test]
    public void ExecuteInTransaction_ShouldRollbackOnException()
    {
        using var manager = new HistoryManager(_sequenceGenerator);
        _root.Value = 0;

        Assert.Throws<InvalidOperationException>(() =>
        {
            manager.ExecuteInTransaction(() =>
            {
                var operation = CustomOperation.Create(
                    () => _root.Value = 100,
                    () => _root.Value = 0,
                    _sequenceGenerator);
                operation.Apply();
                manager.Record(operation);
                throw new InvalidOperationException("Test exception");
            }, "Transaction");
        });

        Assert.Multiple(() =>
        {
            Assert.That(_root.Value, Is.EqualTo(0));
            Assert.That(manager.CanUndo, Is.False);
        });
    }

    [Test]
    public void ExecuteInTransaction_CommitsPendingOperationsSeparately()
    {
        using var manager = new HistoryManager(_sequenceGenerator);
        CreateValueOperation(manager, targetValue: 1, previousValue: 0);

        manager.ExecuteInTransaction(
            () => CreateValueOperation(
                manager,
                targetValue: 2,
                previousValue: 1),
            "Isolated");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(_root.Value, Is.EqualTo(2));
            Assert.That(manager.UndoCount, Is.EqualTo(2));
            Assert.That(manager.PeekUndo()?.DisplayName, Is.EqualTo("Isolated"));
            Assert.That(manager.HasPendingOperations, Is.False);
        }

        Assert.That(manager.Undo(), Is.True);
        Assert.That(_root.Value, Is.EqualTo(1));
        Assert.That(manager.Undo(), Is.True);
        Assert.That(_root.Value, Is.Zero);
    }

    [Test]
    public void ExecuteInTransaction_RollsBackOnlyItsOwnFailedOperations()
    {
        using var manager = new HistoryManager(_sequenceGenerator);
        CreateValueOperation(manager, targetValue: 1, previousValue: 0);

        Assert.Throws<InvalidOperationException>(() => manager.ExecuteInTransaction(() =>
        {
            CreateValueOperation(
                manager,
                targetValue: 2,
                previousValue: 1);
            throw new InvalidOperationException("isolated mutation failed");
        }, "Isolated"));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(_root.Value, Is.EqualTo(1));
            Assert.That(manager.UndoCount, Is.EqualTo(1));
            Assert.That(manager.HasPendingOperations, Is.False);
        }
        Assert.That(manager.Undo(), Is.True);
        Assert.That(_root.Value, Is.Zero);
    }

    [Test]
    public async Task ExecuteInTransaction_QueuesConcurrentRecordsForTheNextTransaction()
    {
        using var manager = new HistoryManager(_sequenceGenerator);
        using var isolatedEntered = new ManualResetEventSlim();
        using var releaseIsolated = new ManualResetEventSlim();
        using var concurrentStarted = new ManualResetEventSlim();
        using var concurrentReturned = new ManualResetEventSlim();
        Task isolated = Task.Run(() => manager.ExecuteInTransaction(() =>
        {
            manager.Record(CreateTestOperation());
            isolatedEntered.Set();
            if (!releaseIsolated.Wait(TimeSpan.FromSeconds(5)))
                throw new TimeoutException("The isolated transaction was not released.");
        }, "Isolated"));

        Assert.That(isolatedEntered.Wait(TimeSpan.FromSeconds(5)), Is.True);
        Task concurrent = Task.Run(() =>
        {
            concurrentStarted.Set();
            manager.Record(CreateTestOperation());
            concurrentReturned.Set();
        });
        try
        {
            Assert.That(concurrentStarted.Wait(TimeSpan.FromSeconds(5)), Is.True);
            Assert.That(concurrentReturned.Wait(TimeSpan.FromMilliseconds(200)), Is.False);
        }
        finally
        {
            releaseIsolated.Set();
        }

        await Task.WhenAll(isolated, concurrent).WaitAsync(TimeSpan.FromSeconds(5));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(manager.UndoCount, Is.EqualTo(1));
            Assert.That(manager.HasPendingOperations, Is.True);
        }
        manager.Commit("Concurrent");
        Assert.That(manager.UndoCount, Is.EqualTo(2));
    }

    [TestCase(true)]
    [TestCase(false)]
    public void ExecuteInTransaction_RejectsReentrantTransactionControl(bool commit)
    {
        using var manager = new HistoryManager(_sequenceGenerator);

        Assert.Throws<InvalidOperationException>(() => manager.ExecuteInTransaction(() =>
        {
            CreateValueOperation(
                manager,
                targetValue: 1,
                previousValue: 0);
            if (commit)
                manager.Commit("Nested");
            else
                manager.Rollback();
        }, "Isolated"));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(_root.Value, Is.Zero);
            Assert.That(manager.UndoCount, Is.Zero);
            Assert.That(manager.HasPendingOperations, Is.False);
        }
    }

    [Test]
    public void ExecuteInTransaction_ContainsPostCommitStateObserverFailure()
    {
        using var manager = new HistoryManager(_sequenceGenerator);
        using IDisposable subscription = manager.StateChanged.Subscribe(_ =>
            throw new InvalidOperationException("observer failed"));
        HistoryState? laterState = null;
        using IDisposable laterSubscription = manager.StateChanged.Subscribe(state =>
            laterState = state);

        Assert.DoesNotThrow(() => manager.ExecuteInTransaction(
            () => CreateValueOperation(
                manager,
                targetValue: 1,
                previousValue: 0),
            "Isolated"));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(_root.Value, Is.EqualTo(1));
            Assert.That(manager.UndoCount, Is.EqualTo(1));
            Assert.That(manager.HasPendingOperations, Is.False);
            Assert.That(laterState?.UndoCount, Is.EqualTo(1));
        }
    }

    [Test]
    public void ExecuteInTransaction_DetachesAFailedRollbackTransaction()
    {
        using var manager = new HistoryManager(_sequenceGenerator);
        var operation = CustomOperation.Create(
            () => _root.Value = 1,
            () => throw new InvalidOperationException("revert failed"),
            _sequenceGenerator);

        AggregateException? exception = Assert.Throws<AggregateException>(() =>
            manager.ExecuteInTransaction(() =>
            {
                operation.Apply();
                manager.Record(operation);
                throw new InvalidOperationException("mutation failed");
            }, "Isolated"));

        Assert.Multiple(() =>
        {
            Assert.That(
                exception!.InnerExceptions.Select(item => item.Message),
                Is.EqualTo(new[] { "mutation failed", "revert failed" }));
            Assert.That(manager.UndoCount, Is.Zero);
            Assert.That(manager.HasPendingOperations, Is.False);
        });

        manager.Record(CreateTestOperation());
        manager.Commit("After failure");
        Assert.That(manager.UndoCount, Is.EqualTo(1));
    }

    [TestCase(ChangeOperationFailureState.Unknown)]
    [TestCase(ChangeOperationFailureState.Unchanged)]
    [TestCase(ChangeOperationFailureState.Completed)]
    public void ExecuteInTransaction_FailedRollbackRestrictsReplayUnlessCompleted(ChangeOperationFailureState failureState)
    {
        using var manager = new HistoryManager(_sequenceGenerator);
        CreateValueOperation(manager, 1, 0);
        manager.Commit("Undo entry");
        CreateValueOperation(manager, 2, 1);
        manager.Commit("Redo entry");
        manager.Undo();
        HistoryEntry[] entries = manager.GetEntriesSnapshot();
        HistoryTransaction undo = manager.PeekUndo()!;
        HistoryTransaction redo = manager.PeekRedo()!;
        var states = new List<HistoryState>();
        using var subscription = manager.StateChanged.Subscribe(states.Add);
        var actionFailure = new IOException("action failed");
        var rollbackFailure = new IOException("rollback failed");
        int otherValue = 0;

        var exception = Assert.Throws<AggregateException>(() => manager.ExecuteInTransaction(() =>
        {
            otherValue = 1;
            manager.Record(() => otherValue = 1, () => otherValue = 0);
            _root.Value = 5;
            manager.Record(new FailingRollbackOperation(() =>
            {
                if (failureState == ChangeOperationFailureState.Unknown)
                    _root.Value = 4;
                else if (failureState == ChangeOperationFailureState.Completed)
                    _root.Value = 1;
                throw rollbackFailure;
            }, failureState)
            { SequenceNumber = _sequenceGenerator.GetNext() });
            throw actionFailure;
        }));

        bool completed = failureState == ChangeOperationFailureState.Completed;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(exception!.InnerExceptions, Is.EqualTo(new[] { actionFailure, rollbackFailure }));
            Assert.That(otherValue, Is.Zero, "Best-effort rollback must continue after a failed operation.");
            Assert.That(manager.HasPendingOperations, Is.False);
            Assert.That(manager.Entries, Is.EqualTo(entries));
            Assert.That(manager.PeekUndo(), Is.SameAs(undo));
            Assert.That(manager.PeekRedo(), Is.SameAs(redo));
            Assert.That(manager.CanUndo, Is.EqualTo(completed));
            Assert.That(manager.CanRedo, Is.EqualTo(completed));
        }

        if (completed)
        {
            Assert.That(_root.Value, Is.EqualTo(1));
            Assert.That(manager.Undo(), Is.True);
            Assert.That(_root.Value, Is.Zero);
            Assert.That(manager.Redo(), Is.True);
            Assert.That(_root.Value, Is.EqualTo(1));
            return;
        }

        Assert.That(states, Is.EqualTo(new[] { new HistoryState(false, false, 1, 1) }));
        Assert.That(manager.Undo(), Is.False);
        Assert.That(manager.Redo(), Is.False);
        Assert.That(manager.JumpTo(0), Is.False);
        Assert.That(manager.JumpTo(2), Is.False);
        int survivingValue = failureState == ChangeOperationFailureState.Unknown ? 4 : 5;
        Assert.That(_root.Value, Is.EqualTo(survivingValue));
        CreateValueOperation(manager, 10, survivingValue);
        manager.Commit("New edit");
        Assert.That(manager.Undo(), Is.True);
        Assert.That(_root.Value, Is.EqualTo(survivingValue));
        Assert.That(manager.Undo(), Is.False);
        Assert.That(manager.Redo(), Is.True);
        Assert.That(_root.Value, Is.EqualTo(10));
    }

    private sealed class FailingRollbackOperation(Action revert, ChangeOperationFailureState failureState) : ChangeOperation
    {
        public override ChangeOperationFailureState FailureState => failureState;

        public override void Apply() => throw new NotSupportedException();

        public override void Revert() => revert();
    }

    // Leaves the state unchanged whenever its delegates throw, so history may retry it.
    private sealed class AtomicOperation(Action apply, Action revert) : ChangeOperation
    {
        public override ChangeOperationFailureState FailureState => ChangeOperationFailureState.Unchanged;

        public override void Apply() => apply();

        public override void Revert() => revert();
    }

    [Test]
    public void ExecuteInTransaction_ContainsHistoryEntryObserverFailure()
    {
        using var manager = new HistoryManager(_sequenceGenerator);
        int laterSubscriberNotifications = 0;
        INotifyCollectionChanged entries = manager.Entries;
        NotifyCollectionChangedEventHandler handler = (_, _) =>
            throw new InvalidOperationException("entry observer failed");
        entries.CollectionChanged += handler;
        IDisposable throwingSubscription = manager.SubscribeEntries((_, _) =>
            throw new InvalidOperationException("managed entry observer failed")).Subscription;
        IDisposable laterSubscription = manager.SubscribeEntries((_, _) =>
            laterSubscriberNotifications++).Subscription;
        try
        {
            Assert.DoesNotThrow(() => manager.ExecuteInTransaction(
                () => CreateValueOperation(
                    manager,
                    targetValue: 1,
                    previousValue: 0),
                "Isolated"));
        }
        finally
        {
            laterSubscription.Dispose();
            throwingSubscription.Dispose();
            entries.CollectionChanged -= handler;
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(_root.Value, Is.EqualTo(1));
            Assert.That(manager.UndoCount, Is.EqualTo(1));
            Assert.That(manager.Entries, Has.Count.EqualTo(2));
            Assert.That(manager.HasPendingOperations, Is.False);
            Assert.That(laterSubscriberNotifications, Is.EqualTo(1));
        }
    }

    [Test]
    public void Commit_RejectsDirectHistoryControlReentrancyBeforeManagedPublication()
    {
        using var manager = new HistoryManager(_sequenceGenerator);
        var mirroredEntries = manager.GetEntriesSnapshot().ToList();
        using IDisposable managedSubscription = manager.SubscribeEntries((_, args) =>
        {
            if (args.Action == NotifyCollectionChangedAction.Add && args.NewItems is not null)
            {
                mirroredEntries.Insert(
                    args.NewStartingIndex,
                    (HistoryEntry)args.NewItems[0]!);
            }
        }).Subscription;
        int reentrantAttempts = 0;
        INotifyCollectionChanged entries = manager.Entries;
        NotifyCollectionChangedEventHandler directHandler = (_, args) =>
        {
            if (args.Action == NotifyCollectionChangedAction.Add)
            {
                reentrantAttempts++;
                manager.Clear();
            }
        };
        entries.CollectionChanged += directHandler;
        try
        {
            manager.Record(CreateTestOperation());
            Assert.DoesNotThrow(() => manager.Commit("Commit"));
        }
        finally
        {
            entries.CollectionChanged -= directHandler;
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(reentrantAttempts, Is.EqualTo(1));
            Assert.That(manager.UndoCount, Is.EqualTo(1));
            Assert.That(manager.Entries, Has.Count.EqualTo(2));
            Assert.That(
                mirroredEntries.Select(entry => entry.TransactionId),
                Is.EqualTo(manager.Entries.Select(entry => entry.TransactionId)));
        }
    }

    [Test]
    public void Commit_DoesNotReplayAddToManagedSubscriberCreatedDuringDirectPublication()
    {
        using var manager = new HistoryManager(_sequenceGenerator);
        List<HistoryEntry>? lateMirror = null;
        IDisposable? lateSubscription = null;
        INotifyCollectionChanged entries = manager.Entries;
        NotifyCollectionChangedEventHandler directHandler = (_, args) =>
        {
            if (args.Action != NotifyCollectionChangedAction.Add || lateSubscription is not null)
                return;

            var subscriptionResult = manager.SubscribeEntries((_, change) =>
            {
                if (change.Action == NotifyCollectionChangedAction.Add && change.NewItems is not null)
                {
                    lateMirror!.Insert(
                        change.NewStartingIndex,
                        (HistoryEntry)change.NewItems[0]!);
                }
            });
            lateSubscription = subscriptionResult.Subscription;
            lateMirror = subscriptionResult.InitialSnapshot.ToList();
        };
        entries.CollectionChanged += directHandler;
        try
        {
            manager.Record(CreateTestOperation());
            manager.Commit("Commit");
        }
        finally
        {
            entries.CollectionChanged -= directHandler;
            lateSubscription?.Dispose();
        }

        Assert.That(lateMirror, Is.Not.Null);
        Assert.That(
            lateMirror!.Select(entry => entry.TransactionId),
            Is.EqualTo(manager.Entries.Select(entry => entry.TransactionId)));
    }

    [Test]
    public void ExecuteInTransaction_GuardsPendingEntryPublication()
    {
        using var manager = new HistoryManager(_sequenceGenerator);
        CreateValueOperation(manager, targetValue: 1, previousValue: 0);
        int reentrantAttempts = 0;
        INotifyCollectionChanged entries = manager.Entries;
        NotifyCollectionChangedEventHandler handler = (_, args) =>
        {
            if (args.Action == NotifyCollectionChangedAction.Add)
            {
                reentrantAttempts++;
                manager.Rollback();
            }
        };
        entries.CollectionChanged += handler;
        try
        {
            Assert.DoesNotThrow(() => manager.ExecuteInTransaction(
                () => CreateValueOperation(
                    manager,
                    targetValue: 2,
                    previousValue: 1),
                "Isolated"));
        }
        finally
        {
            entries.CollectionChanged -= handler;
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(reentrantAttempts, Is.EqualTo(2));
            Assert.That(_root.Value, Is.EqualTo(2));
            Assert.That(manager.UndoCount, Is.EqualTo(2));
            Assert.That(manager.Entries, Has.Count.EqualTo(3));
            Assert.That(manager.HasPendingOperations, Is.False);
        }
    }

    [TestCase(false)]
    [TestCase(true)]
    public void ExecuteInTransaction_CommitsRecordsProducedByPendingEntryPublicationWithTheCallback(
        bool useAtomicSubscription)
    {
        using var manager = new HistoryManager(_sequenceGenerator);
        CreateValueOperation(manager, targetValue: 1, previousValue: 0);
        bool injected = false;
        INotifyCollectionChanged entries = manager.Entries;
        NotifyCollectionChangedEventHandler handler = (_, args) =>
        {
            if (args.Action == NotifyCollectionChangedAction.Add && !injected)
            {
                injected = true;
                CreateValueOperation(
                    manager,
                    targetValue: 2,
                    previousValue: 1);
            }
        };
        IDisposable? subscription = null;
        if (useAtomicSubscription)
            subscription = manager.SubscribeEntries(handler).Subscription;
        else
            entries.CollectionChanged += handler;
        try
