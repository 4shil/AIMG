using Beutl.Animation;
using Beutl.Animation.Easings;
using Beutl.Collections;
using Beutl.Editor;
using Beutl.Editor.Operations;
using Beutl.Engine;
using Beutl.Engine.Expressions;
using Beutl.UnitTests.TestInfrastructure;
using static Beutl.Collections.ResetBehavior;

namespace Beutl.UnitTests.Editor;

/// <summary>Changes recorded through CoreObjectOperationObserver can be undone and redone.</summary>
public class HistoryManagerIntegrationTests
{
    private TestModel _root = null!;
    private HistoryHarness _harness = null!;
    private HistoryManager _historyManager = null!;

    [SetUp]
    public void Setup()
    {
        _root = new TestModel();
        _harness = new HistoryHarness(_root);
        _historyManager = _harness.History;
    }

    [TearDown]
    public void TearDown()
    {
        _harness.Dispose();
    }

    #region Simple Property Change Tests

    [Test]
    public void PropertyChange_ShouldBeRecorded_AndUndoable()
    {
        _root.IntValue.Value = 0;

        _root.IntValue.Value = 100;
        _historyManager.Commit("Change IntValue");

        Assert.That(_historyManager.CanUndo, Is.True);
        Assert.That(_root.IntValue.Value, Is.EqualTo(100));

        _historyManager.Undo();
        Assert.That(_root.IntValue.Value, Is.EqualTo(0));
    }

    [Test]
    public void PropertyChange_ShouldBeRedoable_AfterUndo()
    {
        _root.IntValue.Value = 0;
        _root.IntValue.Value = 100;
        _historyManager.Commit("Change IntValue");
        _historyManager.Undo();

        _historyManager.Redo();

        Assert.That(_root.IntValue.Value, Is.EqualTo(100));
    }

    [Test]
    public void StringPropertyChange_ShouldBeRecorded_AndUndoable()
    {
        // Set initial value and commit to establish baseline
        _root.StringValue.Value = "Initial";
        _historyManager.Commit("Set initial");

        _root.StringValue.Value = "Modified";
        _historyManager.Commit("Change StringValue");

        Assert.That(_historyManager.CanUndo, Is.True);
        Assert.That(_root.StringValue.Value, Is.EqualTo("Modified"));

        _historyManager.Undo();
        Assert.That(_root.StringValue.Value, Is.EqualTo("Initial"));
    }

    [Test]
    public void NullablePropertyChange_ShouldBeRecorded_AndUndoable()
    {
        _root.NullableValue.Value = null;

        _root.NullableValue.Value = 42;
        _historyManager.Commit("Set NullableValue");

        Assert.That(_root.NullableValue.Value, Is.EqualTo(42));

        _historyManager.Undo();
        Assert.That(_root.NullableValue.Value, Is.Null);
    }

    #endregion

    #region Multiple Property Changes in Single Transaction

    [Test]
    public void MultiplePropertyChanges_InSingleTransaction_ShouldBeUndoneAtOnce()
    {
        // Set initial values and commit
        _root.IntValue.Value = 0;
        _root.StringValue.Value = "Initial";
        _root.DoubleValue.Value = 0.0;
        _historyManager.Commit("Set initial values");

        _root.IntValue.Value = 100;
        _root.StringValue.Value = "Modified";
        _root.DoubleValue.Value = 3.14;
        _historyManager.Commit("Multiple changes");

        Assert.That(_historyManager.UndoCount, Is.EqualTo(2));

        _historyManager.Undo();
        Assert.Multiple(() =>
        {
            Assert.That(_root.IntValue.Value, Is.EqualTo(0));
            Assert.That(_root.StringValue.Value, Is.EqualTo("Initial"));
            Assert.That(_root.DoubleValue.Value, Is.EqualTo(0.0));
        });
    }

    [Test]
    public void MultipleTransactions_ShouldBeUndoneIndividually()
    {
        _root.IntValue.Value = 0;

        _root.IntValue.Value = 10;
        _historyManager.Commit("First");

        _root.IntValue.Value = 20;
        _historyManager.Commit("Second");

        _root.IntValue.Value = 30;
        _historyManager.Commit("Third");

        Assert.That(_historyManager.UndoCount, Is.EqualTo(3));
        Assert.That(_root.IntValue.Value, Is.EqualTo(30));

        _historyManager.Undo();
        Assert.That(_root.IntValue.Value, Is.EqualTo(20));

        _historyManager.Undo();
        Assert.That(_root.IntValue.Value, Is.EqualTo(10));

        _historyManager.Undo();
        Assert.That(_root.IntValue.Value, Is.EqualTo(0));
    }

    #endregion

    #region Nested Object Property Changes

