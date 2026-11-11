using System.Reactive;
using System.Reactive.Linq;
using Beutl.Animation;
using Beutl.Animation.Easings;
using Beutl.Collections;
using Beutl.Editor;
using Beutl.Editor.Observers;
using Beutl.Editor.Operations;
using Beutl.Engine;
using Beutl.Extensibility;
using Beutl.NodeGraph;

namespace Beutl.UnitTests.Editor;

public class CoreObjectOperationObserverTests
{
    private OperationSequenceGenerator _sequenceGenerator = null!;

    [SetUp]
    public void Setup()
    {
        _sequenceGenerator = new OperationSequenceGenerator();
    }

    #region Constructor Tests

    [Test]
    public void Constructor_WithPropertyPath_ShouldBuildCorrectPath()
    {
        var obj = new TestCoreObject();
        var receivedOperations = new List<ChangeOperation>();
        var testObserver = Observer.Create<ChangeOperation>(op => receivedOperations.Add(op));

        using var operationObserver = new CoreObjectOperationObserver(testObserver, obj, _sequenceGenerator, "Parent");
        obj.StringValue.Value = "changed";

        Assert.That(receivedOperations, Has.Count.EqualTo(1));
        var operation = (UpdatePropertyValueOperation<string>)receivedOperations[0];
        Assert.That(operation.PropertyPath, Is.EqualTo("Parent.StringValue"));
    }

    [Test]
    public void Constructor_WithPropertyPathsToTrack_ShouldOnlyTrackSpecifiedProperties()
    {
        var obj = new TestCoreObject();
        var receivedOperations = new List<ChangeOperation>();
        var testObserver = Observer.Create<ChangeOperation>(op => receivedOperations.Add(op));
        // A value-only property's value is its CurrentValue slot.
        var propertyPathsToTrack = new HashSet<string> { "StringValue.CurrentValue" };

        using var operationObserver = new CoreObjectOperationObserver(
            testObserver, obj, _sequenceGenerator, "", propertyPathsToTrack);

        obj.StringValue.Value = "changed";
        obj.IntValue.Value = 100;

        Assert.That(receivedOperations, Has.Count.EqualTo(1));
        var operation = (UpdatePropertyValueOperation<string>)receivedOperations[0];
        Assert.That(operation.PropertyPath, Is.EqualTo("StringValue"));
    }

    [Test]
    public void Constructor_WithCollection_ShouldInitializeCollectionPublisher()
    {
        var parentObj = new TestCollectionCoreObject();
        var childItem = new TestCoreObject { StringValue = { Value = "item1" } };
        parentObj.Items.Value.Add(childItem);

        var receivedOperations = new List<ChangeOperation>();
        var testObserver = Observer.Create<ChangeOperation>(op => receivedOperations.Add(op));

        using var operationObserver = new CoreObjectOperationObserver(testObserver, parentObj, _sequenceGenerator);
        childItem.StringValue.Value = "modified";

        Assert.That(receivedOperations, Has.Count.EqualTo(1));
    }

    #endregion

    #region Dispose Tests

    [Test]
    public void Dispose_ShouldUnsubscribeFromPropertyChanged()
    {
        var obj = new TestCoreObject();
        var receivedOperations = new List<ChangeOperation>();
        var testObserver = Observer.Create<ChangeOperation>(op => receivedOperations.Add(op));

        var operationObserver = new CoreObjectOperationObserver(testObserver, obj, _sequenceGenerator);

        operationObserver.Dispose();
        obj.StringValue.Value = "changed";

        Assert.That(receivedOperations, Is.Empty);
    }

    [Test]
    public void Dispose_ShouldCompleteOperationsObservable()
    {
        var obj = new TestCoreObject();
        bool completed = false;

        var operationObserver = new CoreObjectOperationObserver(null, obj, _sequenceGenerator);
        using var subscription = operationObserver.Operations.Subscribe(_ => { }, () => completed = true);

        operationObserver.Dispose();

        Assert.That(completed, Is.True);
    }

    [Test]
    public void Dispose_ShouldDisposeCollectionPublishers()
    {
        var parentObj = new TestCollectionCoreObject();
        var childItem = new TestCoreObject { StringValue = { Value = "item1" } };
        parentObj.Items.Value.Add(childItem);

        var receivedOperations = new List<ChangeOperation>();
        var testObserver = Observer.Create<ChangeOperation>(op => receivedOperations.Add(op));

        var operationObserver = new CoreObjectOperationObserver(testObserver, parentObj, _sequenceGenerator);

        operationObserver.Dispose();
        childItem.StringValue.Value = "modified";

        Assert.That(receivedOperations, Is.Empty);
    }

    #endregion

    #region OnPropertyChanged Tests

