using System.Buffers;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.Reactive;
using Beutl.Collections;
using Beutl.Editor;
using Beutl.Editor.Observers;
using Beutl.Editor.Operations;
using Beutl.UnitTests.TestInfrastructure;

namespace Beutl.UnitTests.Editor;

public class CollectionOperationObserverTests
{
    private OperationSequenceGenerator _sequenceGenerator = null!;

    [SetUp]
    public void Setup()
    {
        _sequenceGenerator = new OperationSequenceGenerator();
    }

    #region Constructor Tests

    [Test]
    public void Constructor_WithExistingItems_ShouldInitializeChildPublishers()
    {
        var owner = new TestOwnerCoreObject();
        var item = new TestItemCoreObject { Title = { Value = "initial" } };
        var list = new CoreList<TestItemCoreObject> { item };
        var receivedOperations = new List<ChangeOperation>();
        var testObserver = Observer.Create<ChangeOperation>(op => receivedOperations.Add(op));

        using var operationObserver = new CollectionOperationObserver<TestItemCoreObject>(
            testObserver, list, owner, "Items", _sequenceGenerator);

        // Modify existing item - should be tracked
        item.Title.Value = "modified";

        Assert.That(receivedOperations, Has.Count.EqualTo(1));
        Assert.That(receivedOperations[0], Is.TypeOf<UpdatePropertyValueOperation<string>>());
    }

    [Test]
    public void Constructor_WithPropertyPath_ShouldBuildCorrectPath()
    {
        var owner = new TestOwnerCoreObject();
        var item = new TestItemCoreObject();
        var list = new CoreList<TestItemCoreObject> { item };
        var receivedOperations = new List<ChangeOperation>();
        var testObserver = Observer.Create<ChangeOperation>(op => receivedOperations.Add(op));

        using var operationObserver = new CollectionOperationObserver<TestItemCoreObject>(
            testObserver, list, owner, "Parent.Items", _sequenceGenerator);
        item.Title.Value = "changed";

        Assert.That(receivedOperations, Has.Count.EqualTo(1));
        var operation = (UpdatePropertyValueOperation<string>)receivedOperations[0];
        Assert.That(operation.PropertyPath, Is.EqualTo("Parent.Items.Title"));
    }

    #endregion

    #region Add Operation Tests (EnqueueAdds)

    [Test]
    public void Add_SingleItem_ShouldPublishInsertCollectionRangeOperation()
    {
        var owner = new TestOwnerCoreObject();
        var list = new CoreList<TestItemCoreObject>();
        var receivedOperations = new List<ChangeOperation>();
        var testObserver = Observer.Create<ChangeOperation>(op => receivedOperations.Add(op));

        using var operationObserver = new CollectionOperationObserver<TestItemCoreObject>(
            testObserver, list, owner, "Items", _sequenceGenerator);

        var item = new TestItemCoreObject { Title = { Value = "item1" } };
        list.Add(item);

        Assert.That(receivedOperations, Has.Count.EqualTo(1));
        var operation = (InsertCollectionRangeOperation<TestItemCoreObject>)receivedOperations[0];
        Assert.Multiple(() =>
        {
            Assert.That(operation.Object, Is.SameAs(owner));
            Assert.That(operation.PropertyPath, Is.EqualTo("Items"));
            Assert.That(operation.Items, Has.Length.EqualTo(1));
            Assert.That(operation.Items[0], Is.SameAs(item));
            Assert.That(operation.Index, Is.EqualTo(0));
        });
    }

