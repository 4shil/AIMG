using System.Collections.Immutable;
using Beutl.Engine.SourceGenerators.Analyzers;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;

namespace SourceGeneratorTest;

[TestFixture]
public sealed class RenderNodeChangeMarkingAnalyzerTests
{
    [TestCase(false)]
    [TestCase(true)]
    public void ConstructorSubscription_InLocalFunctionRequiresAReachableCall(bool called)
    {
        var diagnostics = Analyze($$"""
            using System;
            using Beutl.Graphics;
            using Beutl.Graphics.Rendering;
            class Signals { public event Action? Changed; }
            sealed class Example : RenderNode
            {
                private Rect state;
                public Example(Signals signals)
                {
                    void Register() { signals.Changed += () => state = new Rect(0, 0, 2, 2); }
                    {{(called ? "Register();" : "")}}
                }
                public override void Process(RenderNodeContext context) => context.Publish(state);
            }
            """);
        Assert.That(diagnostics.Count(d => d.Id == "BESG005" && d.GetMessage().Contains("constructor subscription")),
            Is.EqualTo(called ? 1 : 0));
    }

    [TestCase(false)]
    [TestCase(true)]
    public void BaseConstructorSubscription_IsReportedWithoutDuplicateBaseDiagnostics(bool baseReadsState)
    {
        string baseProcess = baseReadsState
            ? "public override void Process(RenderNodeContext context) => context.Publish(bounds);" : "";
        var diagnostics = Analyze($$"""
            using System;
            using Beutl.Graphics;
            using Beutl.Graphics.Rendering;
            class Signals { public event Action? Changed; }
            abstract class Base<T> : RenderNode
            {
                protected Rect bounds;
                protected Base(Signals signals) { signals.Changed += () => bounds = new Rect(0, 0, 2, 2); }
                {{baseProcess}}
            }
            sealed class Derived : Base<int>
            {
                public Derived(Signals signals) : base(signals) { }
                public override void Process(RenderNodeContext context) => context.Publish(bounds);
            }
            """);
        Assert.That(diagnostics.Count(d => d.Id == "BESG005" && d.GetMessage().Contains("constructor subscription")), Is.EqualTo(1));
    }

    [Test]
    public void ChildNodesOnlyDependency_IsTracked()
    {
        var diagnostics = Analyze("""
            using System;
            using Beutl.Graphics.Rendering;
            class Example : RenderNode
            {
                RenderNode[] children = [];
                public override ReadOnlySpan<RenderNode> ChildNodes => children;
                public void Replace(RenderNode child) => children = [child];
                public override void Process(RenderNodeContext context) { }
            }
            """);
        Assert.That(diagnostics.Any(d => d.Id == "BESG005"), Is.True);
    }

    [Test]
    public void MutableStructMemberWrite_IsReported()
    {
        var diagnostics = Analyze("""
            using Beutl.Graphics;
            using Beutl.Graphics.Rendering;
            struct Offset { public float X; }
            class Example : RenderNode
            {
                Offset offset;
                public void Move(float dx) => offset.X += dx;
                public override void Process(RenderNodeContext context) => context.Publish(new Rect(offset.X, 0, 1, 1));
            }
            """);
        Assert.That(diagnostics.Any(diagnostic => diagnostic.Id == "BESG005"), Is.True);
    }

    [Test]
    public void DeferredConstructorEventWrite_IsReported()
    {
        var diagnostics = Analyze("""
            using System;
            using Beutl.Graphics;
            using Beutl.Graphics.Rendering;
            class Signals { public event Action? Changed; }
            class Example : RenderNode
            {
                Rect bounds;
                public Example(Signals signals) { signals.Changed += () => bounds = new Rect(0, 0, 2, 2); }
                public override void Process(RenderNodeContext context) => context.Publish(bounds);
            }
            """);
        Assert.That(diagnostics.Any(diagnostic => diagnostic.Id == "BESG005"), Is.True);
    }