    [Test]
    public void OnPropertyChanged_ShouldPublishUpdatePropertyValueOperation()
    {
        var obj = new TestCoreObject();
        var receivedOperations = new List<ChangeOperation>();
        var testObserver = Observer.Create<ChangeOperation>(op => receivedOperations.Add(op));

        using var operationObserver = new CoreObjectOperationObserver(testObserver, obj, _sequenceGenerator);

        obj.StringValue.Value = "new value";

        Assert.That(receivedOperations, Has.Count.EqualTo(1));
        var operation = (UpdatePropertyValueOperation<string>)receivedOperations[0];
        Assert.Multiple(() =>
        {
            Assert.That(operation.PropertyPath, Is.EqualTo("StringValue"));
            Assert.That(operation.NewValue, Is.EqualTo("new value"));
            Assert.That(operation.OldValue, Is.Null);
            Assert.That(operation.SequenceNumber, Is.GreaterThan(0));
        });
    }

    [Test]
    public void OnPropertyChanged_AfterSuppressionEnds_ShouldPublish()
    {
        var obj = new TestCoreObject();
        var receivedOperations = new List<ChangeOperation>();
        var testObserver = Observer.Create<ChangeOperation>(op => receivedOperations.Add(op));

        using var operationObserver = new CoreObjectOperationObserver(testObserver, obj, _sequenceGenerator);

        using (PublishingSuppression.Enter())
        {
            obj.StringValue.Value = "suppressed";
        }
        obj.StringValue.Value = "not suppressed";

        Assert.That(receivedOperations, Has.Count.EqualTo(1));
        var operation = (UpdatePropertyValueOperation<string>)receivedOperations[0];
        Assert.That(operation.NewValue, Is.EqualTo("not suppressed"));
    }

    [Test]
    public void OnPropertyChanged_WithNotTrackedProperty_ShouldNotPublish()
    {
        var obj = new TestCoreObjectWithNotTrackedProperty();
        var receivedOperations = new List<ChangeOperation>();
        var testObserver = Observer.Create<ChangeOperation>(op => receivedOperations.Add(op));

        using var operationObserver = new CoreObjectOperationObserver(testObserver, obj, _sequenceGenerator);

        obj.NotTrackedValue.Value = "changed";

        Assert.That(receivedOperations, Is.Empty);
    }

    [Test]
    public void OnPropertyChanged_WithTrackedProperty_ShouldPublish()
    {
        var obj = new TestCoreObjectWithNotTrackedProperty();
        var receivedOperations = new List<ChangeOperation>();
        var testObserver = Observer.Create<ChangeOperation>(op => receivedOperations.Add(op));

        using var operationObserver = new CoreObjectOperationObserver(testObserver, obj, _sequenceGenerator);

        obj.TrackedValue.Value = "changed";

        Assert.That(receivedOperations, Has.Count.EqualTo(1));
    }

    [Test]
    public void OnPropertyChanged_WithNewChildObject_ShouldCreateNewChildPublisher()
    {
        var parentObj = new TestParentCoreObject();
        var receivedOperations = new List<ChangeOperation>();
        var testObserver = Observer.Create<ChangeOperation>(op => receivedOperations.Add(op));

        using var operationObserver = new CoreObjectOperationObserver(testObserver, parentObj, _sequenceGenerator);
        receivedOperations.Clear();

        var newChild = new TestCoreObject { StringValue = { Value = "new child" } };
        parentObj.Child.Value = newChild;

        // First operation is for setting Child property
        receivedOperations.Clear();

        // Modify new child
        newChild.StringValue.Value = "modified";

        Assert.That(receivedOperations, Has.Count.EqualTo(1));
        var operation = (UpdatePropertyValueOperation<string>)receivedOperations[0];
        Assert.That(operation.PropertyPath, Is.EqualTo("Child.StringValue"));
    }

    [Test]
    public void OnPropertyChanged_WithReplacedChildObject_ShouldDisposeOldPublisher()
    {
        var oldChild = new TestCoreObject { StringValue = { Value = "old" } };
        var parentObj = new TestParentCoreObject { Child = { Value = oldChild } };
        var receivedOperations = new List<ChangeOperation>();
        var testObserver = Observer.Create<ChangeOperation>(op => receivedOperations.Add(op));

        using var operationObserver = new CoreObjectOperationObserver(testObserver, parentObj, _sequenceGenerator);

        var newChild = new TestCoreObject { StringValue = { Value = "new" } };
        parentObj.Child.Value = newChild;
        receivedOperations.Clear();

        oldChild.StringValue.Value = "should not be tracked";

        Assert.That(receivedOperations, Is.Empty);
    }

    [Test]
    public void OnPropertyChanged_WithNewList_ShouldCreateNewCollectionPublisher()
    {
        var parentObj = new TestCollectionCoreObject();
        var receivedOperations = new List<ChangeOperation>();
        var testObserver = Observer.Create<ChangeOperation>(op => receivedOperations.Add(op));

        using var operationObserver = new CoreObjectOperationObserver(testObserver, parentObj, _sequenceGenerator);
        receivedOperations.Clear();

        var newList = new CoreList<TestCoreObject>();
        var item = new TestCoreObject { StringValue = { Value = "new item" } };
        newList.Add(item);
        parentObj.Items.Value = newList;

        receivedOperations.Clear();

        var anotherItem = new TestCoreObject { StringValue = { Value = "another" } };
        parentObj.Items.Value.Add(anotherItem);

        Assert.That(receivedOperations, Has.Count.EqualTo(1));
    }