    [Test]
    public void Add_MultipleTimes_ShouldPublishMultipleOperations()
    {
        var owner = new TestOwnerCoreObject();
        var list = new CoreList<TestItemCoreObject>();
        var receivedOperations = new List<ChangeOperation>();
        var testObserver = Observer.Create<ChangeOperation>(op => receivedOperations.Add(op));

        using var operationObserver = new CollectionOperationObserver<TestItemCoreObject>(
            testObserver, list, owner, "Items", _sequenceGenerator);

        list.Add(new TestItemCoreObject { Title = { Value = "item1" } });
        list.Add(new TestItemCoreObject { Title = { Value = "item2" } });
        list.Add(new TestItemCoreObject { Title = { Value = "item3" } });

        Assert.That(receivedOperations, Has.Count.EqualTo(3));
        var op1 = (InsertCollectionRangeOperation<TestItemCoreObject>)receivedOperations[0];
        var op2 = (InsertCollectionRangeOperation<TestItemCoreObject>)receivedOperations[1];
        var op3 = (InsertCollectionRangeOperation<TestItemCoreObject>)receivedOperations[2];
        Assert.Multiple(() =>
        {
            Assert.That(op1.Index, Is.EqualTo(0));
            Assert.That(op2.Index, Is.EqualTo(1));
            Assert.That(op3.Index, Is.EqualTo(2));
            Assert.That(op2.SequenceNumber, Is.GreaterThan(op1.SequenceNumber));
            Assert.That(op3.SequenceNumber, Is.GreaterThan(op2.SequenceNumber));
        });
    }

    [Test]
    public void Add_CoreObjectItem_ShouldCreateChildPublisher()
    {
        var owner = new TestOwnerCoreObject();
        var list = new CoreList<TestItemCoreObject>();
        var receivedOperations = new List<ChangeOperation>();
        var testObserver = Observer.Create<ChangeOperation>(op => receivedOperations.Add(op));

        using var operationObserver = new CollectionOperationObserver<TestItemCoreObject>(
            testObserver, list, owner, "Items", _sequenceGenerator);

        var item = new TestItemCoreObject();
        list.Add(item);
        receivedOperations.Clear();

        item.Title.Value = "modified";

        Assert.That(receivedOperations, Has.Count.EqualTo(1));
        Assert.That(receivedOperations[0], Is.TypeOf<UpdatePropertyValueOperation<string>>());
    }

    [Test]
    public void Insert_AtSpecificIndex_ShouldPublishCorrectIndex()
    {
        var owner = new TestOwnerCoreObject();
        var list = new CoreList<TestItemCoreObject>
        {
            new() { Title = { Value = "item1" } },
            new() { Title = { Value = "item3" } }
        };
        var receivedOperations = new List<ChangeOperation>();
        var testObserver = Observer.Create<ChangeOperation>(op => receivedOperations.Add(op));

        using var operationObserver = new CollectionOperationObserver<TestItemCoreObject>(
            testObserver, list, owner, "Items", _sequenceGenerator);
        receivedOperations.Clear();

        var item = new TestItemCoreObject { Title = { Value = "item2" } };
        list.Insert(1, item);

        Assert.That(receivedOperations, Has.Count.EqualTo(1));
        var operation = (InsertCollectionRangeOperation<TestItemCoreObject>)receivedOperations[0];
        Assert.That(operation.Index, Is.EqualTo(1));
    }

    [Test]
    public void AddRange_ShouldPublishWithAllItems()
    {
        var owner = new TestOwnerCoreObject();
        var list = new CoreList<TestItemCoreObject>();
        var receivedOperations = new List<ChangeOperation>();
        var testObserver = Observer.Create<ChangeOperation>(op => receivedOperations.Add(op));

        using var operationObserver = new CollectionOperationObserver<TestItemCoreObject>(
            testObserver, list, owner, "Items", _sequenceGenerator);

        var items = new[]
        {
            new TestItemCoreObject { Title = { Value = "item1" } },
            new TestItemCoreObject { Title = { Value = "item2" } },
            new TestItemCoreObject { Title = { Value = "item3" } }
        };
        list.AddRange(items);

        Assert.That(receivedOperations, Has.Count.EqualTo(1));
        var operation = (InsertCollectionRangeOperation<TestItemCoreObject>)receivedOperations[0];
        Assert.That(operation.Items, Has.Length.EqualTo(3));
    }