    [Test]
    public void GenericBaseHelperMutation_IsReportedForDerivedProcess()
    {
        var diagnostics = Analyze("""
            using Beutl.Graphics;
            using Beutl.Graphics.Rendering;
            abstract class Base<T> : RenderNode
            {
                protected Rect Bounds { get; private set; }
                protected void Set(Rect value) => Bounds = value;
            }
            sealed class Derived : Base<int>
            {
                public void Update(Rect value) => Set(value);
                public override void Process(RenderNodeContext context) => context.Publish(Bounds);
            }
            """);
        Assert.That(diagnostics.Any(diagnostic => diagnostic.Id == "BESG005"), Is.True);
    }

    private const string RenderNodeStubs = """
        namespace Beutl.Graphics
        {
            public readonly record struct Rect(float X, float Y, float Width, float Height);
        }

        namespace Beutl.Graphics.Rendering
        {
            using Beutl.Graphics;

            public sealed class RenderNodeContext
            {
                public void Publish(Rect bounds) { }

                public void PaintedSource(System.Action<Rect> draw) { }
            }

            public abstract class RenderNode
            {
                private bool _hasChanges;

                public void MarkChanged() => _hasChanges = true;

                internal void ClearChanges(long observedVersion) => _hasChanges = false;

                public abstract void Process(RenderNodeContext context);
                public virtual System.ReadOnlySpan<RenderNode> ChildNodes => [];

                protected virtual void OnDispose(bool disposing) { }
            }
        }
        """;

    [Test]
    public void AMutatorThatDoesNotMarkTheNode_IsReported()
    {
        ImmutableArray<Diagnostic> diagnostics = Analyze("""
            using Beutl.Graphics;
            using Beutl.Graphics.Rendering;

            internal sealed class DriftingNode : RenderNode
            {
                private Rect _bounds;

                public void Update(Rect bounds)
                {
                    _bounds = bounds;
                }

                public override void Process(RenderNodeContext context)
                {
                    context.Publish(_bounds);
                }
            }
            """);

        Assert.That(
            diagnostics.Select(static d => d.Id),
            Does.Contain("BESG005"),
            "an Update that changes what Process reads and never marks the node is the case this rule exists for");
    }

    [Test]
    public void AnAutoPropertyMutatedWithoutMarking_IsReported()
    {
        ImmutableArray<Diagnostic> diagnostics = Analyze("""
            using Beutl.Graphics;
            using Beutl.Graphics.Rendering;

            internal sealed class DriftingNode : RenderNode
            {
                public Rect Bounds { get; private set; }

                public void Update(Rect bounds) => Bounds = bounds;

                public override void Process(RenderNodeContext context)
                {
                    context.Publish(Bounds);
                }
            }
            """);

        Assert.That(diagnostics.Select(static d => d.Id), Does.Contain("BESG005"));
    }

    [Test]
    public void AMutatorThatMarksTheNode_IsNotReported()
    {
        ImmutableArray<Diagnostic> diagnostics = Analyze("""
            using Beutl.Graphics;
            using Beutl.Graphics.Rendering;

            internal sealed class WellBehavedNode : RenderNode
            {
                private Rect _bounds;

                public bool Update(Rect bounds)
                {
                    if (_bounds == bounds)
                        return false;

                    _bounds = bounds;
                    MarkChanged();
                    return true;
                }

                public override void Process(RenderNodeContext context)
                {
                    context.Publish(_bounds);
                }
            }
            """);

        Assert.That(diagnostics.Select(static d => d.Id), Is.Empty);
    }

    [Test]
    public void AMutatorThatMarksThroughAHelper_IsNotReported()
    {
        ImmutableArray<Diagnostic> diagnostics = Analyze("""
            using Beutl.Graphics;
            using Beutl.Graphics.Rendering;

            internal sealed class WellBehavedNode : RenderNode
            {
                private Rect _bounds;

                public void Update(Rect bounds)
                {
                    _bounds = bounds;
                    Invalidate();
                }

                private void Invalidate() => MarkChanged();

                public override void Process(RenderNodeContext context)
                {
                    context.Publish(_bounds);
                }
            }
            """);

        Assert.That(diagnostics.Select(static d => d.Id), Is.Empty);
    }