    [Test]
    public void OnPropertyChanged_MultipleSequentialChanges_ShouldPublishAllOperations()
    {
        var obj = new TestCoreObject();
        var receivedOperations = new List<ChangeOperation>();
        var testObserver = Observer.Create<ChangeOperation>(op => receivedOperations.Add(op));

        using var operationObserver = new CoreObjectOperationObserver(testObserver, obj, _sequenceGenerator);

        obj.StringValue.Value = "first";
        obj.StringValue.Value = "second";
        obj.StringValue.Value = "third";

        Assert.That(receivedOperations, Has.Count.EqualTo(3));
        var operations = receivedOperations.Cast<UpdatePropertyValueOperation<string>>().ToList();
        Assert.Multiple(() =>
        {
            Assert.That(operations[0].NewValue, Is.EqualTo("first"));
            Assert.That(operations[1].NewValue, Is.EqualTo("second"));
            Assert.That(operations[2].NewValue, Is.EqualTo("third"));
            Assert.That(operations[1].SequenceNumber, Is.GreaterThan(operations[0].SequenceNumber));
            Assert.That(operations[2].SequenceNumber, Is.GreaterThan(operations[1].SequenceNumber));
        });
    }

    #endregion

    #region KeyFrame SplineEasing Tests

    [Test]
    public void Constructor_WithKeyFrameAndSplineEasing_ShouldInitializeSplineEasingPublisher()
    {
        var keyFrame = new KeyFrame<float>
        {
            Value = { Value = 1.0f },
            KeyTime = { Value = MediaTime.FromSeconds(1) },
            Easing = { Value = new SplineEasing(0.25f, 0.1f, 0.25f, 1.0f) }
        };

        var receivedOperations = new List<ChangeOperation>();
        var testObserver = Observer.Create<ChangeOperation>(op => receivedOperations.Add(op));

        using var operationObserver = new CoreObjectOperationObserver(testObserver, keyFrame, _sequenceGenerator);

        var splineEasing = (SplineEasing)keyFrame.Easing.Value;
        splineEasing.X1 = 0.5f;

        Assert.That(receivedOperations, Has.Count.EqualTo(1));
    }

    [Test]
    public void OnPropertyChanged_WhenEasingChangedToSplineEasing_ShouldCreateNewSplinePublisher()
    {
        var keyFrame = new KeyFrame<float>
        {
            Value = { Value = 1.0f },
            KeyTime = { Value = MediaTime.FromSeconds(1) },
            Easing = { Value = new LinearEasing() }
        };

        var receivedOperations = new List<ChangeOperation>();
        var testObserver = Observer.Create<ChangeOperation>(op => receivedOperations.Add(op));

        using var operationObserver = new CoreObjectOperationObserver(testObserver, keyFrame, _sequenceGenerator);
        receivedOperations.Clear();

        var newSplineEasing = new SplineEasing(0.25f, 0.1f, 0.25f, 1.0f);
        keyFrame.Easing.Value = newSplineEasing;

        receivedOperations.Clear();

        newSplineEasing.X1 = 0.5f;

        Assert.That(receivedOperations, Has.Count.EqualTo(1));
    }

    [Test]
    public void OnPropertyChanged_WhenEasingChangedFromSplineEasing_ShouldDisposeOldSplinePublisher()
    {
        var oldSplineEasing = new SplineEasing(0.25f, 0.1f, 0.25f, 1.0f);
        var keyFrame = new KeyFrame<float>
        {
            Value = { Value = 1.0f },
            KeyTime = { Value = MediaTime.FromSeconds(1) },
            Easing = { Value = oldSplineEasing }
        };

        var receivedOperations = new List<ChangeOperation>();
        var testObserver = Observer.Create<ChangeOperation>(op => receivedOperations.Add(op));

        using var operationObserver = new CoreObjectOperationObserver(testObserver, keyFrame, _sequenceGenerator);

        keyFrame.Easing.Value = new LinearEasing();
        receivedOperations.Clear();

        oldSplineEasing.X1 = 0.5f;

        Assert.That(receivedOperations, Is.Empty);
    }

    #endregion

    #region Deep Nesting Tests

    [Test]
    public void Constructor_WithDeepNestedObjects_ShouldTrackAllLevels()
    {
        var innerChild = new TestCoreObject { StringValue = { Value = "inner" } };
        var middleChild = new TestParentCoreObject { Child = { Value = innerChild } };
        var parentObj = new TestGrandParentCoreObject { MiddleChild = { Value = middleChild } };

        var receivedOperations = new List<ChangeOperation>();
        var testObserver = Observer.Create<ChangeOperation>(op => receivedOperations.Add(op));

        using var operationObserver = new CoreObjectOperationObserver(testObserver, parentObj, _sequenceGenerator);
        innerChild.StringValue.Value = "modified";