    #endregion

    #region Remove Operation Tests (EnqueueRemoveRange)

    [Test]
    public void Remove_SingleItem_ShouldPublishRemoveCollectionRangeOperation()
    {
        var owner = new TestOwnerCoreObject();
        var item = new TestItemCoreObject { Title = { Value = "item1" } };
        var list = new CoreList<TestItemCoreObject> { item };
        var receivedOperations = new List<ChangeOperation>();
        var testObserver = Observer.Create<ChangeOperation>(op => receivedOperations.Add(op));

        using var operationObserver = new CollectionOperationObserver<TestItemCoreObject>(
            testObserver, list, owner, "Items", _sequenceGenerator);
        receivedOperations.Clear();

        list.Remove(item);

        Assert.That(receivedOperations, Has.Count.EqualTo(1));
        var operation = (RemoveCollectionRangeOperation<TestItemCoreObject>)receivedOperations[0];
        Assert.Multiple(() =>
        {
            Assert.That(operation.Object, Is.SameAs(owner));
            Assert.That(operation.PropertyPath, Is.EqualTo("Items"));
            Assert.That(operation.Items, Has.Length.EqualTo(1));
            Assert.That(operation.Items[0], Is.SameAs(item));
            Assert.That(operation.Index, Is.EqualTo(0));
        });
    }

    [Test]
    public void RemoveAt_ShouldPublishCorrectIndex()
    {
        var owner = new TestOwnerCoreObject();
        var list = new CoreList<TestItemCoreObject>
        {
            new() { Title = { Value = "item1" } },
            new() { Title = { Value = "item2" } },
            new() { Title = { Value = "item3" } }
        };
        var receivedOperations = new List<ChangeOperation>();
        var testObserver = Observer.Create<ChangeOperation>(op => receivedOperations.Add(op));

        using var operationObserver = new CollectionOperationObserver<TestItemCoreObject>(
            testObserver, list, owner, "Items", _sequenceGenerator);
        receivedOperations.Clear();

        list.RemoveAt(1);

        Assert.That(receivedOperations, Has.Count.EqualTo(1));
        var operation = (RemoveCollectionRangeOperation<TestItemCoreObject>)receivedOperations[0];
        Assert.Multiple(() =>
        {
            Assert.That(operation.Index, Is.EqualTo(1));
            Assert.That(operation.Items[0].Title.Value, Is.EqualTo("item2"));
        });
    }

    [Test]
    public void RemoveRange_ShouldPublishWithAllRemovedItems()
    {
        var owner = new TestOwnerCoreObject();
        var list = new CoreList<TestItemCoreObject>
        {
            new() { Title = { Value = "item1" } },
            new() { Title = { Value = "item2" } },
            new() { Title = { Value = "item3" } },
            new() { Title = { Value = "item4" } }
        };
        var receivedOperations = new List<ChangeOperation>();
        var testObserver = Observer.Create<ChangeOperation>(op => receivedOperations.Add(op));

        using var operationObserver = new CollectionOperationObserver<TestItemCoreObject>(
            testObserver, list, owner, "Items", _sequenceGenerator);
        receivedOperations.Clear();

        list.RemoveRange(1, 2);

        Assert.That(receivedOperations, Has.Count.EqualTo(1));
        var operation = (RemoveCollectionRangeOperation<TestItemCoreObject>)receivedOperations[0];
        Assert.Multiple(() =>
        {
            Assert.That(operation.Index, Is.EqualTo(1));
            Assert.That(operation.Items, Has.Length.EqualTo(2));
        });
    }