    [Test]
    public void AMutatorThatClearsInsteadOfMarking_IsReported()
    {
        ImmutableArray<Diagnostic> diagnostics = Analyze("""
            using Beutl.Graphics;
            using Beutl.Graphics.Rendering;

            internal sealed class UnInvalidatingNode : RenderNode
            {
                private Rect _bounds;

                public Rect Bounds
                {
                    get => _bounds;
                    set
                    {
                        _bounds = value;
                        ClearChanges(0);
                    }
                }

                public override void Process(RenderNodeContext context)
                {
                    context.Publish(_bounds);
                }
            }
            """);

        Assert.That(
            diagnostics.Select(static d => d.Id),
            Does.Contain("BESG005"),
            "clearing the flag where the value changes leaves the recording stale, not marked");
    }

    [Test]
    public void AMutatorThatMarksAnotherNode_IsReported()
    {
        ImmutableArray<Diagnostic> diagnostics = Analyze("""
            using Beutl.Graphics;
            using Beutl.Graphics.Rendering;

            internal sealed class ForwardingNode : RenderNode
            {
                private readonly RenderNode _other;
                private Rect _bounds;

                public ForwardingNode(RenderNode other)
                {
                    _other = other;
                }

                public void Update(Rect bounds)
                {
                    _bounds = bounds;
                    _other.MarkChanged();
                }

                public override void Process(RenderNodeContext context)
                {
                    context.Publish(_bounds);
                }
            }
            """);

        Assert.That(diagnostics.Select(static d => d.Id), Does.Contain("BESG005"));
    }

    [Test]
    public void AFieldProcessNeverReads_IsNotReported()
    {
        ImmutableArray<Diagnostic> diagnostics = Analyze("""
            using Beutl.Graphics;
            using Beutl.Graphics.Rendering;

            internal sealed class BookkeepingNode : RenderNode
            {
                private Rect _bounds;
                private int _updateCount;

                public void Update(Rect bounds)
                {
                    _updateCount++;
                    if (_bounds != bounds)
                    {
                        _bounds = bounds;
                        MarkChanged();
                    }
                }

                public override void Process(RenderNodeContext context)
                {
                    context.Publish(_bounds);
                }
            }
            """);

        Assert.That(
            diagnostics.Select(static d => d.Id),
            Is.Empty,
            "state no recording depends on cannot make a recording stale");
    }

    [Test]
    public void ADisposalOverrideClearingState_IsNotReported()
    {
        ImmutableArray<Diagnostic> diagnostics = Analyze("""
            using Beutl.Graphics;
            using Beutl.Graphics.Rendering;

            internal sealed class OwningNode : RenderNode
            {
                private object? _payload = new object();

                public override void Process(RenderNodeContext context)
                {
                    if (_payload is not null)
                        context.Publish(default);
                }

                protected override void OnDispose(bool disposing)
                {
                    _payload = null;
                }
            }
            """);

        Assert.That(diagnostics.Select(static d => d.Id), Is.Empty);
    }

    [Test]
    public void AnAssignmentInsideProcess_IsNotReported()
    {
        ImmutableArray<Diagnostic> diagnostics = Analyze("""
            using Beutl.Graphics;
            using Beutl.Graphics.Rendering;

            internal sealed class MemoizingNode : RenderNode
            {
                private Rect _bounds;
                private int _recordCount;

                public override void Process(RenderNodeContext context)
                {
                    _recordCount++;
                    _bounds = new Rect(0, 0, _recordCount, 1);
                    context.Publish(_bounds);
                }
            }
            """);

        Assert.That(diagnostics.Select(static d => d.Id), Is.Empty);
    }

    [Test]
    public void AConstructorAssignment_IsNotReported()
    {
        ImmutableArray<Diagnostic> diagnostics = Analyze("""
            using Beutl.Graphics;
            using Beutl.Graphics.Rendering;

            internal sealed class ImmutableNode : RenderNode
            {
                private Rect _bounds;

                public ImmutableNode(Rect bounds)
                {
                    _bounds = bounds;
                }

                public override void Process(RenderNodeContext context)
                {
                    context.Publish(_bounds);
                }
            }
            """);

        Assert.That(diagnostics.Select(static d => d.Id), Is.Empty);
    }