    [Test]
    public void NestedObjectPropertyChange_ShouldBeRecorded()
    {
        var nested = new TestNestedModel { NestedIntValue = { Value = 0 } };
        _root.NestedObject.Value = nested;
        _historyManager.Commit("Set nested object");

        nested.NestedIntValue.Value = 999;
        _historyManager.Commit("Change nested property");

        Assert.That(_historyManager.UndoCount, Is.EqualTo(2));
        Assert.That(nested.NestedIntValue.Value, Is.EqualTo(999));

        _historyManager.Undo();
        Assert.That(nested.NestedIntValue.Value, Is.EqualTo(0));
    }

    [Test]
    public void NestedObjectReplacement_ShouldBeRecorded()
    {
        var nested1 = new TestNestedModel { NestedIntValue = { Value = 100 } };
        var nested2 = new TestNestedModel { NestedIntValue = { Value = 200 } };
        _root.NestedObject.Value = nested1;
        _historyManager.Commit("Set first nested");

        _root.NestedObject.Value = nested2;
        _historyManager.Commit("Replace nested");

        Assert.That(_root.NestedObject.Value, Is.EqualTo(nested2));
        Assert.That(_root.NestedObject.Value!.NestedIntValue.Value, Is.EqualTo(200));

        _historyManager.Undo();
        Assert.That(_root.NestedObject.Value, Is.EqualTo(nested1));
        Assert.That(_root.NestedObject.Value!.NestedIntValue.Value, Is.EqualTo(100));
    }

    #endregion

    #region Rollback Tests

    [Test]
    public void Rollback_ShouldRevertUncommittedChanges()
    {
        _root.IntValue.Value = 0;

        _root.IntValue.Value = 100;
        _historyManager.Rollback();

        Assert.That(_root.IntValue.Value, Is.EqualTo(0));
        Assert.That(_historyManager.CanUndo, Is.False);
    }

    [Test]
    public void Rollback_ShouldNotAffectCommittedChanges()
    {
        _root.IntValue.Value = 0;
        _root.IntValue.Value = 50;
        _historyManager.Commit("First change");

        _root.IntValue.Value = 100;
        _historyManager.Rollback();

        Assert.That(_root.IntValue.Value, Is.EqualTo(50));
        Assert.That(_historyManager.CanUndo, Is.True);
    }

    #endregion

    #region ExecuteInTransaction Tests

    [Test]
    public void ExecuteInTransaction_ShouldRecordAllChanges()
    {
        // Set initial values
        _root.IntValue.Value = 0;
        _root.StringValue.Value = "Initial";
        _historyManager.Commit("Set initial");

        _historyManager.ExecuteInTransaction(() =>
        {
            _root.IntValue.Value = 100;
            _root.StringValue.Value = "Modified";
        }, "Transaction");

        Assert.Multiple(() =>
        {
            Assert.That(_root.IntValue.Value, Is.EqualTo(100));
            Assert.That(_root.StringValue.Value, Is.EqualTo("Modified"));
            Assert.That(_historyManager.UndoCount, Is.EqualTo(2));
        });

        _historyManager.Undo();
        Assert.Multiple(() =>
        {
            Assert.That(_root.IntValue.Value, Is.EqualTo(0));
            Assert.That(_root.StringValue.Value, Is.EqualTo("Initial"));
        });
    }

    [Test]
    public void ExecuteInTransaction_ShouldRollbackOnException()
    {
        _root.IntValue.Value = 0;

        Assert.Throws<InvalidOperationException>(() =>
        {
            _historyManager.ExecuteInTransaction(() =>
            {
                _root.IntValue.Value = 100;
                throw new InvalidOperationException("Test exception");
            }, "Transaction");
        });

        Assert.That(_root.IntValue.Value, Is.EqualTo(0));
        Assert.That(_historyManager.CanUndo, Is.False);
    }

    #endregion

    #region State Notification Tests

    [Test]
    public void StateChanged_ShouldNotify_AfterUndoRedo()
    {
        _root.IntValue.Value = 100;
        _historyManager.Commit("Change");

        List<HistoryState> states = new();
        using var subscription = _historyManager.StateChanged.Subscribe(s => states.Add(s));

        _historyManager.Undo();
        _historyManager.Redo();

        Assert.That(states.Count, Is.EqualTo(2));
    }

    #endregion

    #region Edge Cases

    [Test]
    public void SameValueAssignment_ShouldNotCreateOperation()
    {
        _root.IntValue.Value = 100;
        _historyManager.Commit("Initial");
        var initialCount = _historyManager.UndoCount;

        // Assign same value
        _root.IntValue.Value = 100;
        _historyManager.Commit("Same value");

        Assert.That(_historyManager.UndoCount, Is.EqualTo(initialCount));
    }