    [Test]
    public void Clear_WithResetBehaviorRemove_ShouldPublishRemoveAllItems()
    {
        var owner = new TestOwnerCoreObject();
        var list = new CoreList<TestItemCoreObject>
        {
            new() { Title = { Value = "item1" } },
            new() { Title = { Value = "item2" } }
        };
        list.ResetBehavior = ResetBehavior.Remove; // Required to get Remove event instead of Reset
        var receivedOperations = new List<ChangeOperation>();
        var testObserver = Observer.Create<ChangeOperation>(op => receivedOperations.Add(op));

        using var operationObserver = new CollectionOperationObserver<TestItemCoreObject>(
            testObserver, list, owner, "Items", _sequenceGenerator);
        receivedOperations.Clear();

        list.Clear();

        Assert.That(receivedOperations, Has.Count.EqualTo(1));
        var operation = (RemoveCollectionRangeOperation<TestItemCoreObject>)receivedOperations[0];
        Assert.That(operation.Items, Has.Length.EqualTo(2));
    }

    #endregion

    #region Reset Operation Tests (EnqueueReset)

    // CoreList<T> defaults to ResetBehavior.Reset, so its Clear raises a Reset that carries no items.

    [Test]
    public void Clear_WithDefaultResetBehavior_ShouldPublishRemoveOfAllItems()
    {
        var owner = new TestOwnerCoreObject();
        var item1 = new TestItemCoreObject { Title = { Value = "item1" } };
        var item2 = new TestItemCoreObject { Title = { Value = "item2" } };
        var list = new CoreList<TestItemCoreObject> { item1, item2 };
        var receivedOperations = new List<ChangeOperation>();
        var testObserver = Observer.Create<ChangeOperation>(op => receivedOperations.Add(op));

        using var operationObserver = new CollectionOperationObserver<TestItemCoreObject>(
            testObserver, list, owner, "Items", _sequenceGenerator);

        list.Clear();

        // The same operation a list with ResetBehavior.Remove produces
        Assert.That(receivedOperations, Has.Count.EqualTo(1));
        var operation = (RemoveCollectionRangeOperation<TestItemCoreObject>)receivedOperations[0];
        Assert.Multiple(() =>
        {
            Assert.That(operation.Object, Is.SameAs(owner));
            Assert.That(operation.PropertyPath, Is.EqualTo("Items"));
            Assert.That(operation.Index, Is.Zero);
            Assert.That(operation.Items, Is.EqualTo(new[] { item1, item2 }));
        });
    }

    [Test]
    public void Reset_ShouldPublishRemoveOfOldItemsAndInsertOfNewItems()
    {
        var owner = new TestOwnerCoreObject();
        var kept = new TestItemCoreObject { Title = { Value = "kept" } };
        var removed = new TestItemCoreObject { Title = { Value = "removed" } };
        var added = new TestItemCoreObject { Title = { Value = "added" } };
        var list = new ManuallyNotifyingCollection<TestItemCoreObject>([kept, removed]);
        var receivedOperations = new List<ChangeOperation>();
        var testObserver = Observer.Create<ChangeOperation>(op => receivedOperations.Add(op));

        using var operationObserver = new CollectionOperationObserver<TestItemCoreObject>(
            testObserver, list, owner, "Items", _sequenceGenerator);

        list.ResetTo([added, kept]);

        Assert.That(receivedOperations, Has.Count.EqualTo(2));
        var remove = (RemoveCollectionRangeOperation<TestItemCoreObject>)receivedOperations[0];
        var insert = (InsertCollectionRangeOperation<TestItemCoreObject>)receivedOperations[1];
        Assert.Multiple(() =>
        {
            Assert.That(remove.Index, Is.Zero);
            Assert.That(remove.Items, Is.EqualTo(new[] { kept, removed }));
            Assert.That(insert.Index, Is.Zero);
            Assert.That(insert.Items, Is.EqualTo(new[] { added, kept }));
        });
    }