    [Test]
    public void ATypeThatIsNotARenderNode_IsNotReported()
    {
        ImmutableArray<Diagnostic> diagnostics = Analyze("""
            using Beutl.Graphics;
            using Beutl.Graphics.Rendering;

            internal sealed class NotANode
            {
                private Rect _bounds;

                public void Update(Rect bounds) => _bounds = bounds;

                public void Process(RenderNodeContext context) => context.Publish(_bounds);
            }
            """);

        Assert.That(diagnostics.Select(static d => d.Id), Is.Empty);
    }

    [Test]
    public void AMutatorThatOnlyReadsAMarkingProperty_IsReported()
    {
        ImmutableArray<Diagnostic> diagnostics = Analyze("""
            using Beutl.Graphics;
            using Beutl.Graphics.Rendering;

            internal sealed class DriftingNode : RenderNode
            {
                private Rect _bounds;
                private int _generation;

                public int Generation
                {
                    get => _generation;
                    set
                    {
                        _generation = value;
                        MarkChanged();
                    }
                }

                public void Update(Rect bounds)
                {
                    _bounds = bounds;
                    if (Generation > 0)
                        return;
                }

                public override void Process(RenderNodeContext context)
                {
                    context.Publish(_bounds);
                }
            }
            """);

        Assert.That(
            diagnostics.Select(static d => d.Id),
            Does.Contain("BESG005"),
            "a read cannot run the setter that marks, so it cannot excuse the assignment beside it");
    }

    [Test]
    public void AMutatorThatWritesThroughAMarkingProperty_IsNotReported()
    {
        ImmutableArray<Diagnostic> diagnostics = Analyze("""
            using Beutl.Graphics;
            using Beutl.Graphics.Rendering;

            internal sealed class WellBehavedNode : RenderNode
            {
                private Rect _bounds;
                private int _generation;

                public int Generation
                {
                    get => _generation;
                    set
                    {
                        _generation = value;
                        MarkChanged();
                    }
                }

                public void Update(Rect bounds)
                {
                    _bounds = bounds;
                    Generation = _generation + 1;
                }

                public override void Process(RenderNodeContext context)
                {
                    context.Publish(_bounds);
                }
            }
            """);

        Assert.That(diagnostics.Select(static d => d.Id), Is.Empty);
    }

    [Test]
    public void AMutatorThatConditionallyMarksAnotherNode_IsReported()
    {
        ImmutableArray<Diagnostic> diagnostics = Analyze("""
            using Beutl.Graphics;
            using Beutl.Graphics.Rendering;

            internal sealed class ForwardingNode : RenderNode
            {
                private readonly RenderNode _other;
                private Rect _bounds;

                public ForwardingNode(RenderNode other)
                {
                    _other = other;
                }

                public void Update(Rect bounds)
                {
                    _bounds = bounds;
                    _other?.MarkChanged();
                }

                public override void Process(RenderNodeContext context)
                {
                    context.Publish(_bounds);
                }
            }
            """);

        Assert.That(
            diagnostics.Select(static d => d.Id),
            Does.Contain("BESG005"),
            "marking whatever _other happens to be says nothing about this node's own recording");
    }

    [Test]
    public void AMutatorThatMarksAnotherNodeThroughAHelper_IsReported()
    {
        ImmutableArray<Diagnostic> diagnostics = Analyze("""
            using Beutl.Graphics;
            using Beutl.Graphics.Rendering;

            internal sealed class ForwardingNode : RenderNode
            {
                private readonly ForwardingNode _other;
                private Rect _bounds;

                public ForwardingNode(ForwardingNode other)
                {
                    _other = other;
                }

                public void Update(Rect bounds)
                {
                    _bounds = bounds;
                    _other.Invalidate();
                }

                private void Invalidate() => MarkChanged();

                public override void Process(RenderNodeContext context)
                {
                    context.Publish(_bounds);
                }
            }
            """);

        Assert.That(diagnostics.Select(static d => d.Id), Does.Contain("BESG005"));
    }