    [Test]
    public void Clear_ShouldRemoveAllHistory_ButKeepCurrentState()
    {
        _root.IntValue.Value = 100;
        _historyManager.Commit("Change");

        _historyManager.Clear();

        Assert.That(_historyManager.CanUndo, Is.False);
        Assert.That(_root.IntValue.Value, Is.EqualTo(100));
    }

    [Test]
    public void UndoRedo_ShouldNotTriggerNewOperations()
    {
        _root.IntValue.Value = 0;
        _root.IntValue.Value = 100;
        _historyManager.Commit("Change");
        var undoCount = _historyManager.UndoCount;

        _historyManager.Undo();
        _historyManager.Redo();

        Assert.That(_historyManager.UndoCount, Is.EqualTo(undoCount));
    }

    #endregion

    #region Edits Returning to Their Starting Value

    // A drag in a number editor writes values as it moves and skips its own commit when it ends
    // where it began. The next commit, from any feature, must not turn those writes into an entry.
    [Test]
    public void EditReturningToStartingValue_LeavesNothingToCommit()
    {
        _root.IntValue.Value = 5;
        _root.IntValue.Value = 0;

        Assert.That(_historyManager.HasPendingOperations, Is.False);
        _historyManager.Commit("Export");
        Assert.That(_historyManager.CanUndo, Is.False);
    }

    [Test]
    public void EditReturningToStartingValue_KeepsRedoHistory()
    {
        _root.IntValue.Value = 100;
        _historyManager.Commit("Change IntValue");
        _historyManager.Undo();

        _root.DoubleValue.Value = 1.5;
        _root.DoubleValue.Value = 0.0;
        _historyManager.Commit("Export");

        Assert.Multiple(() =>
        {
            Assert.That(_historyManager.CanUndo, Is.False);
            Assert.That(_historyManager.CanRedo, Is.True);
        });
        Assert.That(_historyManager.Redo(), Is.True);
        Assert.That(_root.IntValue.Value, Is.EqualTo(100));
    }

    [Test]
    public void EditReturningToStartingValue_KeepsEditsRecordedInBetween()
    {
        _root.IntValue.Value = 5;
        _root.StringValue.Value = "Nudged";
        _root.DoubleValue.Value = 2.0;
        _root.IntValue.Value = 0;

        _historyManager.Commit("Nudge");
        Assert.That(_historyManager.UndoCount, Is.EqualTo(1));

        _historyManager.Undo();
        Assert.Multiple(() =>
        {
            Assert.That(_root.StringValue.Value, Is.Null);
            Assert.That(_root.DoubleValue.Value, Is.EqualTo(0.0));
            Assert.That(_root.IntValue.Value, Is.Zero);
        });

        _historyManager.Redo();
        Assert.Multiple(() =>
        {
            Assert.That(_root.StringValue.Value, Is.EqualTo("Nudged"));
            Assert.That(_root.DoubleValue.Value, Is.EqualTo(2.0));
            Assert.That(_root.IntValue.Value, Is.Zero);
        });
    }

    [Test]
    public void EditPassingThroughStartingValue_RecordsTheFinalValue()
    {
        _root.IntValue.Value = 5;
        _root.IntValue.Value = 0;
        _root.IntValue.Value = -3;
        _historyManager.Commit("Change IntValue");

        _historyManager.Undo();
        Assert.That(_root.IntValue.Value, Is.Zero);
        _historyManager.Redo();
        Assert.That(_root.IntValue.Value, Is.EqualTo(-3));
    }

    [Test]
    public void TextTypedBackToStartingValue_LeavesNothingToCommit()
    {
        _root.StringValue.Value = "Title";
        _historyManager.Commit("Set title");

        _root.StringValue.Value = "Titl";
        // A text box produces an equal string, not the same instance.
        _root.StringValue.Value = new string("Title".AsSpan());

        Assert.That(_historyManager.HasPendingOperations, Is.False);
        _historyManager.Commit("Export");
        Assert.That(_historyManager.UndoCount, Is.EqualTo(1));
    }

    [Test]
    public void EnginePropertyReturningToStartingValue_LeavesNothingToCommit()
    {
        var model = new TestEngineModel();
        using var harness = new HistoryHarness(model);

        model.Value.Value = 5f;
        model.Value.Value = 0f;

        Assert.That(harness.History.HasPendingOperations, Is.False);
    }

    [Test]
    public void SplineHandleDraggedBackToStart_LeavesNothingToCommit()
    {
        var spline = new SplineEasing(0.25f, 0.1f, 0.25f, 1f);
        using var harness = new HistoryHarness(new KeyFrame<float> { Easing = { Value = spline } });