    [Test]
    public void Reset_WithoutChange_ShouldNotPublish()
    {
        var owner = new TestOwnerCoreObject();
        var item = new TestItemCoreObject();
        var list = new ManuallyNotifyingCollection<TestItemCoreObject>([item]);
        var emptyList = new ManuallyNotifyingCollection<TestItemCoreObject>([]);
        var receivedOperations = new List<ChangeOperation>();
        var testObserver = Observer.Create<ChangeOperation>(op => receivedOperations.Add(op));

        using var operationObserver = new CollectionOperationObserver<TestItemCoreObject>(
            testObserver, list, owner, "Items", _sequenceGenerator);
        using var emptyListObserver = new CollectionOperationObserver<TestItemCoreObject>(
            testObserver, emptyList, owner, "Items", _sequenceGenerator);

        list.ResetTo([item]);
        emptyList.Clear(); // ObservableCollection raises Reset even when it is already empty

        Assert.That(receivedOperations, Is.Empty);
    }

    [Test]
    public void Reset_ShouldTrackExactlyTheItemsInTheList()
    {
        var owner = new TestOwnerCoreObject();
        var kept = new TestItemCoreObject();
        var removed = new TestItemCoreObject();
        var added = new TestItemCoreObject();
        var list = new ManuallyNotifyingCollection<TestItemCoreObject>([kept, removed]);
        var receivedOperations = new List<ChangeOperation>();
        var testObserver = Observer.Create<ChangeOperation>(op => receivedOperations.Add(op));

        using var operationObserver = new CollectionOperationObserver<TestItemCoreObject>(
            testObserver, list, owner, "Items", _sequenceGenerator);
        list.ResetTo([kept, added]);
        receivedOperations.Clear();

        removed.Title.Value = "removed";
        kept.Title.Value = "kept";
        added.Title.Value = "added";

        // Each item in the list is tracked once, and the removed one is not tracked
        Assert.That(
            receivedOperations.Cast<UpdatePropertyValueOperation<string>>().Select(op => op.Object),
            Is.EqualTo(new[] { kept, added }));
    }

    [Test]
    public void Add_AfterClearWithDefaultResetBehavior_ShouldTrackReaddedItem()
    {
        var owner = new TestOwnerCoreObject();
        var item = new TestItemCoreObject();
        var list = new CoreList<TestItemCoreObject> { item };
        var receivedOperations = new List<ChangeOperation>();
        var testObserver = Observer.Create<ChangeOperation>(op => receivedOperations.Add(op));

        using var operationObserver = new CollectionOperationObserver<TestItemCoreObject>(
            testObserver, list, owner, "Items", _sequenceGenerator);
        list.Clear();
        item.Title.Value = "untracked";

        list.Add(item);
        item.Title.Value = "tracked";

        Assert.That(receivedOperations, Has.Count.EqualTo(3));
        Assert.Multiple(() =>
        {
            Assert.That(receivedOperations[0], Is.TypeOf<RemoveCollectionRangeOperation<TestItemCoreObject>>());
            Assert.That(receivedOperations[1], Is.TypeOf<InsertCollectionRangeOperation<TestItemCoreObject>>());
            Assert.That(receivedOperations[2], Is.TypeOf<UpdatePropertyValueOperation<string>>());
            Assert.That(((UpdatePropertyValueOperation<string>)receivedOperations[2]).NewValue, Is.EqualTo("tracked"));
        });
    }