    [Test]
    public void AMutatorThatMarksThroughThisAndBase_IsNotReported()
    {
        ImmutableArray<Diagnostic> diagnostics = Analyze("""
            using Beutl.Graphics;
            using Beutl.Graphics.Rendering;

            internal sealed class WellBehavedNode : RenderNode
            {
                private Rect _bounds;
                private int _generation;

                public void Update(Rect bounds)
                {
                    _bounds = bounds;
                    this.MarkChanged();
                }

                public void Advance()
                {
                    _generation++;
                    base.MarkChanged();
                }

                public override void Process(RenderNodeContext context)
                {
                    context.Publish(_bounds);
                    context.Publish(new Rect(_generation, 0, 0, 0));
                }
            }
            """);

        Assert.That(diagnostics.Select(static d => d.Id), Is.Empty);
    }

    [Test]
    public void ADerivedNodeShadowedByAnUnrelatedProcessOverload_IsReported()
    {
        ImmutableArray<Diagnostic> diagnostics = Analyze("""
            using Beutl.Graphics;
            using Beutl.Graphics.Rendering;

            internal abstract class PublishingNode : RenderNode
            {
                protected Rect Bounds;

                public override void Process(RenderNodeContext context)
                {
                    context.Publish(Bounds);
                }
            }

            internal sealed class DriftingNode : PublishingNode
            {
                public void Process(int frameIndex)
                {
                }

                public void Update(Rect bounds)
                {
                    Bounds = bounds;
                }
            }
            """);

        Assert.That(
            diagnostics.Where(static d => d.GetMessage().Contains("'DriftingNode.Update'")),
            Is.Not.Empty,
            "the inherited override is the body that records, whatever else on the node shares its name");
    }

    [Test]
    public void ANodeDeclaringAnUnrelatedProcessOverloadFirst_IsReported()
    {
        ImmutableArray<Diagnostic> diagnostics = Analyze("""
            using Beutl.Graphics;
            using Beutl.Graphics.Rendering;

            internal sealed class DriftingNode : RenderNode
            {
                private Rect _bounds;

                public void Process(int frameIndex)
                {
                }

                public void Update(Rect bounds)
                {
                    _bounds = bounds;
                }

                public override void Process(RenderNodeContext context)
                {
                    context.Publish(_bounds);
                }
            }
            """);

        Assert.That(diagnostics.Select(static d => d.Id), Does.Contain("BESG005"));
    }

    [Test]
    public void ADerivedNodeWithAnUnrelatedProcessOverloadThatMarks_IsNotReported()
    {
        ImmutableArray<Diagnostic> diagnostics = Analyze("""
            using Beutl.Graphics;
            using Beutl.Graphics.Rendering;

            internal abstract class PublishingNode : RenderNode
            {
                private Rect _bounds;

                protected Rect Bounds
                {
                    get => _bounds;
                    set
                    {
                        _bounds = value;
                        MarkChanged();
                    }
                }

                public override void Process(RenderNodeContext context)
                {
                    context.Publish(Bounds);
                }
            }

            internal sealed class WellBehavedNode : PublishingNode
            {
                public void Process(int frameIndex)
                {
                }

                public void Update(Rect bounds)
                {
                    Bounds = bounds;
                }
            }
            """);

        Assert.That(diagnostics.Select(static d => d.Id), Is.Empty);
    }

    [Test]
    public void ASemiAutoPropertyMutatedWithoutMarking_IsReported()
    {
        ImmutableArray<Diagnostic> diagnostics = Analyze("""
            using Beutl.Graphics;
            using Beutl.Graphics.Rendering;

            internal sealed class DriftingNode : RenderNode
            {
                public Rect Bounds
                {
                    get => field;
                    set => field = value;
                }

                public override void Process(RenderNodeContext context)
                {
                    context.Publish(Bounds);
                }
            }
            """);

        Assert.That(diagnostics.Select(static d => d.Id), Does.Contain("BESG005"));
    }

    [Test]
    public void ASemiAutoPropertyThatMarks_IsNotReported()
    {
        ImmutableArray<Diagnostic> diagnostics = Analyze("""
            using Beutl.Graphics;
            using Beutl.Graphics.Rendering;

            internal sealed class WellBehavedNode : RenderNode
            {
                public Rect Bounds
                {
                    get => field;
                    set
                    {
                        field = value;
                        MarkChanged();
                    }
                }

                public override void Process(RenderNodeContext context)
                {
                    context.Publish(Bounds);
                }
            }
            """);

        Assert.That(diagnostics.Select(static d => d.Id), Is.Empty);
    }