    [TestCase(NotifyCollectionChangedAction.Add)]
    [TestCase(NotifyCollectionChangedAction.Remove)]
    [TestCase(NotifyCollectionChangedAction.Move)]
    [TestCase(NotifyCollectionChangedAction.Replace)]
    [TestCase(NotifyCollectionChangedAction.Reset)]
    public void Clear_AfterSuppressedChange_ShouldPublishCurrentItems(NotifyCollectionChangedAction suppressedChange)
    {
        var owner = new TestOwnerCoreObject();
        var list = new CoreList<TestItemCoreObject>
        {
            new() { Title = { Value = "item1" } },
            new() { Title = { Value = "item2" } },
            new() { Title = { Value = "item3" } }
        };
        var receivedOperations = new List<ChangeOperation>();
        var testObserver = Observer.Create<ChangeOperation>(op => receivedOperations.Add(op));

        using var operationObserver = new CollectionOperationObserver<TestItemCoreObject>(
            testObserver, list, owner, "Items", _sequenceGenerator);

        // Changes made while publishing is suppressed (as KeyFrameAnimation<T> re-sorts its key frames)
        // are not published, but a later Reset still has to report what the list held.
        using (PublishingSuppression.Enter())
        {
            switch (suppressedChange)
            {
                case NotifyCollectionChangedAction.Add:
                    list.Insert(1, new TestItemCoreObject { Title = { Value = "added" } });
                    break;
                case NotifyCollectionChangedAction.Remove:
                    list.RemoveAt(1);
                    break;
                case NotifyCollectionChangedAction.Move:
                    list.Move(0, 2);
                    break;
                case NotifyCollectionChangedAction.Replace:
                    list[1] = new TestItemCoreObject { Title = { Value = "replaced" } };
                    break;
                case NotifyCollectionChangedAction.Reset:
                    list.Clear();
                    list.Add(new TestItemCoreObject { Title = { Value = "added" } });
                    break;
            }
        }

        TestItemCoreObject[] current = [.. list];

        list.Clear();

        Assert.That(receivedOperations, Has.Count.EqualTo(1));
        var operation = (RemoveCollectionRangeOperation<TestItemCoreObject>)receivedOperations[0];
        Assert.That(operation.Items, Is.EqualTo(current));
    }

    [Test]
    public void Clear_AfterAddRangeOfSpan_ShouldPublishCurrentItems()
    {
        var owner = new TestOwnerCoreObject();
        TestItemCoreObject[] items = [new() { Title = { Value = "item1" } }, new() { Title = { Value = "item2" } }];
        var list = new CoreList<TestItemCoreObject>();
        var receivedOperations = new List<ChangeOperation>();
        var testObserver = Observer.Create<ChangeOperation>(op => receivedOperations.Add(op));

        using var operationObserver = new CollectionOperationObserver<TestItemCoreObject>(
            testObserver, list, owner, "Items", _sequenceGenerator);
        // This overload notifies its pooled array, which is longer than the two items it adds.
        list.AddRange(new ReadOnlySpan<TestItemCoreObject>(items));
        receivedOperations.Clear();

        list.Clear();

        Assert.That(receivedOperations, Has.Count.EqualTo(1));
        var operation = (RemoveCollectionRangeOperation<TestItemCoreObject>)receivedOperations[0];
        Assert.That(operation.Items, Is.EqualTo(items));
    }

    [Test]
    public void AddRangeOfSpan_ShouldTrackOnlyTheItemsInTheList([Values] bool suppressed)
    {
        var owner = new TestOwnerCoreObject();
        var existing = new TestItemCoreObject();
        var added = new TestItemCoreObject();
        var stale = new TestItemCoreObject();
        var list = new CoreList<TestItemCoreObject> { existing };
        var receivedOperations = new List<ChangeOperation>();
        var testObserver = Observer.Create<ChangeOperation>(op => receivedOperations.Add(op));

        using var operationObserver = new CollectionOperationObserver<TestItemCoreObject>(
            testObserver, list, owner, "Items", _sequenceGenerator);

        // AddRange(ReadOnlySpan<T>) notifies the array it rents from the shared pool, which is longer than the
        // items it adds. The array returned last on this thread is rented next, so the notification also lists
        // a stale item and an item that is already in the list.
        TestItemCoreObject[] pooled = ArrayPool<TestItemCoreObject>.Shared.Rent(1);
        Array.Clear(pooled);
        pooled[1] = stale;
        pooled[2] = existing;
        ArrayPool<TestItemCoreObject>.Shared.Return(pooled);
        ReadOnlySpan<TestItemCoreObject> addedItems = [added];

        using (suppressed ? PublishingSuppression.Enter() : null)
        {
            list.AddRange(addedItems);
        }