    [Test]
    [TestCase("public Rect Bounds { get; set; }")]
    [TestCase("public Rect Bounds { get; protected set; }")]
    [TestCase("public Rect Bounds { get; internal set; }")]
    public void AnExternallyWritableAutoPropertyProcessReads_IsReported(string declaration)
    {
        ImmutableArray<Diagnostic> diagnostics = Analyze($$"""
            using Beutl.Graphics;
            using Beutl.Graphics.Rendering;

            internal class DriftingNode : RenderNode
            {
                {{declaration}}

                public override void Process(RenderNodeContext context)
                {
                    context.Publish(Bounds);
                }
            }
            """);

        Assert.That(
            diagnostics.Select(static d => d.Id),
            Does.Contain("BESG005"),
            "a setter anyone outside the node can call changes what Process reads with no mark anywhere");
    }

    [Test]
    public void AnExternallyWritableAutoPropertyOnAnAbstractBase_DerivedProcessReads_IsReported()
    {
        ImmutableArray<Diagnostic> diagnostics = Analyze("""
            using Beutl.Graphics;
            using Beutl.Graphics.Rendering;

            internal abstract class ShapeRenderNode : RenderNode
            {
                public Rect Bounds { get; set; }
            }

            internal sealed class BoxRenderNode : ShapeRenderNode
            {
                public override void Process(RenderNodeContext context)
                {
                    context.Publish(Bounds);
                }
            }
            """);

        Assert.That(
            diagnostics.Select(static d => d.Id),
            Does.Contain("BESG005"),
            "the abstract base has no Process body from which to learn that its public setter matters, "
            + "so the derived node that reads it must report the source declaration");
    }

    [Test]
    public void AnExternallyWritableAutoPropertyOnAGenericBaseReadThroughItsHelper_IsReported()
    {
        ImmutableArray<Diagnostic> diagnostics = Analyze("""
            using Beutl.Graphics;
            using Beutl.Graphics.Rendering;

            internal abstract class ShapeRenderNode<T> : RenderNode
            {
                public Rect Bounds { get; set; }

                protected void PublishBounds(RenderNodeContext context)
                {
                    context.Publish(Bounds);
                }
            }

            internal sealed class BoxRenderNode : ShapeRenderNode<int>
            {
                public override void Process(RenderNodeContext context)
                {
                    PublishBounds(context);
                }
            }
            """);

        Assert.That(
            diagnostics.Select(static d => d.Id),
            Does.Contain("BESG005"),
            "a helper body on Base<T> binds to the original property definition, while the derived "
            + "node inherits a constructed member; both symbols still name the same source declaration");
    }

    [Test]
    public void AnExternallyWritableAutoPropertyOnAGenericBaseWithItsOwnProcess_IsReportedOnce()
    {
        ImmutableArray<Diagnostic> diagnostics = Analyze("""
            using Beutl.Graphics;
            using Beutl.Graphics.Rendering;

            internal class ShapeRenderNode<T> : RenderNode
            {
                public Rect Bounds { get; set; }

                protected void PublishBounds(RenderNodeContext context)
                {
                    context.Publish(Bounds);
                }

                public override void Process(RenderNodeContext context)
                {
                    PublishBounds(context);
                }
            }

            internal sealed class BoxRenderNode : ShapeRenderNode<int>
            {
                public override void Process(RenderNodeContext context)
                {
                    context.Publish(Bounds);
                }
            }
            """);

        Assert.That(
            diagnostics.Where(static d => d.Id == "BESG005"),
            Has.Exactly(1).Items,
            "the base analysis owns the source declaration even when its Process reads the original "
            + "generic member and the derived Process reads the constructed member");
    }

    [Test]
    [TestCase("public event System.Action Invalidated;")]
    [TestCase("protected event System.Action Invalidated;")]
    [TestCase("internal event System.Action Invalidated;")]
    public void APublicFieldLikeEventProcessReads_IsReported(string declaration)
    {
        ImmutableArray<Diagnostic> diagnostics = Analyze($$"""
            using Beutl.Graphics;
            using Beutl.Graphics.Rendering;

            internal class DriftingNode : RenderNode
            {
                {{declaration}}

                public override void Process(RenderNodeContext context)
                {
                    if (Invalidated is not null)
                        context.Publish(default);
                }
            }
            """);

        Assert.That(
            diagnostics.Select(static d => d.Id),
            Does.Contain("BESG005"),
            "an event anyone outside the node can subscribe to changes what Process reads with no mark "
            + "anywhere");
    }

    [Test]
    [TestCase("public Rect Bounds;")]
    [TestCase("protected Rect Bounds;")]
    [TestCase("internal Rect Bounds;")]
    public void APublicFieldProcessReads_IsReported(string declaration)
    {
        ImmutableArray<Diagnostic> diagnostics = Analyze($$"""
            using Beutl.Graphics;
            using Beutl.Graphics.Rendering;

            internal class DriftingNode : RenderNode
            {
                {{declaration}}

                public override void Process(RenderNodeContext context)
                {
                    context.Publish(Bounds);
                }
            }
            """);

        Assert.That(
            diagnostics.Select(static d => d.Id),
            Does.Contain("BESG005"),
            "a field anyone outside the node can assign changes what Process reads with no mark anywhere");
    }

    [Test]
    public void AnEventWithAccessorsThatMark_IsNotReported()
    {
        ImmutableArray<Diagnostic> diagnostics = Analyze("""
            using System;
            using Beutl.Graphics;
            using Beutl.Graphics.Rendering;

            internal sealed class WellBehavedNode : RenderNode
            {
                private Action? _invalidated;

                public event Action? Invalidated
                {
                    add
                    {
                        _invalidated += value;
                        MarkChanged();
                    }
                    remove
                    {
                        _invalidated -= value;
                        MarkChanged();
                    }
                }

                public override void Process(RenderNodeContext context)
                {
                    if (_invalidated is not null)
                        context.Publish(default);
                }
            }
            """);

        Assert.That(diagnostics.Select(static d => d.Id), Is.Empty);
    }

    [Test]
    public void APrivateEventProcessReads_IsNotReported()
    {
        ImmutableArray<Diagnostic> diagnostics = Analyze("""
            using System;
            using Beutl.Graphics;
            using Beutl.Graphics.Rendering;

            internal sealed class WellBehavedNode : RenderNode
            {
                private event Action? Invalidated;

                public void Subscribe(Action handler)
                {
                    Invalidated += handler;
                    MarkChanged();
                }

                public override void Process(RenderNodeContext context)
                {
                    if (Invalidated is not null)
                        context.Publish(default);
                }
            }
            """);

        Assert.That(diagnostics.Select(static d => d.Id), Is.Empty);
    }

    [Test]
    public void AReadonlyFieldProcessReads_IsNotReported()
    {
        ImmutableArray<Diagnostic> diagnostics = Analyze("""
            using Beutl.Graphics;
            using Beutl.Graphics.Rendering;

            internal sealed class WellBehavedNode : RenderNode
            {
                public readonly Rect Bounds;

                public WellBehavedNode(Rect bounds) => Bounds = bounds;

                public override void Process(RenderNodeContext context)
                {
                    context.Publish(Bounds);
                }
            }
            """);

        Assert.That(diagnostics.Select(static d => d.Id), Is.Empty);
    }

    [Test]
    public void AnEventProcessNeverReads_IsNotReported()
    {
        ImmutableArray<Diagnostic> diagnostics = Analyze("""
            using System;
            using Beutl.Graphics;
            using Beutl.Graphics.Rendering;

            internal sealed class QuietNode : RenderNode
            {
                private Rect _drawn;

                public event Action? Invalidated;

                public void Update(Rect bounds)
                {
                    _drawn = bounds;
                    MarkChanged();
                }

                public override void Process(RenderNodeContext context)
                {
                    context.Publish(_drawn);
                }
            }
            """);

        Assert.That(diagnostics.Select(static d => d.Id), Is.Empty);
    }

    [Test]
    public void AnInitOnlyAutoPropertyProcessReads_IsNotReported()
    {
        ImmutableArray<Diagnostic> diagnostics = Analyze("""
            using Beutl.Graphics;
            using Beutl.Graphics.Rendering;

            internal sealed class WellBehavedNode : RenderNode
            {
                public Rect Bounds { get; init; }

                public override void Process(RenderNodeContext context)
                {
                    context.Publish(Bounds);
                }
            }
            """);

        Assert.That(diagnostics.Select(static d => d.Id), Is.Empty);
    }

    [Test]
    public void APrivateSetAutoPropertyWrittenWhereAMarkFollows_IsNotReported()
    {
        ImmutableArray<Diagnostic> diagnostics = Analyze("""
            using Beutl.Graphics;
            using Beutl.Graphics.Rendering;

            internal sealed class WellBehavedNode : RenderNode
            {
                public Rect Bounds { get; private set; }

                public void Update(Rect bounds)
                {
                    Bounds = bounds;
                    MarkChanged();
                }

                public override void Process(RenderNodeContext context)
                {
                    context.Publish(Bounds);
                }
            }
            """);

        Assert.That(diagnostics.Select(static d => d.Id), Is.Empty);
    }

    [Test]
    public void AGetOnlyAutoPropertyProcessReads_IsNotReported()
    {
        ImmutableArray<Diagnostic> diagnostics = Analyze("""
            using Beutl.Graphics;
            using Beutl.Graphics.Rendering;

            internal sealed class WellBehavedNode : RenderNode
            {
                public WellBehavedNode(Rect bounds) => Bounds = bounds;

                public Rect Bounds { get; }

                public override void Process(RenderNodeContext context)
                {
                    context.Publish(Bounds);
                }
            }
            """);

        Assert.That(diagnostics.Select(static d => d.Id), Is.Empty);
    }

    [Test]
    public void AnExternallyWritableAutoPropertyProcessNeverReads_IsNotReported()
    {
        ImmutableArray<Diagnostic> diagnostics = Analyze("""
            using Beutl.Graphics;
            using Beutl.Graphics.Rendering;

            internal sealed class QuietNode : RenderNode
            {
                private Rect _drawn;

                public Rect Bounds { get; set; }

                public void Update(Rect bounds)
                {
                    _drawn = bounds;
                    MarkChanged();
                }

                public override void Process(RenderNodeContext context)
                {
                    context.Publish(_drawn);
                }
            }
            """);

        Assert.That(diagnostics.Select(static d => d.Id), Is.Empty);
    }

    [Test]
    public void APublicPropertyWhoseSetterMarks_IsNotReported()
    {
        ImmutableArray<Diagnostic> diagnostics = Analyze("""
            using Beutl.Graphics;
            using Beutl.Graphics.Rendering;

            internal sealed class WellBehavedNode : RenderNode
            {
                private Rect _bounds;

                public Rect Bounds
                {
                    get => _bounds;
                    set
                    {
                        _bounds = value;
                        MarkChanged();
                    }
                }

                public override void Process(RenderNodeContext context)
                {
                    context.Publish(_bounds);
                }
            }
            """);

        Assert.That(diagnostics.Select(static d => d.Id), Is.Empty);
    }

    [Test]
    public void AMutatorWritingAnElementOfTrackedStateWithoutMarking_IsReported()
    {
        ImmutableArray<Diagnostic> diagnostics = Analyze("""
            using Beutl.Graphics;
            using Beutl.Graphics.Rendering;

            internal sealed class SlotNode : RenderNode
            {
                private readonly Rect[] _bounds = new Rect[1];

                public void Update(Rect bounds)
                {
                    _bounds[0] = bounds;
                }

                public override void Process(RenderNodeContext context)
                {
                    context.Publish(_bounds[0]);
                }
            }
            """);

        Assert.That(
            diagnostics.Select(static d => d.Id),
            Does.Contain("BESG005"),
            "writing an element changes exactly the value Process reads back");
    }

    [Test]
    public void AMutatorReadingAnElementOfTrackedState_IsNotReported()
    {
        ImmutableArray<Diagnostic> diagnostics = Analyze("""
            using Beutl.Graphics;
            using Beutl.Graphics.Rendering;

            internal sealed class SlotNode : RenderNode
            {
                private readonly Rect[] _bounds = new Rect[1];
