using System.Collections.Immutable;
using System.IO;
using Beutl.Engine.SourceGenerators.Analyzers;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Emit;

namespace SourceGeneratorTest;

[TestFixture]
public sealed class MetadataCallbackPurityAnalyzerTests
{
    [Test]
    public void NodePrimaryConstructorCapture_IsInstanceState()
    {
        var diagnostics = Analyze("""
            using Beutl.Graphics;
            using Beutl.Graphics.Rendering;
            class Example(float offset) : RenderNode
            {
                public RenderBoundsContract Create() => RenderBoundsContract.Create(
                    value => new(value.X + offset, value.Y, value.Width, value.Height), static value => value);
            }
            """);
        Assert.That(diagnostics.Where(d => d.Id == "BESG003"), Is.Empty);
    }

    [TestCase(false)]
    [TestCase(true)]
    public void HelperReachedAtDifferentDepths_IsIndependentOfWalkOrder(bool shallowFirst)
    {
        string chain = string.Join("\n", Enumerable.Range(0, 8).Select(i => $"public static float Step{i}() => Step{i + 1}();"));
        string calls = shallowFirst ? "Helper.Step8() + Helper.Step0()" : "Helper.Step0() + Helper.Step8()";
        var diagnostics = Analyze($$"""
            using Beutl.Graphics;
            using Beutl.Graphics.Rendering;
            static class Helper { {{chain}} public static float Step8() => 1f; }
            class Example {
                public RenderBoundsContract Create() => RenderBoundsContract.Create(
                    static value => new(value.X + {{calls}}, value.Y, value.Width, value.Height), static value => value);
            }
            """);
        Assert.That(diagnostics, Is.Empty);
    }

    [Test]
    public void StaticLocalFunctionStateRead_IsReportedOnce()
    {
        var diagnostics = Analyze("""
            using Beutl.Graphics;
            using Beutl.Graphics.Rendering;
            static class Settings { public static float Offset; }
            class Example {
                public RenderBoundsContract Create() => RenderBoundsContract.Create(
                    static value => {
                        static float Read() => Settings.Offset;
                        return new Rect(value.X + Read(), value.Y, value.Width, value.Height);
                    }, static value => value);
            }
            """);
        Assert.That(diagnostics.Count(d => d.Id == "BESG004"), Is.EqualTo(1));
    }

    [Test]
    public void ConstructorReassignedCallback_IsNotTreatedAsItsStaticInitializer()
    {
        var diagnostics = Analyze("""
            using System;
            using Beutl.Graphics;
            using Beutl.Graphics.Rendering;
            class Example
            {
                readonly Func<Rect, Rect> map = static value => value;
                public Example(float offset) { map = value => new(value.X + offset, value.Y, value.Width, value.Height); }
                public RenderBoundsContract Create() => RenderBoundsContract.Create(map, static value => value);
            }
            """);
        Assert.That(diagnostics.Any(diagnostic => diagnostic.Id == "BESG003"), Is.True);
    }

    [Test]
    public void LambdaCallingCapturingLocalFunction_IsReported()
    {
        var diagnostics = Analyze("""
            using Beutl.Graphics;
            using Beutl.Graphics.Rendering;
            class Example
            {
                RenderBoundsContract Create(float offset)
                {
                    Rect Forward(Rect value) => new(value.X + offset, value.Y, value.Width, value.Height);
                    return RenderBoundsContract.Create(value => Forward(value), static value => value);
                }
            }
            """);
        Assert.That(diagnostics.Any(diagnostic => diagnostic.Id == "BESG003"), Is.True);
    }

    private static readonly CSharpCompilation BaseCompilation = CSharpCompilation.Create(
        "AnalyzerTest",
        [CSharpSyntaxTree.ParseText(ContractStubs)],
        CompilationReferences.Framework,
        new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

    private const string ContractStubs = """
        namespace Beutl.Graphics
        {
            public readonly record struct Rect(float X, float Y, float Width, float Height);
        }

        namespace Beutl.Graphics.Rendering
        {
            using System;
            using Beutl.Graphics;

            public readonly struct RenderBoundsContract
            {
                public static RenderBoundsContract Create(
                    Func<Rect, Rect> transformBounds,
                    Func<Rect, Rect> getRequiredInputBounds) => default;

                public static RenderBoundsContract Create<TState>(
                    TState state,
                    Func<TState, Rect, Rect> transformBounds,
                    Func<TState, Rect, Rect> getRequiredInputBounds) => default;
            }

            public abstract class RenderNode { }

            public sealed class RenderResourceSlot<T>
                where T : class { }

            public sealed class OpaqueRenderSession { }

            public sealed class TargetScopeSession { }

            public sealed class TargetCommandSession { }

            public sealed class RawTargetScopeSession { }

            public sealed class RawTargetCommandSession { }

            public sealed class OpaqueRenderDescription
            {
                public static OpaqueRenderDescription Create<TState>(
                    TState state,
                    Action<OpaqueRenderSession, TState> execute,
                    RenderBoundsContract bounds) => null!;

                internal static OpaqueRenderDescription CreateRequestLocal(
                    Action<OpaqueRenderSession> execute,
                    RenderBoundsContract bounds) => null!;
            }

            public sealed class TargetScopeDescription
            {
                public static TargetScopeDescription Create<TState>(
                    TState state,
                    Action<TargetScopeSession, TState> execute,
                    RenderBoundsContract bounds) => null!;

                internal static TargetScopeDescription CreateRequestLocal(
                    Action<TargetScopeSession> execute,
                    RenderBoundsContract bounds) => null!;
            }

            public sealed class TargetCommandDescription
            {
                public static TargetCommandDescription Create<TState>(
                    TState state,
                    Action<TargetCommandSession, TState> execute,
                    RenderBoundsContract bounds) => null!;

                internal static TargetCommandDescription CreateRequestLocal(
                    Action<TargetCommandSession> execute,
                    RenderBoundsContract bounds) => null!;
            }

            public sealed class RawTargetScopeDescription
            {
                public static RawTargetScopeDescription Create<TState>(
                    TState state,
                    Action<RawTargetScopeSession, TState> execute,
                    RenderBoundsContract bounds) => null!;

                internal static RawTargetScopeDescription CreateRequestLocal(
                    Action<RawTargetScopeSession> execute,
                    RenderBoundsContract bounds) => null!;
            }

            public sealed class RawTargetCommandDescription
            {
                public static RawTargetCommandDescription Create<TState>(
                    TState state,
                    Action<RawTargetCommandSession, TState> execute,
                    RenderBoundsContract bounds) => null!;

                internal static RawTargetCommandDescription CreateRequestLocal(
                    Action<RawTargetCommandSession> execute,
                    RenderBoundsContract bounds) => null!;
            }

            public sealed class ImmediateCanvas { }

            public sealed class RenderFragmentHandle { }

            public delegate void PaintedSourceDraw<TState>(ImmediateCanvas canvas, TState state);

            public sealed class RenderNodeContext
            {
                public RenderFragmentHandle PaintedSource<TState>(
                    TState state,
                    PaintedSourceDraw<TState> draw,
                    RenderBoundsContract bounds) => null!;

                public void PublishMappedInputs(Func<RenderFragmentHandle, RenderFragmentHandle> mapper) { }
            }
        }

        namespace Beutl.Graphics.Shaders
        {
            using System;
            using Beutl.Graphics.Rendering;

            public sealed class ShaderUniformWriter { }

            public sealed class ShaderExecutionContext { }

            public sealed class ShaderBindingBuilder
            {
                public void Uniform<T>(
                    string name,
                    T value,
                    Action<ShaderUniformWriter, T, ShaderExecutionContext> bind) { }
            }

            public sealed class ShaderDescription
            {
                public static ShaderDescription CurrentPixel(
                    string source,
                    Action<ShaderBindingBuilder>? bindings = null) => null!;
            }
        }

        namespace Beutl.Graphics.Effects
        {
            using System;
            using Beutl.Graphics.Rendering;

            public sealed class GeometrySession { }

            public sealed class GeometryDescription
            {
                public static GeometryDescription Create<TState>(
                    TState state,
                    Action<GeometrySession, TState> render,
                    RenderBoundsContract bounds) => null!;

                internal static GeometryDescription CreateRequestLocal(
                    Action<GeometrySession> render,
                    RenderBoundsContract bounds) => null!;
            }
        }
        """;

    [Test]
    public void ACapturingLambda_IsReported()
    {
        ImmutableArray<Diagnostic> diagnostics = Analyze("""
            using Beutl.Graphics;
            using Beutl.Graphics.Rendering;

            internal static class Author
            {
                public static RenderBoundsContract Build(Rect size)
                    => RenderBoundsContract.Create(_ => size, static value => value);
            }
            """);

        Assert.That(
            diagnostics.Select(static d => d.Id),
            Does.Contain("BESG003"),
            "a lambda that reads a value the caller supplies per call is the case this rule exists for");
    }

    [Test]
    public void ALambdaReadingOnlyTheDeclaringNode_IsNotReported()
    {
        ImmutableArray<Diagnostic> diagnostics = Analyze("""
            using Beutl.Graphics;
            using Beutl.Graphics.Rendering;

            internal sealed class ShiftedNode : RenderNode
            {
                public float Offset { get; private set; }

                public RenderBoundsContract Build()
                    => RenderBoundsContract.Create(
                        value => new Rect(value.X + Offset, value.Y, value.Width, value.Height),
                        value => new Rect(value.X - this.Offset, value.Y, value.Width, value.Height));
            }
            """);

        Assert.That(
            diagnostics.Select(static d => d.Id),
            Does.Not.Contain("BESG003"),
            "a node writing the mapping its own properties describe is the form the runtime accepts, so "
            + "the rule that stands in front of the runtime has to accept it too");
    }

    [Test]
    public void ALambdaClosingOverALocal_InsideANode_IsReported()
    {
        ImmutableArray<Diagnostic> diagnostics = Analyze("""
            using Beutl.Graphics;
            using Beutl.Graphics.Rendering;

            internal sealed class ShiftedNode : RenderNode
            {
                public RenderBoundsContract Build()
                {
                    float offset = 4f;
                    return RenderBoundsContract.Create(
                        value => new Rect(value.X + offset, value.Y, value.Width, value.Height),
                        static value => value);
                }
            }
            """);

        Assert.That(
            diagnostics.Select(static d => d.Id),
            Does.Contain("BESG003"),
            "nothing re-records when a local is assigned, so admitting the node must not admit this");
    }

    [Test]
    public void ALambdaReadingAConstLocal_IsNotReported()
    {
        ImmutableArray<Diagnostic> diagnostics = Analyze("""
            using Beutl.Graphics;
            using Beutl.Graphics.Rendering;

            internal sealed class ShiftedNode : RenderNode
            {
                public RenderBoundsContract Build()
                {
                    const float Offset = 4f;
                    return RenderBoundsContract.Create(
                        value => new Rect(value.X + Offset, value.Y, value.Width, value.Height),
                        static value => value);
                }
            }
            """);

        Assert.That(
            diagnostics.Select(static d => d.Id),
            Is.Empty,
            "a const local is substituted into the lambda and cannot change after the contract is built");
    }

    [Test]
    public void ALambdaClosingOverAParameter_InsideANode_IsReported()
    {
        ImmutableArray<Diagnostic> diagnostics = Analyze("""
            using Beutl.Graphics;
            using Beutl.Graphics.Rendering;

            internal sealed class ShiftedNode : RenderNode
            {
                public RenderBoundsContract Build(float offset)
                    => RenderBoundsContract.Create(
                        value => new Rect(value.X + offset, value.Y, value.Width, value.Height),
                        static value => value);
            }
            """);

        Assert.That(diagnostics.Select(static d => d.Id), Does.Contain("BESG003"));
    }

    [Test]
    public void ALambdaClosingOverTheNodeAndALocal_IsReported()
    {
        ImmutableArray<Diagnostic> diagnostics = Analyze("""
            using Beutl.Graphics;
            using Beutl.Graphics.Rendering;

            internal sealed class ShiftedNode : RenderNode
            {
                public float Offset { get; private set; }

                public RenderBoundsContract Build()
                {
                    float extra = 4f;
                    return RenderBoundsContract.Create(
                        value => new Rect(value.X + Offset + extra, value.Y, value.Width, value.Height),
                        static value => value);
                }
            }
            """);

        Assert.That(diagnostics.Select(static d => d.Id), Does.Contain("BESG003"));
    }

    [Test]
    public void ALambdaReadingAnEnclosingInstanceThatIsNotANode_IsReported()
    {
        ImmutableArray<Diagnostic> diagnostics = Analyze("""
            using Beutl.Graphics;
            using Beutl.Graphics.Rendering;

            internal sealed class Provider
            {
                public float Offset { get; set; }

                public RenderBoundsContract Build()
                    => RenderBoundsContract.Create(
                        value => new Rect(value.X + Offset, value.Y, value.Width, value.Height),
                        static value => value);
            }
            """);

        Assert.That(
            diagnostics.Select(static d => d.Id),
            Does.Contain("BESG003"),
            "no change marking covers an ordinary object, so its state moving is caught by nothing");
    }

    [Test]
    public void AStaticLambdaInsideANode_IsNotReported()
    {
        ImmutableArray<Diagnostic> diagnostics = Analyze("""
            using Beutl.Graphics;
            using Beutl.Graphics.Rendering;

            internal sealed class PassthroughNode : RenderNode
            {
                public RenderBoundsContract Build()
                    => RenderBoundsContract.Create(static value => value, static value => value);
            }
            """);

        Assert.That(diagnostics.Select(static d => d.Id), Does.Not.Contain("BESG003"));
    }

    [Test]
    public void ANonStaticLambdaReadingNothing_IsNotReported()
    {
        ImmutableArray<Diagnostic> diagnostics = Analyze("""
            using Beutl.Graphics;
            using Beutl.Graphics.Rendering;

            internal sealed class Provider
            {
                public float Offset { get; set; }

                public RenderBoundsContract Build()
                    => RenderBoundsContract.Create(value => value, value => value);
            }
            """);

        Assert.That(diagnostics.Select(static d => d.Id), Does.Not.Contain("BESG003"));
    }

    [Test]
    public void AMethodGroupOnAReadonlyStruct_IsReported()
    {
        ImmutableArray<Diagnostic> diagnostics = Analyze("""
            using Beutl.Graphics;
            using Beutl.Graphics.Rendering;

            internal readonly record struct Metadata(float Inset)
            {
                public Rect Map(Rect value) => value;
            }

            internal static class Author
            {
                public static RenderBoundsContract Build(float inset)
                    => RenderBoundsContract.Create(new Metadata(inset).Map, static value => value);
            }
            """);

        Assert.That(
            diagnostics.Select(static d => d.Id),
            Does.Contain("BESG003"),
            "boxing the receiver makes a fresh delegate each conversion, so the plan key never repeats");
    }

    [Test]
    public void AMethodGroupOnAReferenceType_IsReported()
    {
        ImmutableArray<Diagnostic> diagnostics = Analyze("""
            using Beutl.Graphics;
            using Beutl.Graphics.Rendering;

            internal sealed class Provider
            {
                public float Inset { get; set; }

                public Rect Map(Rect value) => value;
            }

            internal static class Author
            {
                public static RenderBoundsContract Build(Provider provider)
                    => RenderBoundsContract.Create(provider.Map, static value => value);
            }
            """);

        Assert.That(diagnostics.Select(static d => d.Id), Does.Contain("BESG003"));
    }

    [Test]
    public void AStaticLambdaOnTheStatePassingOverload_IsNotReported()
    {
        ImmutableArray<Diagnostic> diagnostics = Analyze("""
            using Beutl.Graphics;
            using Beutl.Graphics.Rendering;

            internal readonly record struct Metadata(float Inset)
            {
                public Rect Map(Rect value) => value;
            }

            internal static class Author
            {
                public static RenderBoundsContract Build(float inset)
                    => RenderBoundsContract.Create(
                        new Metadata(inset),
                        static (state, value) => state.Map(value),
                        static (state, value) => state.Map(value));
            }
            """);

        Assert.That(diagnostics.Select(static d => d.Id), Does.Not.Contain("BESG003"));
    }

    [Test]
    public void AStaticMethodGroup_IsNotReported()
    {
        ImmutableArray<Diagnostic> diagnostics = Analyze("""
            using Beutl.Graphics;
            using Beutl.Graphics.Rendering;

            internal static class Author
            {
                private static Rect Map(Rect value) => value;

                public static RenderBoundsContract Build()
                    => RenderBoundsContract.Create(Map, static value => value);
            }
            """);

        Assert.That(diagnostics.Select(static d => d.Id), Does.Not.Contain("BESG003"));
    }

    [Test]
    public void AMethodGroupOnTheDeclaringNode_IsNotReported()
    {
        ImmutableArray<Diagnostic> diagnostics = Analyze("""
            using Beutl.Graphics;
            using Beutl.Graphics.Rendering;

            internal sealed class ShiftedNode : RenderNode
            {
                public float Offset { get; private set; }

                public RenderBoundsContract Build()
                    => RenderBoundsContract.Create(Forward, this.Backward);

                private Rect Forward(Rect value)
                    => new Rect(value.X + Offset, value.Y, value.Width, value.Height);

                private Rect Backward(Rect value)
                    => new Rect(value.X - Offset, value.Y, value.Width, value.Height);
            }
            """);

        Assert.That(
            diagnostics.Select(static d => d.Id),
            Is.Empty,
            "the node is the delegate's target and one of its methods is the plan key either way, so the "
            + "rule cannot turn on whether the author wrote a lambda or named the method");
    }

    [Test]
    public void AMethodGroupOnAMethodABaseNodeDeclares_IsNotReported()
    {
        ImmutableArray<Diagnostic> diagnostics = Analyze("""
            using Beutl.Graphics;
            using Beutl.Graphics.Rendering;

            internal abstract class ShiftingNode : RenderNode
            {
                public float Offset { get; private set; }

                protected Rect Forward(Rect value)
                    => new Rect(value.X + Offset, value.Y, value.Width, value.Height);
            }

            internal sealed class ShiftedNode : ShiftingNode
            {
                public RenderBoundsContract Build()
                    => RenderBoundsContract.Create(base.Forward, Forward);
            }
            """);

        Assert.That(diagnostics.Select(static d => d.Id), Does.Not.Contain("BESG003"));
    }

    [Test]
    public void AMethodGroupOnAParenthesisedThis_InsideANode_IsNotReported()
    {
        ImmutableArray<Diagnostic> diagnostics = Analyze("""
            using Beutl.Graphics;
            using Beutl.Graphics.Rendering;

            internal sealed class ShiftedNode : RenderNode
            {
                public float Offset { get; private set; }

                public RenderBoundsContract Build()
                    => RenderBoundsContract.Create((this).Forward, ((this)).Forward);

                private Rect Forward(Rect value)
                    => new Rect(value.X + Offset, value.Y, value.Width, value.Height);
            }
            """);

        Assert.That(diagnostics.Select(static d => d.Id), Does.Not.Contain("BESG003"));
    }

    [Test]
    public void AMethodGroupOnTheDeclaringNodeReadingAMutableStatic_IsReportedByTheStaticStateRule()
    {
        ImmutableArray<Diagnostic> diagnostics = Analyze("""
            using Beutl.Graphics;
            using Beutl.Graphics.Rendering;

            internal static class Settings
            {
                public static float Offset;
            }

            internal sealed class ShiftedNode : RenderNode
            {
                public RenderBoundsContract Build()
                    => RenderBoundsContract.Create(Forward, static value => value);

                private Rect Forward(Rect value)
                    => new Rect(value.X + Settings.Offset, value.Y, value.Width, value.Height);
            }
            """);

        Assert.That(
            diagnostics.Select(static d => d.Id),
            Does.Not.Contain("BESG003"),
            "the receiver is the declaring node, which is the reader the rule admits");
        Assert.That(
            diagnostics.Select(static d => d.Id),
            Does.Contain("BESG004"),
            "admitting the receiver decides nothing about the body, which is still walked");
    }

    [Test]
    public void AMethodGroupOnAnotherObject_InsideANode_IsReported()
    {
        ImmutableArray<Diagnostic> diagnostics = Analyze("""
            using Beutl.Graphics;
            using Beutl.Graphics.Rendering;

            internal sealed class Provider
            {
                public float Offset { get; set; }

                public Rect Map(Rect value)
                    => new Rect(value.X + Offset, value.Y, value.Width, value.Height);
            }

            internal sealed class ShiftedNode : RenderNode
            {
                private readonly Provider _other = new Provider();

                public RenderBoundsContract Build()
                    => RenderBoundsContract.Create(_other.Map, static value => value);
            }
            """);

        Assert.That(
            diagnostics.Select(static d => d.Id),
            Does.Contain("BESG003"),
            "the delegate's target is the provider, whose state no change marking on this node covers");
    }

    [Test]
    public void AMethodGroupOnAnotherNode_IsReported()
    {
        ImmutableArray<Diagnostic> diagnostics = Analyze("""
            using Beutl.Graphics;
            using Beutl.Graphics.Rendering;

            internal sealed class SourceNode : RenderNode
            {
                public float Offset { get; private set; }

                public Rect Map(Rect value)
                    => new Rect(value.X + Offset, value.Y, value.Width, value.Height);
            }

            internal sealed class ShiftedNode : RenderNode
            {
                private readonly SourceNode _source = new SourceNode();

                public RenderBoundsContract Build()
                    => RenderBoundsContract.Create(_source.Map, static value => value);
            }
            """);

        Assert.That(
            diagnostics.Select(static d => d.Id),
            Does.Contain("BESG003"),
            "being a node is not the test; being the node this callback is recorded for is");
    }

    [Test]
    public void AMethodGroupOnThis_OutsideANode_IsReported()
    {
        ImmutableArray<Diagnostic> diagnostics = Analyze("""
            using Beutl.Graphics;
            using Beutl.Graphics.Rendering;

            internal sealed class Provider
            {
                public float Offset { get; set; }

                public RenderBoundsContract Build()
                    => RenderBoundsContract.Create(Map, this.Map);

                private Rect Map(Rect value)
                    => new Rect(value.X + Offset, value.Y, value.Width, value.Height);
            }
            """);

        Assert.That(
            diagnostics.Select(static d => d.Id),
            Does.Contain("BESG003"),
            "no change marking covers an ordinary object, so its receiver moving is caught by nothing");
    }

    [Test]
    public void AMethodGroupOnAStructsOwnThis_IsReported()
    {
        ImmutableArray<Diagnostic> diagnostics = Analyze("""
            using Beutl.Graphics;
            using Beutl.Graphics.Rendering;

            internal readonly record struct Metadata(float Inset)
            {
                public RenderBoundsContract Build()
                    => RenderBoundsContract.Create(Map, this.Map);

                private Rect Map(Rect value)
                    => new Rect(value.X + Inset, value.Y, value.Width, value.Height);
            }
            """);

        Assert.That(diagnostics.Select(static d => d.Id), Does.Contain("BESG003"));
    }

    [Test]
    public void ALocalFunctionCapturingAParameter_InsideANode_IsReported()
    {
        ImmutableArray<Diagnostic> diagnostics = Analyze("""
            using Beutl.Graphics;
            using Beutl.Graphics.Rendering;

            internal sealed class ShiftedNode : RenderNode
            {
                public RenderBoundsContract Build(float offset)
                {
                    Rect Forward(Rect value)
                        => new Rect(value.X + offset, value.Y, value.Width, value.Height);

                    return RenderBoundsContract.Create(Forward, static value => value);
                }
            }
            """);

        Assert.That(
            diagnostics.Select(static d => d.Id),
            Does.Contain("BESG003"),
            "the delegate carries the caller's argument, which is the case this rule exists for");
    }

    [Test]
    public void AForwardedParameter_IsReported()
    {
        ImmutableArray<Diagnostic> diagnostics = Analyze("""
            using System;
            using Beutl.Graphics;
            using Beutl.Graphics.Rendering;

            internal static class Author
            {
                public static RenderBoundsContract Build(Func<Rect, Rect> map)
                    => RenderBoundsContract.Create(map, static value => value);
            }
            """);

        Assert.That(
            diagnostics.Select(static d => d.Id),
            Does.Contain("BESG003"),
            "nothing else sees that a contract is involved, so this is the last place to say so");
    }

    [Test]
    public void AForwardedParameterBehindACast_IsReported()
    {
        ImmutableArray<Diagnostic> diagnostics = Analyze("""
            using System;
            using Beutl.Graphics;
            using Beutl.Graphics.Rendering;

            internal static class Author
            {
                public static RenderBoundsContract Build(Func<Rect, Rect> map)
                    => RenderBoundsContract.Create((Func<Rect, Rect>)map, static value => value);
            }
            """);

        Assert.That(
            diagnostics.Select(static d => d.Id),
            Does.Contain("BESG003"),
            "a cast does not change which delegate is handed to the contract");
    }

    [Test]
    public void AForwardedParameterInParentheses_IsReported()
    {
        ImmutableArray<Diagnostic> diagnostics = Analyze("""
            using System;
            using Beutl.Graphics;
            using Beutl.Graphics.Rendering;

            internal static class Author
            {
                public static RenderBoundsContract Build(Func<Rect, Rect> map)
                    => RenderBoundsContract.Create((map), static value => value);
            }
            """);

        Assert.That(diagnostics.Select(static d => d.Id), Does.Contain("BESG003"));
    }

    [Test]
    public void AForwardedParameterBehindANullSuppression_IsReported()
    {
        ImmutableArray<Diagnostic> diagnostics = Analyze("""
            using System;
            using Beutl.Graphics;
            using Beutl.Graphics.Rendering;

            internal static class Author
            {
                public static RenderBoundsContract Build(Func<Rect, Rect>? map)
                    => RenderBoundsContract.Create(map!, static value => value);
            }
            """);

        Assert.That(diagnostics.Select(static d => d.Id), Does.Contain("BESG003"));
    }

    [Test]
    public void ACapturingLambdaBehindACast_IsReported()
    {
        ImmutableArray<Diagnostic> diagnostics = Analyze("""
            using System;
            using Beutl.Graphics;
            using Beutl.Graphics.Rendering;

            internal static class Author
            {
                public static RenderBoundsContract Build(Rect size)
                    => RenderBoundsContract.Create((Func<Rect, Rect>)(_ => size), static value => value);
            }
            """);

        Assert.That(diagnostics.Select(static d => d.Id), Does.Contain("BESG003"));
    }

    [Test]
    public void AStaticLambdaBehindACast_IsNotReported()
    {
        ImmutableArray<Diagnostic> diagnostics = Analyze("""
            using System;
            using Beutl.Graphics;
            using Beutl.Graphics.Rendering;

            internal static class Author
            {
                public static RenderBoundsContract Build()
                    => RenderBoundsContract.Create(
                        (Func<Rect, Rect>)(static value => value),
                        ((static value => value)));
            }
            """);

        Assert.That(diagnostics.Select(static d => d.Id), Does.Not.Contain("BESG003"));
    }

    [Test]
    public void AnUnrecognisedDelegateExpression_IsReported()
    {
        ImmutableArray<Diagnostic> diagnostics = Analyze("""
            using System;
            using Beutl.Graphics;
            using Beutl.Graphics.Rendering;

            internal static class Author
            {
                private static Func<Rect, Rect> Factory() => static value => value;

                public static RenderBoundsContract Build()
                    => RenderBoundsContract.Create(Factory(), static value => value);
            }
            """);

        Assert.That(
            diagnostics.Select(static d => d.Id),
            Does.Contain("BESG003"),
            "the rule cannot see what the factory returns, so it must not assume the delegate is stable");
    }

    [Test]
    public void ANullCallback_IsNotReported()
    {
        ImmutableArray<Diagnostic> diagnostics = Analyze("""
            using System;
            using Beutl.Graphics;
            using Beutl.Graphics.Rendering;

            internal static class Author
            {
                public static RenderBoundsContract Build()
                    => RenderBoundsContract.Create(null!, default(Func<Rect, Rect>)!);
            }
            """);

        Assert.That(diagnostics.Select(static d => d.Id), Does.Not.Contain("BESG003"));
    }

    [Test]
    public void AStaticLambdaReadingAMutableStaticField_IsReported()
    {
        ImmutableArray<Diagnostic> diagnostics = Analyze("""
            using Beutl.Graphics;
            using Beutl.Graphics.Rendering;

            internal static class Settings
            {
                public static float Offset;
            }

            internal static class Author
            {
                public static RenderBoundsContract Build()
                    => RenderBoundsContract.Create(
                        static value => new Rect(value.X + Settings.Offset, value.Y, value.Width, value.Height),
                        static value => value);
            }
            """);

        Assert.Multiple(() =>
        {
            Assert.That(diagnostics.Select(static d => d.Id), Does.Contain("BESG004"));
            Assert.That(
                diagnostics.Select(static d => d.Id),
                Does.Not.Contain("BESG003"),
                "the lambda is static, so the capture rule is right to stay silent; this is a separate failure");
        });
    }

    [Test]
    public void AStaticLambdaReadingASettableStaticProperty_IsReported()
    {
        ImmutableArray<Diagnostic> diagnostics = Analyze("""
            using Beutl.Graphics;
            using Beutl.Graphics.Rendering;

            internal static class Settings
            {
                public static float Offset { get; set; }
            }

            internal static class Author
            {
                public static RenderBoundsContract Build()
                    => RenderBoundsContract.Create(
                        static value => new Rect(value.X + Settings.Offset, value.Y, value.Width, value.Height),
                        static value => value);
            }
            """);

        Assert.That(diagnostics.Select(static d => d.Id), Does.Contain("BESG004"));
    }

    [Test]
    public void AStaticLambdaReadingImmutableStaticState_IsNotReported()
    {
        ImmutableArray<Diagnostic> diagnostics = Analyze("""
            using Beutl.Graphics;
            using Beutl.Graphics.Rendering;

            internal static class Settings
            {
                public const float Inset = 1f;

                public static readonly float Margin = 2f;

                public static float Padding { get; } = 3f;
            }

            internal static class Author
            {
                public static RenderBoundsContract Build()
                    => RenderBoundsContract.Create(
                        static value => new Rect(
                            value.X + Settings.Inset + Settings.Margin + Settings.Padding,
                            value.Y,
                            value.Width,
                            value.Height),
                        static value => value);
            }
            """);

        Assert.That(diagnostics.Select(static d => d.Id), Is.Empty);
    }

    [Test]
    public void AStaticLambdaReadingAGetOnlyPropertyOverMutableState_IsReported()
    {
        ImmutableArray<Diagnostic> diagnostics = AnalyzeCallbackReading(
            "public static float CurrentOffset;\n\n    public static float Offset => CurrentOffset;",
            "value.X + Settings.Offset");

        Assert.Multiple(() =>
        {
            Assert.That(
                diagnostics.Select(static d => d.Id),
                Does.Contain("BESG004"),
                "having no setter says nothing about what the getter reads");
            Assert.That(
                diagnostics.Select(static d => d.Id),
                Does.Not.Contain("BESG003"),
                "the lambda is static, so the capture rule is right to stay silent");
        });
    }

    [Test]
    public void AStaticLambdaReadingAGetOnlyPropertyThatCallsAMethod_IsReported()
    {
        ImmutableArray<Diagnostic> diagnostics = AnalyzeCallbackReading(
            "public static float Compute() => 1f;\n\n    public static float Offset => Compute();",
            "value.X + Settings.Offset");

        Assert.That(
            diagnostics.Select(static d => d.Id),
            Does.Contain("BESG004"),
            "a getter has to prove its value, and a call is not a shape that proves one");
    }

    [Test]
    public void AStaticLambdaReadingAGetOnlyPropertyWithNoSource_IsReported()
    {
        ImmutableArray<Diagnostic> diagnostics = AnalyzeCallbackReading(
            "public static float Unused;",
            "value.X + System.Environment.TickCount");

        Assert.That(
            diagnostics.Select(static d => d.Id),
            Does.Contain("BESG004"),
            "a getter with no source proves nothing, so it must not be assumed constant");
    }

    [TestCase("public static float Value => 4f;", "value.X + Settings.Value")]
    [TestCase("public const float Inset = 1f;\n\n    public static float Value => Inset;", "value.X + Settings.Value")]
    [TestCase("public static Alignment Value => Alignment.Center;", "value.X + (float)Settings.Value")]
    [TestCase("private static readonly float s_margin = 2f;\n\n    public static float Value => s_margin;", "value.X + Settings.Value")]
    [TestCase("public static float Value { get { return 5f; } }", "value.X + Settings.Value")]
    [TestCase("public static float Value { get; } = 6f;", "value.X + Settings.Value")]
    [TestCase("public static float Value => default;", "value.X + Settings.Value")]
    public void AStaticLambdaReadingAProvenConstantGetter_IsNotReported(string members, string read)
    {
        ImmutableArray<Diagnostic> diagnostics = AnalyzeCallbackReading(members, read);

        Assert.That(diagnostics.Select(static d => d.Id), Is.Empty);
    }

    [Test]
    public void AStaticLambdaReadingThroughAStaticReadonlyFieldOfAMutableClass_IsReported()
    {
        ImmutableArray<Diagnostic> diagnostics = AnalyzeCallbackReading(
            """
            internal sealed class Palette
                {
                    public float Offset;
                }

                public static readonly Palette Current = new Palette();
            """,
            "value.X + Settings.Current.Offset");

        Assert.Multiple(() =>
        {
            Assert.That(
                diagnostics.Select(static d => d.Id),
                Does.Contain("BESG004"),
                "readonly fixes the reference, and the object behind it is what the callback reads");
            Assert.That(
                diagnostics.Select(static d => d.Id),
                Does.Not.Contain("BESG003"),
                "the lambda is static, so the capture rule is right to stay silent");
        });
    }

    [Test]
    public void AStaticLambdaReadingThroughAStaticReadonlyFieldOfAReferenceBearingStruct_IsReported()
    {
        ImmutableArray<Diagnostic> diagnostics = AnalyzeCallbackReading(
            """
            internal sealed class Palette
                {
                    public float Offset;
                }

                internal readonly struct Style
                {
                    public Style(Palette palette) => Palette = palette;

                    public Palette Palette { get; }
                }

                public static readonly Style Current = new Style(new Palette());
            """,
            "value.X + Settings.Current.Palette.Offset");

        Assert.Multiple(() =>
        {
            Assert.That(
                diagnostics.Select(static d => d.Id),
                Does.Contain("BESG004"),
                "a readonly struct holding a reference carries the mutable object with it");
            Assert.That(
                diagnostics.Select(static d => d.Id),
                Does.Not.Contain("BESG003"),
                "the lambda is static, so the capture rule is right to stay silent");
        });
    }

    [Test]
    public void AStaticLambdaReadingThroughAStaticReadonlyFieldFromAReferencedAssembly_IsReported()
    {
        ImmutableArray<Diagnostic> diagnostics = AnalyzeWithLibrary(
            """
            namespace External
            {
                public sealed class Palette
                {
                    public float Offset;
                }

                public readonly struct Style
                {
                    public Style(Palette palette) => Palette = palette;

                    public Palette Palette { get; }
                }
            }
            """,
            """
            using Beutl.Graphics;
            using Beutl.Graphics.Rendering;
            using External;

            internal static class Settings
            {
                public static readonly Style Current = new Style(new Palette());
            }

            internal static class Author
            {
                public static RenderBoundsContract Build()
                    => RenderBoundsContract.Create(
                        static value => new Rect(
                            value.X + Settings.Current.Palette.Offset,
                            value.Y,
                            value.Width,
                            value.Height),
                        static value => value);
            }
            """);

        Assert.That(
            diagnostics.Select(static d => d.Id),
            Does.Contain("BESG004"),
            "a type with no source is still a type whose fields metadata carries");
    }

    [Test]
    public void AStaticLambdaReadingAStaticReadonlyFieldOfASealedClassWithMetadataOnlyState_IsReported()
    {
        ImmutableArray<Diagnostic> diagnostics = AnalyzeWithLibrary(
            """
            namespace External
            {
                public sealed class Palette
                {
                    private float _offset;

                    public float Offset => _offset;

                    public void Shift(float amount) => _offset += amount;
                }
            }
            """,
            """
            using Beutl.Graphics;
            using Beutl.Graphics.Rendering;
            using External;

            internal static class Settings
            {
                public static readonly Palette Current = new Palette();
            }

            internal static class Author
            {
                public static RenderBoundsContract Build()
                    => RenderBoundsContract.Create(
                        static value => new Rect(
                            value.X + Settings.Current.Offset,
                            value.Y,
                            value.Width,
                            value.Height),
                        static value => value);
            }
            """);

        Assert.That(
            diagnostics.Select(static d => d.Id),
            Does.Contain("BESG004"),
            "a field list stopping at the public members is not evidence the type carries no state");
    }

    [Test]
    public void AStaticLambdaReadingABuilderLengthAcrossAnAssemblyBoundary_IsReported()
    {
        ImmutableArray<Diagnostic> diagnostics = AnalyzeWithLibrary(
            """
            namespace External
            {
                public sealed class Buffer
                {
                    private char[] _chunk = new char[8];
                    private int _length;

                    public int Length => _length;

                    public void Append(char value)
                    {
                        _chunk[_length] = value;
                        _length++;
                    }
                }
            }
            """,
            """
            using Beutl.Graphics;
            using Beutl.Graphics.Rendering;
            using External;

            internal static class Settings
            {
                public static readonly Buffer Current = new Buffer();
            }

            internal static class Author
            {
                public static RenderBoundsContract Build()
                    => RenderBoundsContract.Create(
                        static value => new Rect(
                            value.X + Settings.Current.Length,
                            value.Y,
                            value.Width,
                            value.Height),
                        static value => value);
            }
            """);

        Assert.That(
            diagnostics.Select(static d => d.Id),
            Does.Contain("BESG004"),
            "a builder whose buffer was not imported is still a builder");
    }

    [Test]
    public void AStaticLambdaReadingAStaticReadonlyFieldOfAStatelessSealedClassFromAnotherAssembly_IsReported()
    {
        ImmutableArray<Diagnostic> diagnostics = AnalyzeWithLibrary(
            """
            namespace External
            {
                public sealed class Address
                {
                    public float Measure(float value) => value;
                }
            }
            """,
            """
            using Beutl.Graphics;
            using Beutl.Graphics.Rendering;
            using External;

            internal static class Settings
            {
                public static readonly Address Current = new Address();
            }

            internal static class Author
            {
                public static RenderBoundsContract Build()
                    => RenderBoundsContract.Create(
                        static value => new Rect(
                            Settings.Current.Measure(value.X),
                            value.Y,
                            value.Width,
                            value.Height),
                        static value => value);
            }
            """);

        Assert.That(
            diagnostics.Select(static d => d.Id),
            Does.Contain("BESG004"),
            "a class with no fields in the metadata is not a class with no fields");
    }

    [Test]
    public void AStaticLambdaReadingAStaticReadonlyFieldOfAnImmutableStructFromAnotherAssembly_IsNotReported()
    {
        ImmutableArray<Diagnostic> diagnostics = AnalyzeWithLibrary(
            """
            namespace External
            {
                public readonly struct Inset
                {
                    private readonly float _top;

                    public Inset(float top) => _top = top;

                    public float Top => _top;
                }
            }
            """,
            """
            using Beutl.Graphics;
            using Beutl.Graphics.Rendering;
            using External;

            internal static class Settings
            {
                public static readonly Inset Current = new Inset(2f);
            }

            internal static class Author
            {
                public static RenderBoundsContract Build()
                    => RenderBoundsContract.Create(
                        static value => new Rect(
                            value.X + Settings.Current.Top,
                            value.Y,
                            value.Width,
                            value.Height),
                        static value => value);
            }
            """);

        Assert.That(diagnostics.Select(static d => d.Id), Is.Empty);
    }

    [Test]
    public void AStaticLambdaReadingAGetOnlySentinelPropertyFromAnotherAssembly_IsReported()
    {
        ImmutableArray<Diagnostic> diagnostics = AnalyzeWithLibrary(
            SentinelLibrary,
            SentinelAuthor("Density.AsProperty"));

        Assert.That(
            diagnostics.Select(static d => d.Id),
            Does.Contain("BESG004"),
            "a getter's body does not cross the assembly boundary, so a sentinel returning default is "
                + "indistinguishable from one computing its result");
    }

    [Test]
    public void AStaticLambdaReadingAStaticReadonlySentinelFieldFromAnotherAssembly_IsNotReported()
    {
        ImmutableArray<Diagnostic> diagnostics = AnalyzeWithLibrary(
            SentinelLibrary,
            SentinelAuthor("Density.AsField"));

        Assert.That(
            diagnostics.Select(static d => d.Id),
            Is.Empty,
            "the field is initonly and the struct's fields are imported, so the rule can read the whole of "
                + "what the sentinel carries");
    }

    /// <summary>
    /// A sentinel of an immutable struct offered in both forms, so the two tests above differ only in which
    /// one the callback reads.
    /// </summary>
    private const string SentinelLibrary = """
        namespace External
        {
            public readonly struct Density
            {
                private readonly bool _bounded;
                private readonly float _value;

                public static Density AsProperty => default;

                public static readonly Density AsField;

                public float Value => _bounded ? _value : 1f;
            }
        }
        """;

    private static string SentinelAuthor(string sentinel) => $$"""
        using Beutl.Graphics;
        using Beutl.Graphics.Rendering;
        using External;

        internal static class Author
        {
            public static RenderBoundsContract Build()
                => RenderBoundsContract.Create(
                    static value => new Rect(
                        value.X + {{sentinel}}.Value,
                        value.Y,
                        value.Width,
                        value.Height),
                    static value => value);
        }
        """;

    [Test]
    public void AStaticLambdaReadingAStaticReadonlyResourceSlotFromAnotherAssembly_IsNotReported()
    {
        ImmutableArray<Diagnostic> diagnostics = AnalyzeWithLibrary(
            """
            namespace External
            {
                public sealed class Payload
                {
                    public float Offset;
                }
            }
            """,
            """
            using Beutl.Graphics;
            using Beutl.Graphics.Rendering;
            using External;

            internal static class Author
            {
                private static readonly RenderResourceSlot<Payload> s_slot = new();

                public static RenderBoundsContract Build()
                    => RenderBoundsContract.Create(
                        static value => new Rect(
                            value.X + Lease(s_slot),
                            value.Y,
                            value.Width,
                            value.Height),
                        static value => value);

                private static float Lease(RenderResourceSlot<Payload> slot) => 0f;
            }
            """);

        Assert.That(diagnostics.Select(static d => d.Id), Is.Empty);
    }

    [Test]
    public void AStaticLambdaReadingAStaticReadonlyStringBuilderLength_IsReported()
    {
        ImmutableArray<Diagnostic> diagnostics = AnalyzeCallbackReading(
            "public static readonly System.Text.StringBuilder Current = new System.Text.StringBuilder();",
            "value.X + Settings.Current.Length");

        Assert.That(
            diagnostics.Select(static d => d.Id),
            Does.Contain("BESG004"),
            "appending to the builder changes what the callback answers with the delegate unchanged");
    }

    [TestCase("public static readonly Alignment Current = Alignment.Center;", "value.X + (float)Settings.Current")]
    [TestCase("public static readonly float Current = 2f;", "value.X + Settings.Current")]
    [TestCase("public static readonly string Current = \"beutl\";", "value.X + Settings.Current.Length")]
    [TestCase("public static readonly decimal Current = 1.5m;", "value.X + (float)Settings.Current")]
    [TestCase("public static readonly System.DateTime Current = System.DateTime.MinValue;", "value.X + Settings.Current.Year")]
    public void AStaticLambdaReadingAStaticReadonlyFieldOfAnImmutableType_IsNotReported(
        string members,
        string read)
    {
        ImmutableArray<Diagnostic> diagnostics = AnalyzeCallbackReading(members, read);

        Assert.That(diagnostics.Select(static d => d.Id), Is.Empty);
    }

    [Test]
    public void AStaticLambdaReadingThroughAStaticReadonlyFieldOfAnImmutableStruct_IsNotReported()
    {
        ImmutableArray<Diagnostic> diagnostics = AnalyzeCallbackReading(
            """
            internal readonly struct Margins
                {
                    public Margins(float left, Inset inset)
                    {
                        Left = left;
                        Inset = inset;
                    }

                    public float Left { get; }

                    public Inset Inset { get; }
                }

                internal readonly struct Inset
                {
                    public Inset(float top) => Top = top;

                    public float Top { get; }
                }

                public static readonly Margins Current = new Margins(1f, new Inset(2f));
            """,
            "value.X + Settings.Current.Left + Settings.Current.Inset.Top");

        Assert.That(diagnostics.Select(static d => d.Id), Is.Empty);
    }

    [Test]
    public void AStaticLambdaReadingAStaticReadonlyFieldOfAStatelessSealedClass_IsNotReported()
    {
        ImmutableArray<Diagnostic> diagnostics = AnalyzeCallbackReading(
            """
            internal sealed class Address
                {
                    public float Measure(float value) => value;
                }

                public static readonly Address Current = new Address();
            """,
            "Settings.Current.Measure(value.X)");

        Assert.That(diagnostics.Select(static d => d.Id), Is.Empty);
    }

    [Test]
    public void AStaticLambdaReadingThroughAStaticReadonlyFieldOfASealedImmutableClass_IsNotReported()
    {
        ImmutableArray<Diagnostic> diagnostics = AnalyzeCallbackReading(
            """
            internal sealed class Config
                {
                    public Config(float offset) => Offset = offset;

                    public float Offset { get; }
                }

                public static readonly Config Current = new Config(2f);
            """,
            "value.X + Settings.Current.Offset");

        Assert.That(diagnostics.Select(static d => d.Id), Is.Empty);
    }

    [Test]
    public void AStaticLambdaReadingThroughAStaticReadonlyFieldOfAnUnsealedClass_IsReported()
    {
        ImmutableArray<Diagnostic> diagnostics = AnalyzeCallbackReading(
            """
            internal class Config
                {
                    public Config(float offset) => Offset = offset;

                    public float Offset { get; }
                }

                public static readonly Config Current = new Config(2f);
            """,
            "value.X + Settings.Current.Offset");

        Assert.That(
            diagnostics.Select(static d => d.Id),
            Does.Contain("BESG004"),
            "a subclass can add the writable state the declaration does not show");
    }

    [Test]
    public void AStaticLambdaReadingThroughAStaticReadonlyFieldOfAClassWithASettableProperty_IsReported()
    {
        ImmutableArray<Diagnostic> diagnostics = AnalyzeCallbackReading(
            """
            internal sealed class Config
                {
                    public float Offset { get; set; }
                }

                public static readonly Config Current = new Config();
            """,
            "value.X + Settings.Current.Offset");

        Assert.That(
            diagnostics.Select(static d => d.Id),
            Does.Contain("BESG004"),
            "the backing field of a settable auto-property is writable state like any other");
    }

    [Test]
    public void ACapturingLambdaAssignedToAReadonlyField_IsReported()
    {
        ImmutableArray<Diagnostic> diagnostics = Analyze("""
            using System;
            using Beutl.Graphics;
            using Beutl.Graphics.Rendering;

            internal sealed class Author
            {
                private readonly Func<Rect, Rect> _map;

                public Author(Rect size) => _map = _ => size;

                public RenderBoundsContract Build()
                    => RenderBoundsContract.Create(_map, static value => value);
            }
            """);

        Assert.That(
            diagnostics.Select(static d => d.Id),
            Does.Contain("BESG003"),
            "the delegate is built in a constructor, where it closes over that constructor's arguments");
    }

    [Test]
    public void ANonStaticLambdaInAReadonlyFieldInitialiser_IsNotReported()
    {
        ImmutableArray<Diagnostic> diagnostics = Analyze("""
            using System;
            using Beutl.Graphics;
            using Beutl.Graphics.Rendering;

            internal static class Author
            {
                private static readonly Func<Rect, Rect> s_map = value => value;

                public static RenderBoundsContract Build()
                    => RenderBoundsContract.Create(s_map, static value => value);
            }
            """);

        Assert.That(diagnostics.Select(static d => d.Id), Does.Not.Contain("BESG003"));
    }

    [Test]
    public void AnInstanceMethodGroupInAReadonlyFieldInitialiser_IsReported()
    {
        ImmutableArray<Diagnostic> diagnostics = Analyze("""
            using System;
            using Beutl.Graphics;
            using Beutl.Graphics.Rendering;

            internal sealed class Provider
            {
                public float Inset { get; set; }

                public Rect Map(Rect value) => value;
            }

            internal static class Author
            {
                private static readonly Func<Rect, Rect> s_map = new Provider().Map;

                public static RenderBoundsContract Build()
                    => RenderBoundsContract.Create(s_map, static value => value);
            }
            """);

        Assert.That(diagnostics.Select(static d => d.Id), Does.Contain("BESG003"));
    }

    [Test]
    public void AReadonlyFieldHoldingAStaticLambdaOverMutableStaticState_IsReported()
    {
        ImmutableArray<Diagnostic> diagnostics = Analyze("""
            using System;
            using Beutl.Graphics;
            using Beutl.Graphics.Rendering;

            internal static class Settings
            {
                public static float Offset;
            }

            internal static class Author
            {
                private static readonly Func<Rect, Rect> s_map = static value =>
                    new Rect(value.X + Settings.Offset, value.Y, value.Width, value.Height);

                public static RenderBoundsContract Build()
                    => RenderBoundsContract.Create(s_map, static value => value);
            }
            """);

        Assert.Multiple(() =>
        {
            Assert.That(diagnostics.Select(static d => d.Id), Does.Contain("BESG004"));
            Assert.That(
                diagnostics.Select(static d => d.Id),
                Does.Not.Contain("BESG003"),
                "the lambda is static, so the capture rule is right to stay silent; this is a separate failure");
        });
    }

    [Test]
    public void AReadonlyFieldFromAReferencedAssembly_IsReported()
    {
        ImmutableArray<Diagnostic> diagnostics = AnalyzeWithLibrary(
            """
            using System;
            using Beutl.Graphics;

            namespace External
            {
                public static class Callbacks
                {
                    public static readonly Func<Rect, Rect> Map = static value => value;
                }
            }
            """,
            """
            using Beutl.Graphics;
            using Beutl.Graphics.Rendering;
            using External;

            internal static class Author
            {
                public static RenderBoundsContract Build()
                    => RenderBoundsContract.Create(Callbacks.Map, static value => value);
            }
            """);

        Assert.That(
            diagnostics.Select(static d => d.Id),
            Does.Contain("BESG003"),
            "a field whose initialiser is not in this compilation proves nothing about what it holds");
    }

    [Test]
    public void AReadonlyFieldHoldingAStaticLambdaOverConstants_IsNotReported()
    {
        ImmutableArray<Diagnostic> diagnostics = Analyze("""
            using System;
            using Beutl.Graphics;
            using Beutl.Graphics.Rendering;

            internal static class Settings
            {
                public const float Inset = 1f;
            }

            internal static class Author
            {
                private static readonly Func<Rect, Rect> s_map = static value =>
                    new Rect(value.X + Settings.Inset, value.Y, value.Width, value.Height);

                public static RenderBoundsContract Build()
                    => RenderBoundsContract.Create(s_map, static value => value);
            }
            """);

        Assert.That(diagnostics.Select(static d => d.Id), Is.Empty);
    }

    [Test]
    public void ACapturingLambdaBehindAGetOnlyProperty_IsReported()
    {
        ImmutableArray<Diagnostic> diagnostics = Analyze("""
            using System;
            using Beutl.Graphics;
            using Beutl.Graphics.Rendering;

            internal sealed class Provider
            {
                private readonly Rect _size;

                public Provider(Rect size) => _size = size;

                public Func<Rect, Rect> Map => _ => _size;
            }

            internal static class Author
            {
                public static RenderBoundsContract Build(Provider provider)
                    => RenderBoundsContract.Create(provider.Map, static value => value);
            }
            """);

        Assert.That(
            diagnostics.Select(static d => d.Id),
            Does.Contain("BESG003"),
            "the getter returns a lambda that is not static, so what it closed over decides the answer");
    }

    [Test]
    public void AGetOnlyPropertyReturningAStaticLambdaOverMutableStaticState_IsReported()
    {
        ImmutableArray<Diagnostic> diagnostics = Analyze("""
            using System;
            using Beutl.Graphics;
            using Beutl.Graphics.Rendering;

            internal static class Settings
            {
                public static float Offset;
            }

            internal static class Provider
            {
                public static Func<Rect, Rect> Map => static value =>
                    new Rect(value.X + Settings.Offset, value.Y, value.Width, value.Height);
            }

            internal static class Author
            {
                public static RenderBoundsContract Build()
                    => RenderBoundsContract.Create(Provider.Map, static value => value);
            }
            """);

        Assert.Multiple(() =>
        {
            Assert.That(diagnostics.Select(static d => d.Id), Does.Contain("BESG004"));
            Assert.That(
                diagnostics.Select(static d => d.Id),
                Does.Not.Contain("BESG003"),
                "the lambda is static, so the capture rule is right to stay silent; this is a separate failure");
        });
    }

    [Test]
    public void ASettableDelegateProperty_IsReported()
    {
        ImmutableArray<Diagnostic> diagnostics = Analyze("""
            using System;
            using Beutl.Graphics;
            using Beutl.Graphics.Rendering;

            internal static class Provider
            {
                public static Func<Rect, Rect> Map { get; set; } = static value => value;
            }

            internal static class Author
            {
                public static RenderBoundsContract Build()
                    => RenderBoundsContract.Create(Provider.Map, static value => value);
            }
            """);

        Assert.That(
            diagnostics.Select(static d => d.Id),
            Does.Contain("BESG003"),
            "an assignable property says nothing about which delegate reaches the contract");
    }

    [Test]
    public void AGetOnlyDelegatePropertyFromAReferencedAssembly_IsReported()
    {
        ImmutableArray<Diagnostic> diagnostics = AnalyzeWithLibrary(
            """
            using System;
            using Beutl.Graphics;

            namespace External
            {
                public static class Callbacks
                {
                    public static Func<Rect, Rect> Map => static value => value;
                }
            }
            """,
            """
            using Beutl.Graphics;
            using Beutl.Graphics.Rendering;
            using External;

            internal static class Author
            {
                public static RenderBoundsContract Build()
                    => RenderBoundsContract.Create(Callbacks.Map, static value => value);
            }
            """);

        Assert.That(
            diagnostics.Select(static d => d.Id),
            Does.Contain("BESG003"),
            "a getter with no source proves nothing about the delegate it returns");
    }

    [Test]
    public void AGetOnlyPropertyReturningAStaticLambdaOverConstants_IsNotReported()
    {
        ImmutableArray<Diagnostic> diagnostics = Analyze("""
            using System;
            using Beutl.Graphics;
            using Beutl.Graphics.Rendering;

            internal static class Settings
            {
                public const float Inset = 1f;
            }

            internal static class Provider
            {
                public static Func<Rect, Rect> Map => static value =>
                    new Rect(value.X + Settings.Inset, value.Y, value.Width, value.Height);
            }

            internal static class Author
            {
                public static RenderBoundsContract Build()
                    => RenderBoundsContract.Create(Provider.Map, static value => value);
            }
            """);

        Assert.That(diagnostics.Select(static d => d.Id), Is.Empty);
    }

    [TestCase("OpaqueRenderDescription", "OpaqueRenderSession")]
    [TestCase("TargetScopeDescription", "TargetScopeSession")]
    [TestCase("TargetCommandDescription", "TargetCommandSession")]
    [TestCase("RawTargetScopeDescription", "RawTargetScopeSession")]
    [TestCase("RawTargetCommandDescription", "RawTargetCommandSession")]
    [TestCase("GeometryDescription", "GeometrySession")]
    public void ACapturingExecutionCallbackOnADescriptionFactory_IsReported(
        string description,
        string session)
    {
        ImmutableArray<Diagnostic> diagnostics = AnalyzeDescriptionCallback(
            description,
            session,
            "(session, state) => Use(session, state + inset)");

        Assert.That(
            diagnostics.Select(static d => d.Id),
            Does.Contain("BESG003"),
            "a callback that reads a value the caller supplies per recording is what the state parameter is for");
    }

    [TestCase("OpaqueRenderDescription", "OpaqueRenderSession")]
    [TestCase("TargetScopeDescription", "TargetScopeSession")]
    [TestCase("TargetCommandDescription", "TargetCommandSession")]
    [TestCase("RawTargetScopeDescription", "RawTargetScopeSession")]
    [TestCase("RawTargetCommandDescription", "RawTargetCommandSession")]
    [TestCase("GeometryDescription", "GeometrySession")]
    public void AStaticExecutionCallbackOnADescriptionFactory_IsNotReported(
        string description,
        string session)
    {
        ImmutableArray<Diagnostic> diagnostics = AnalyzeDescriptionCallback(
            description,
            session,
            "static (session, state) => Use(session, state)");

        Assert.That(diagnostics.Select(static d => d.Id), Is.Empty);
    }

    [TestCase("OpaqueRenderDescription", "OpaqueRenderSession")]
    [TestCase("TargetScopeDescription", "TargetScopeSession")]
    [TestCase("TargetCommandDescription", "TargetCommandSession")]
    [TestCase("RawTargetScopeDescription", "RawTargetScopeSession")]
    [TestCase("RawTargetCommandDescription", "RawTargetCommandSession")]
    [TestCase("GeometryDescription", "GeometrySession")]
    public void ACapturingCallbackOnARequestLocalFactory_IsNotReported(
        string description,
        string session)
    {
        ImmutableArray<Diagnostic> diagnostics = AnalyzeRequestLocalCallback(
            description,
            session,
            "session => Use(session, inset)");

        Assert.That(diagnostics.Select(static d => d.Id), Is.Empty);
    }

    [Test]
    public void AStaticMethodGroupReadingAMutableStatic_IsReported()
    {
        ImmutableArray<Diagnostic> diagnostics = Analyze("""
            using Beutl.Graphics;
            using Beutl.Graphics.Rendering;

            internal static class Settings
            {
                public static float Offset;
            }

            internal static class Author
            {
                private static Rect Map(Rect value)
                    => new Rect(value.X + Settings.Offset, value.Y, value.Width, value.Height);

                public static RenderBoundsContract Build()
                    => RenderBoundsContract.Create(Map, static value => value);
            }
            """);

        Assert.Multiple(() =>
        {
            Assert.That(
                diagnostics.Select(static d => d.Id),
                Does.Contain("BESG004"),
                "the same body written as a lambda is reported, and it is the same program");
            Assert.That(
                diagnostics.Select(static d => d.Id),
                Does.Not.Contain("BESG003"),
                "a static method group is delegate-cached, so the capture rule is right to stay silent");
        });
    }

    [Test]
    public void AStaticLambdaCallingAMethodThatReadsAMutableStatic_IsReported()
    {
        ImmutableArray<Diagnostic> diagnostics = AnalyzeCallbackReading(
            "public static float Current;\n\n    public static float Read() => Current;",
            "value.X + Settings.Read()");

        Assert.That(
            diagnostics.Select(static d => d.Id),
            Does.Contain("BESG004"),
            "moving the read one call along does not make the callback answer the same way twice");
    }

    [Test]
    public void AStaticMethodGroupReadingAMutableStaticThroughACall_IsReported()
    {
        ImmutableArray<Diagnostic> diagnostics = Analyze("""
            using Beutl.Graphics;
            using Beutl.Graphics.Rendering;

            internal static class Settings
            {
                public static float Offset;

                public static float Read() => Offset;
            }

            internal static class Author
            {
                private static Rect Map(Rect value)
                    => new Rect(value.X + Settings.Read(), value.Y, value.Width, value.Height);

                public static RenderBoundsContract Build()
                    => RenderBoundsContract.Create(Map, static value => value);
            }
            """);

        Assert.That(diagnostics.Select(static d => d.Id), Does.Contain("BESG004"));
    }

    [Test]
    public void ACallChainDeeperThanTheWalk_IsReported()
    {
        string chain = string.Join(
            "\n\n    ",
            Enumerable
                .Range(0, 9)
                .Select(static i => $"public static float Step{i}() => Step{i + 1}();"));

        ImmutableArray<Diagnostic> diagnostics = AnalyzeCallbackReading(
            $"{chain}\n\n    public static float Step9() => 1f;",
            "value.X + Settings.Step0()");

        Assert.That(
            diagnostics.Select(static d => d.Id),
            Does.Contain("BESG004"),
            "running out of depth is not evidence that the rest of the chain is constant");
    }

    [Test]
    public void ARecursiveStaticMethodGroupOverConstants_IsNotReported()
    {
        ImmutableArray<Diagnostic> diagnostics = Analyze("""
            using Beutl.Graphics;
            using Beutl.Graphics.Rendering;

            internal static class Author
            {
                private static Rect Map(Rect value)
                    => value.Width > 0f ? Map(new Rect(value.X, value.Y, 0f, value.Height)) : value;

                public static RenderBoundsContract Build()
                    => RenderBoundsContract.Create(Map, static value => value);
            }
            """);

        Assert.That(diagnostics.Select(static d => d.Id), Is.Empty);
    }

    [Test]
    public void AStaticMethodGroupReadingOnlyProvenConstants_IsNotReported()
    {
        ImmutableArray<Diagnostic> diagnostics = Analyze("""
            using Beutl.Graphics;
            using Beutl.Graphics.Rendering;

            internal static class Settings
            {
                public const float Inset = 1f;

                public static readonly float Margin = 2f;

                public static float Scale => 3f;
            }

            internal static class Author
            {
                private static Rect Map(Rect value)
                    => new Rect(
                        value.X + Settings.Inset + Settings.Margin + Settings.Scale,
                        value.Y,
                        value.Width,
                        value.Height);

                public static RenderBoundsContract Build()
                    => RenderBoundsContract.Create(Map, static value => value);
            }
            """);

        Assert.That(diagnostics.Select(static d => d.Id), Is.Empty);
    }

    [Test]
    public void AStaticMethodGroupFromAReferencedAssembly_IsReported()
    {
        ImmutableArray<Diagnostic> diagnostics = AnalyzeWithLibrary(
            """
            using Beutl.Graphics;

            namespace External
            {
                public static class Callbacks
                {
                    public static Rect Map(Rect value) => value;
                }
            }
            """,
            """
            using Beutl.Graphics;
            using Beutl.Graphics.Rendering;
            using External;

            internal static class Author
            {
                public static RenderBoundsContract Build()
                    => RenderBoundsContract.Create(Callbacks.Map, static value => value);
            }
            """);

        Assert.Multiple(() =>
        {
            Assert.That(
                diagnostics.Select(static d => d.Id),
                Does.Contain("BESG004"),
                "a body with no source proves nothing, and here it is the entire callback");
            Assert.That(
                diagnostics.Select(static d => d.Id),
                Does.Not.Contain("BESG003"),
                "the method group is still delegate-cached, so the capture rule is right to stay silent");
        });
    }

    [Test]
    public void AStaticLambdaCallingAMethodWithNoSource_IsNotReported()
    {
        ImmutableArray<Diagnostic> diagnostics = AnalyzeCallbackReading(
            "public const float Inset = 1f;",
            "System.Math.Clamp(value.X, 0f, Settings.Inset)");

        Assert.That(diagnostics.Select(static d => d.Id), Is.Empty);
    }

    [Test]
    public void AStaticLambdaConstructingAHelperThatReadsAMutableStatic_IsReported()
    {
        ImmutableArray<Diagnostic> diagnostics = Analyze("""
            using Beutl.Graphics;
            using Beutl.Graphics.Rendering;

            internal static class Settings
            {
                public static float Offset;
            }

            internal sealed class OffsetSnapshot
            {
                public OffsetSnapshot()
                {
                    Value = Settings.Offset;
                }

                public float Value { get; }
            }

            internal static class Author
            {
                public static RenderBoundsContract Build()
                    => RenderBoundsContract.Create(
                        static value => new Rect(
                            value.X + new OffsetSnapshot().Value, value.Y, value.Width, value.Height),
                        static value => value);
            }
            """);

        Assert.That(
            diagnostics.Select(static d => d.Id),
            Does.Contain("BESG004"),
            "moving the read into a constructor does not make the callback answer the same way twice");
    }

    [Test]
    public void AStaticLambdaConstructingAHelperWhoseInitialiserReadsAMutableStatic_IsReported()
    {
        ImmutableArray<Diagnostic> diagnostics = Analyze("""
            using Beutl.Graphics;
            using Beutl.Graphics.Rendering;

            internal static class Settings
            {
                public static float Offset;
            }

            internal sealed class OffsetSnapshot
            {
                public float Value { get; } = Settings.Offset;
            }

            internal static class Author
            {
                public static RenderBoundsContract Build()
                    => RenderBoundsContract.Create(
                        static value => new Rect(
                            value.X + new OffsetSnapshot().Value, value.Y, value.Width, value.Height),
                        static value => value);
            }
            """);

        Assert.That(
            diagnostics.Select(static d => d.Id),
            Does.Contain("BESG004"),
            "a property initialiser is constructor code the callback never names");
    }

    [Test]
    public void AStaticLambdaConstructingARecordOverItsArguments_IsNotReported()
    {
        ImmutableArray<Diagnostic> diagnostics = Analyze("""
            using Beutl.Graphics;
            using Beutl.Graphics.Rendering;

            internal sealed record Inset(float Amount);

            internal static class Author
            {
                public static RenderBoundsContract Build()
                    => RenderBoundsContract.Create(
                        static value => new Rect(
                            value.X + new Inset(1f).Amount, value.Y, value.Width, value.Height),
                        static value => value);
            }
            """);

        Assert.That(
            diagnostics.Select(static d => d.Id),
            Is.Empty,
            "a primary constructor over its own arguments reads nothing that changes between recordings");
    }

    [Test]
    public void AStaticLambdaConstructingAStruct_IsNotReported()
    {
        ImmutableArray<Diagnostic> diagnostics = Analyze("""
            using Beutl.Graphics;
            using Beutl.Graphics.Rendering;

            internal readonly struct Inset
            {
                public Inset(float amount) => Amount = amount;

                public float Amount { get; }
            }

            internal static class Author
            {
                public static RenderBoundsContract Build()
                    => RenderBoundsContract.Create(
                        static value => new Rect(
                            value.X + new Inset(1f).Amount, value.Y, value.Width, value.Height),
                        static value => value);
            }
            """);

        Assert.That(diagnostics.Select(static d => d.Id), Is.Empty);
    }

    [Test]
    public void AStaticLambdaConstructingATypeWithAnImplicitConstructor_IsNotReported()
    {
        ImmutableArray<Diagnostic> diagnostics = Analyze("""
            using Beutl.Graphics;
            using Beutl.Graphics.Rendering;

            internal sealed class Inset
            {
                public float Amount { get; init; }
            }

            internal static class Author
            {
                public static RenderBoundsContract Build()
                    => RenderBoundsContract.Create(
                        static value => new Rect(
                            value.X + new Inset { Amount = 1f }.Amount,
                            value.Y,
                            value.Width,
                            value.Height),
                        static value => value);
            }
            """);

        Assert.That(
            diagnostics.Select(static d => d.Id),
            Is.Empty,
            "an object initialiser assigns values already in the body, which the walk already reads");
    }

    [Test]
    public void AStaticLambdaConstructingACollectionOverConstants_IsNotReported()
    {
        ImmutableArray<Diagnostic> diagnostics = Analyze("""
            using System.Collections.Generic;
            using Beutl.Graphics;
            using Beutl.Graphics.Rendering;

            internal static class Author
            {
                public static RenderBoundsContract Build()
                    => RenderBoundsContract.Create(
                        static value => new Rect(
                            value.X + new List<float> { 1f, 2f }.Count, value.Y, value.Width, value.Height),
                        static value => value);
            }
            """);

        Assert.That(diagnostics.Select(static d => d.Id), Is.Empty);
    }

    [Test]
    public void AStaticLambdaConstructingAHelperThatChainsToAReadingConstructor_IsReported()
    {
        ImmutableArray<Diagnostic> diagnostics = Analyze("""
            using Beutl.Graphics;
            using Beutl.Graphics.Rendering;

            internal static class Settings
            {
                public static float Offset;
            }

            internal sealed class OffsetSnapshot
            {
                public OffsetSnapshot() : this(Settings.Offset)
                {
                }

                private OffsetSnapshot(float value) => Value = value;

                public float Value { get; }
            }

            internal static class Author
            {
                public static RenderBoundsContract Build()
                    => RenderBoundsContract.Create(
                        static value => new Rect(
                            value.X + new OffsetSnapshot().Value, value.Y, value.Width, value.Height),
                        static value => value);
            }
            """);

        Assert.That(diagnostics.Select(static d => d.Id), Does.Contain("BESG004"));
    }

    [Test]
    public void AStaticLambdaConstructingATypeWhoseBaseConstructorReadsAMutableStatic_IsReported()
    {
        ImmutableArray<Diagnostic> diagnostics = Analyze("""
            using Beutl.Graphics;
            using Beutl.Graphics.Rendering;

            internal static class Settings
            {
                public static float Offset;
            }

            internal abstract class Snapshot
            {
                protected Snapshot() => Value = Settings.Offset;

                public float Value { get; }
            }

            internal abstract class NamedSnapshot : Snapshot
            {
            }

            internal sealed class OffsetSnapshot : NamedSnapshot
            {
            }

            internal static class Author
            {
                public static RenderBoundsContract Build()
                    => RenderBoundsContract.Create(
                        static value => new Rect(
                            value.X + new OffsetSnapshot().Value, value.Y, value.Width, value.Height),
                        static value => value);
            }
            """);

        Assert.That(diagnostics.Select(static d => d.Id), Does.Contain("BESG004"));
    }

    [Test]
    public void AStaticLambdaUsingAnOperatorThatReadsAMutableStatic_IsReported()
    {
        ImmutableArray<Diagnostic> diagnostics = Analyze("""
            using Beutl.Graphics;
            using Beutl.Graphics.Rendering;

            internal static class Settings
            {
                public static float Offset;
            }

            internal readonly struct Inset
            {
                public Inset(float amount) => Amount = amount;

                public float Amount { get; }

                public static Inset operator +(Inset left, Inset right)
                    => new Inset(left.Amount + right.Amount + Settings.Offset);
            }

            internal static class Author
            {
                public static RenderBoundsContract Build()
                    => RenderBoundsContract.Create(
                        static value => new Rect(
                            value.X + (new Inset(1f) + new Inset(2f)).Amount,
                            value.Y,
                            value.Width,
                            value.Height),
                        static value => value);
            }
            """);

        Assert.That(diagnostics.Select(static d => d.Id), Does.Contain("BESG004"));
    }

    [Test]
    public void AStaticLambdaUsingAnImplicitConversionThatReadsAMutableStatic_IsReported()
    {
        ImmutableArray<Diagnostic> diagnostics = Analyze("""
            using Beutl.Graphics;
            using Beutl.Graphics.Rendering;

            internal static class Settings
            {
                public static float Offset;
            }

            internal readonly struct Scaled
            {
                public Scaled(float value) => Value = value;

                public float Value { get; }

                public static implicit operator Scaled(float value)
                    => new Scaled(value * Settings.Offset);
            }

            internal static class Author
            {
                private static float Take(Scaled scaled) => scaled.Value;

                public static RenderBoundsContract Build()
                    => RenderBoundsContract.Create(
                        static value => new Rect(Take(value.X), value.Y, value.Width, value.Height),
                        static value => value);
            }
            """);

        Assert.That(diagnostics.Select(static d => d.Id), Does.Contain("BESG004"));
    }

    [Test]
    public void AStaticLambdaUsingAnOperatorOverItsOperands_IsNotReported()
    {
        ImmutableArray<Diagnostic> diagnostics = Analyze("""
            using Beutl.Graphics;
            using Beutl.Graphics.Rendering;

            internal readonly struct Inset
            {
                public Inset(float amount) => Amount = amount;

                public float Amount { get; }

                public static Inset operator +(Inset left, Inset right)
                    => new Inset(left.Amount + right.Amount);
            }

            internal static class Author
            {
                public static RenderBoundsContract Build()
                    => RenderBoundsContract.Create(
                        static value => new Rect(
                            value.X + (new Inset(1f) + new Inset(2f)).Amount,
                            value.Y,
                            value.Width,
                            value.Height),
                        static value => value);
            }
            """);

        Assert.That(diagnostics.Select(static d => d.Id), Is.Empty);
    }

    [Test]
    public void AStaticLambdaConstructingATypeFromAReferencedAssembly_IsNotReported()
    {
        ImmutableArray<Diagnostic> diagnostics = AnalyzeWithLibrary(
            """
            namespace External
            {
                public sealed class Inset
                {
                    public Inset(float amount) => Amount = amount;

                    public float Amount { get; }
                }
            }
            """,
            """
            using Beutl.Graphics;
            using Beutl.Graphics.Rendering;
            using External;

            internal static class Author
            {
                public static RenderBoundsContract Build()
                    => RenderBoundsContract.Create(
                        static value => new Rect(
                            value.X + new Inset(1f).Amount, value.Y, value.Width, value.Height),
                        static value => value);
            }
            """);

        Assert.That(diagnostics.Select(static d => d.Id), Is.Empty);
    }

    [Test]
    public void AStaticLambdaCallingAMethodOnAFreshlyConstructedHelperThatReadsAMutableStatic_IsReported()
    {
        ImmutableArray<Diagnostic> diagnostics = Analyze("""
            using Beutl.Graphics;
            using Beutl.Graphics.Rendering;

            internal static class Settings
            {
                public static float Offset;
            }

            internal sealed class Shifter
            {
                public float Shift(float value) => value + Settings.Offset;
            }

            internal static class Author
            {
                public static RenderBoundsContract Build()
                    => RenderBoundsContract.Create(
                        static value => new Rect(
                            new Shifter().Shift(value.X), value.Y, value.Width, value.Height),
                        static value => value);
            }
            """);

        Assert.That(
            diagnostics.Select(static d => d.Id),
            Does.Contain("BESG004"),
            "a read moved into a helper's method is still a read the callback reaches");
    }

    [Test]
    public void AStaticLambdaCallingAVirtualMethodOnAFreshlyConstructedHelperThatReadsAMutableStatic_IsReported()
    {
        ImmutableArray<Diagnostic> diagnostics = Analyze("""
            using Beutl.Graphics;
            using Beutl.Graphics.Rendering;

            internal static class Settings
            {
                public static float Offset;
            }

            internal class Shifter
            {
                public virtual float Shift(float value) => value + Settings.Offset;
            }

            internal static class Author
            {
                public static RenderBoundsContract Build()
                    => RenderBoundsContract.Create(
                        static value => new Rect(
                            new Shifter().Shift(value.X), value.Y, value.Width, value.Height),
                        static value => value);
            }
            """);

        Assert.That(
            diagnostics.Select(static d => d.Id),
            Does.Contain("BESG004"),
            "new names the exact type, so the virtual call has one body and it is the one that runs");
    }

    [Test]
    public void AStaticLambdaReadingAPropertyThatReadsAMutableStatic_IsReported()
    {
        ImmutableArray<Diagnostic> diagnostics = Analyze("""
            using Beutl.Graphics;
            using Beutl.Graphics.Rendering;

            internal static class Settings
            {
                public static float Offset;
            }

            internal sealed class OffsetView
            {
                public float Value => Settings.Offset;
            }

            internal static class Author
            {
                public static RenderBoundsContract Build()
                    => RenderBoundsContract.Create(
                        static value => new Rect(
                            value.X + new OffsetView().Value, value.Y, value.Width, value.Height),
                        static value => value);
            }
            """);

        Assert.That(
            diagnostics.Select(static d => d.Id),
            Does.Contain("BESG004"),
            "a getter is a body the callback runs as surely as a method is");
    }

    [Test]
    public void AStaticLambdaReadingAnIndexerThatReadsAMutableStatic_IsReported()
    {
        ImmutableArray<Diagnostic> diagnostics = Analyze("""
            using Beutl.Graphics;
            using Beutl.Graphics.Rendering;

            internal static class Settings
            {
                public static float Offset;
            }

            internal sealed class OffsetTable
            {
                public float this[int index] => Settings.Offset;
            }

            internal static class Author
            {
                public static RenderBoundsContract Build()
                    => RenderBoundsContract.Create(
                        static value => new Rect(
                            value.X + new OffsetTable()[0], value.Y, value.Width, value.Height),
                        static value => value);
            }
            """);

        Assert.That(
            diagnostics.Select(static d => d.Id),
            Does.Contain("BESG004"),
            "an indexer runs a getter body the source never spells a name for");
    }

    [Test]
    public void AStaticLambdaUsingACollectionInitializerWhoseAddReadsAMutableStatic_IsReported()
    {
        ImmutableArray<Diagnostic> diagnostics = Analyze("""
            using System;
            using System.Collections;
            using Beutl.Graphics;
            using Beutl.Graphics.Rendering;

            internal static class Settings
            {
                public static float Offset;
            }

            internal sealed class BoundsBuilder : IEnumerable
            {
                public Rect Bounds;

                public void Add(Rect value)
                    => Bounds = new Rect(
                        value.X + Settings.Offset, value.Y, value.Width, value.Height);

                public IEnumerator GetEnumerator() => throw new NotSupportedException();
            }

            internal static class Author
            {
                public static RenderBoundsContract Build()
                    => RenderBoundsContract.Create(
                        static value => new BoundsBuilder { value }.Bounds,
                        static value => value);
            }
            """);

        Assert.That(
            diagnostics.Select(static d => d.Id),
            Does.Contain("BESG004"),
            "a collection initialiser runs an Add body the source never spells a name for");
    }

    [Test]
    public void AStaticLambdaUsingAMultiArgumentCollectionInitializerElementWhoseAddReadsAMutableStatic_IsReported()
    {
        ImmutableArray<Diagnostic> diagnostics = Analyze("""
            using System;
            using System.Collections;
            using Beutl.Graphics;
            using Beutl.Graphics.Rendering;

            internal static class Settings
            {
                public static float Offset;
            }

            internal sealed class BoundsBuilder : IEnumerable
            {
                public Rect Bounds;

                public void Add(float x, float y)
                    => Bounds = new Rect(x + Settings.Offset, y, 1f, 1f);

                public IEnumerator GetEnumerator() => throw new NotSupportedException();
            }

            internal static class Author
            {
                public static RenderBoundsContract Build()
                    => RenderBoundsContract.Create(
                        static value => new BoundsBuilder { { value.X, value.Y } }.Bounds,
                        static value => value);
            }
            """);

        Assert.That(
            diagnostics.Select(static d => d.Id),
            Does.Contain("BESG004"),
            "the multi-argument element form runs the same Add and has to be read the same way");
    }

    [Test]
    public void AStaticLambdaUsingACollectionInitializerWhoseAddReadsNothingStatic_IsNotReported()
    {
        ImmutableArray<Diagnostic> diagnostics = Analyze("""
            using System;
            using System.Collections;
            using Beutl.Graphics;
            using Beutl.Graphics.Rendering;

            internal static class Settings
            {
                public static float Offset;
            }

            internal sealed class BoundsBuilder : IEnumerable
            {
                public Rect Bounds;

                public void Add(Rect value) => Bounds = value;

                public IEnumerator GetEnumerator() => throw new NotSupportedException();
            }

            internal static class Author
            {
                public static RenderBoundsContract Build()
                    => RenderBoundsContract.Create(
                        static value => new BoundsBuilder { value }.Bounds,
                        static value => value);
            }
            """);

        Assert.That(
            diagnostics.Select(static d => d.Id),
            Is.Empty,
            "an Add that reads only what it was handed answers the same way twice");
    }

    [Test]
    public void AStaticLambdaUsingACollectionInitializerOnAMemberItDidNotCreate_IsNotReported()
    {
        ImmutableArray<Diagnostic> diagnostics = Analyze("""
            using System;
            using System.Collections;
            using Beutl.Graphics;
            using Beutl.Graphics.Rendering;

            internal static class Settings
            {
                public static float Offset;
            }

            internal class BoundsBuilder : IEnumerable
            {
                public Rect Bounds;

                public virtual void Add(Rect value)
                    => Bounds = new Rect(
                        value.X + Settings.Offset, value.Y, value.Width, value.Height);

                public IEnumerator GetEnumerator() => throw new NotSupportedException();
            }

            internal sealed class Owner
            {
                public BoundsBuilder Builder { get; } = new();
            }

            internal static class Author
            {
                public static RenderBoundsContract Build()
                    => RenderBoundsContract.Create(
                        static value => new Owner { Builder = { value } }.Builder.Bounds,
                        static value => value);
            }
            """);

        Assert.That(
            diagnostics.Select(static d => d.Id),
            Is.Empty,
            "the callback did not make this receiver, so what its Add runs is not read off the call site");
    }

    [Test]
    public void AStaticLambdaCallingAnInstanceMethodOverItsArguments_IsNotReported()
    {
        ImmutableArray<Diagnostic> diagnostics = Analyze("""
            using Beutl.Graphics;
            using Beutl.Graphics.Rendering;

            internal sealed class Scaler
            {
                private readonly float _factor;

                public Scaler(float factor) => _factor = factor;

                public float Scale(float value) => value * _factor;
            }

            internal static class Author
            {
                public static RenderBoundsContract Build()
                    => RenderBoundsContract.Create(
                        static value => new Rect(
                            new Scaler(2f).Scale(value.X), value.Y, value.Width, value.Height),
                        static value => value);
            }
            """);

        Assert.That(
            diagnostics.Select(static d => d.Id),
            Is.Empty,
            "a helper reading its own arguments and fields answers the same way twice");
    }

    [Test]
    [TestCase("public")]
    [TestCase("public virtual")]
    public void AStaticLambdaCallingAMethodOnAReceiverItDidNotCreate_IsNotReported(string modifiers)
    {
        ImmutableArray<Diagnostic> diagnostics = Analyze($$"""
            using Beutl.Graphics;
            using Beutl.Graphics.Rendering;

            internal static class Settings
            {
                public static float Offset;
            }

            internal class Shifter
            {
                {{modifiers}} float Shift(float value) => value + Settings.Offset;
            }

            internal static class Author
            {
                private static float Apply(Shifter shifter, float value) => shifter.Shift(value);

                public static RenderBoundsContract Build()
                    => RenderBoundsContract.Create(
                        static value => new Rect(
                            Apply(new Shifter(), value.X), value.Y, value.Width, value.Height),
                        static value => value);
            }
            """);

        Assert.That(
            diagnostics.Select(static d => d.Id),
            Is.Empty,
            "the callback did not make this receiver, so what it carries is not read off the call site");
    }

    [Test]
    public void AStaticLambdaCallingAMethodOnAStaticReadonlyStatelessHelperThatReadsAMutableStatic_IsReported()
    {
        ImmutableArray<Diagnostic> diagnostics = Analyze("""
            using Beutl.Graphics;
            using Beutl.Graphics.Rendering;

            internal static class Settings
            {
                public static float Offset;
            }

            internal sealed class Shifter
            {
                public float Shift(float value) => value + Settings.Offset;
            }

            internal static class Helpers
            {
                public static readonly Shifter Shared = new Shifter();
            }

            internal static class Author
            {
                public static RenderBoundsContract Build()
                    => RenderBoundsContract.Create(
                        static value => new Rect(
                            Helpers.Shared.Shift(value.X), value.Y, value.Width, value.Height),
                        static value => value);
            }
            """);

        Assert.That(
            diagnostics.Select(static d => d.Id),
            Does.Contain("BESG004"),
            "a singleton held in a readonly field is an instance whose exact type and whose making are "
            + "both readable, so the body it runs is the body that runs");
    }

    [Test]
    public void ANodeLambdaCallingAReadonlyFieldHelperThatReadsAMutableStatic_IsReported()
    {
        ImmutableArray<Diagnostic> diagnostics = Analyze("""
            using Beutl.Graphics;
            using Beutl.Graphics.Rendering;

            internal static class Settings
            {
                public static float Offset;
            }

            internal sealed class Shifter
            {
                public float Shift(float value) => value + Settings.Offset;
            }

            internal sealed class ShiftedNode : RenderNode
            {
                private readonly Shifter _shifter = new Shifter();

                public RenderBoundsContract Build()
                    => RenderBoundsContract.Create(
                        value => new Rect(
                            _shifter.Shift(value.X), value.Y, value.Width, value.Height),
                        value => value);
            }
            """);

        Assert.That(
            diagnostics.Select(static d => d.Id),
            Does.Not.Contain("BESG003"),
            "the lambda reads its own node and nothing else, which is the one reader the capture rule "
            + "admits");

        Assert.That(
            diagnostics.Select(static d => d.Id),
            Does.Contain("BESG004"),
            "admitting the node is a permission to read the node, not a permission to reach a mutable "
            + "static through a helper the node holds");
    }

    [Test]
    public void ANodeLambdaCallingAReadonlyFieldHelperWhoseConstructorReadsAMutableStatic_IsNotReported()
    {
        ImmutableArray<Diagnostic> diagnostics = Analyze("""
            using Beutl.Graphics;
            using Beutl.Graphics.Rendering;

            internal static class Settings
            {
                public static float Offset;
            }

            internal sealed class Shifter
            {
                private readonly float _offset;

                public Shifter() => _offset = Settings.Offset;

                public float Shift(float value) => value + _offset;
            }

            internal sealed class ShiftedNode : RenderNode
            {
                private readonly Shifter _shifter = new Shifter();

                public RenderBoundsContract Build()
                    => RenderBoundsContract.Create(
                        value => new Rect(
                            _shifter.Shift(value.X), value.Y, value.Width, value.Height),
                        value => value);
            }
            """);

        Assert.That(
            diagnostics.Select(static d => d.Id),
            Does.Not.Contain("BESG004"),
            "the constructor ran once before the first recording, so what it read is the same value at "
            + "every recording and cannot be what makes the callback answer differently");
    }

    [Test]
    public void AStaticLambdaReachingASingletonWhoseConstructorReadsAMutableStatic_IsNotReported()
    {
        ImmutableArray<Diagnostic> diagnostics = Analyze("""
            using Beutl.Graphics;
            using Beutl.Graphics.Rendering;

            internal static class Settings
            {
                public static float Offset;
            }

            internal sealed class Shifter
            {
                private readonly float _offset;

                public Shifter() => _offset = Settings.Offset;

                public float Shift(float value) => value + _offset;
            }

            internal static class Helpers
            {
                public static readonly Shifter Shared = new Shifter();
            }

            internal static class Author
            {
                public static RenderBoundsContract Build()
                    => RenderBoundsContract.Create(
                        static value => new Rect(
                            Helpers.Shared.Shift(value.X), value.Y, value.Width, value.Height),
                        static value => value);
            }
            """);

        Assert.That(
            diagnostics.Select(static d => d.Id),
            Does.Not.Contain("BESG004"),
            "a value the static initialiser froze before the first recording is the same value at the "
            + "second, whatever the static it was read from does in between");
    }

    [Test]
    public void AStaticLambdaHoldingAHelperInALocalWhoseConstructorReadsAMutableStatic_IsReported()
    {
        ImmutableArray<Diagnostic> diagnostics = Analyze("""
            using Beutl.Graphics;
            using Beutl.Graphics.Rendering;

            internal static class Settings
            {
                public static float Offset;
            }

            internal sealed class Shifter
            {
                private readonly float _offset;

                public Shifter() => _offset = Settings.Offset;

                public float Shift(float value) => value + _offset;
            }

            internal static class Author
            {
                public static RenderBoundsContract Build()
                    => RenderBoundsContract.Create(
                        static value =>
                        {
                            Shifter shifter = new Shifter();
                            return new Rect(shifter.Shift(value.X), value.Y, value.Width, value.Height);
                        },
                        static value => value);
            }
            """);

        Assert.That(
            diagnostics.Select(static d => d.Id),
            Does.Contain("BESG004"),
            "the creation the local names is written inside the callback, so its constructor runs again "
            + "at every recording");
    }

    [Test]
    public void AStaticLambdaReachingAHelperThroughAGetOnlyPropertyAlias_IsReported()
    {
        ImmutableArray<Diagnostic> diagnostics = Analyze("""
            using Beutl.Graphics;
            using Beutl.Graphics.Rendering;

            internal static class Settings
            {
                public static float Offset;
            }

            internal sealed class Shifter
            {
                public float Shift(float value) => value + Settings.Offset;
            }

            internal static class Helpers
            {
                private static readonly Shifter s_shared = new Shifter();

                public static Shifter Shared => s_shared;
            }

            internal static class Author
            {
                public static RenderBoundsContract Build()
                    => RenderBoundsContract.Create(
                        static value => new Rect(
                            Helpers.Shared.Shift(value.X), value.Y, value.Width, value.Height),
                        static value => value);
            }
            """);

        Assert.That(
            diagnostics.Select(static d => d.Id),
            Does.Contain("BESG004"),
            "the getter hands back the field and nothing else, so the instance the call runs on is as "
            + "exactly known as one the expression makes");
    }

    [Test]
    public void AGetOnlyPropertyAliasToAStatelessHelper_IsNotReported()
    {
        ImmutableArray<Diagnostic> diagnostics = Analyze("""
            using Beutl.Graphics;
            using Beutl.Graphics.Rendering;

            internal sealed class Shifter
            {
                public float Shift(float value) => value + 1f;
            }

            internal static class Helpers
            {
                private static readonly Shifter s_shared = new Shifter();

                public static Shifter Shared => s_shared;
            }

            internal static class Author
            {
                public static RenderBoundsContract Build()
                    => RenderBoundsContract.Create(
                        static value => new Rect(
                            Helpers.Shared.Shift(value.X), value.Y, value.Width, value.Height),
                        static value => value);
            }
            """);

        Assert.That(
            diagnostics.Select(static d => d.Id),
            Is.Empty,
            "the hop is a way to reach a body, not a reason to report one");
    }

    [Test]
    public void AGetOnlyPropertyAliasToASettableField_IsNotFollowed()
    {
        ImmutableArray<Diagnostic> diagnostics = Analyze("""
            using Beutl.Graphics;
            using Beutl.Graphics.Rendering;

            internal static class Settings
            {
                public static float Offset;
            }

            internal sealed class Shifter
            {
                public float Shift(float value) => value + Settings.Offset;
            }

            internal static class Helpers
            {
                private static Shifter s_shared = new Shifter();

                public static Shifter Shared => s_shared;
            }

            internal static class Author
            {
                public static RenderBoundsContract Build()
                    => RenderBoundsContract.Create(
                        static value => new Rect(
                            Helpers.Shared.Shift(value.X), value.Y, value.Width, value.Height),
                        static value => value);
            }
            """);

        Assert.That(
            diagnostics.Select(static d => d.GetMessage()),
            Has.Exactly(1).Contains("the static property 'Helpers.Shared'"),
            "the getter is reported because a settable field can answer with a second instance");

        Assert.That(
            diagnostics,
            Has.Exactly(1).Items,
            "and that is the whole of it: the helper's body is not the body the getter was shown to run");
    }

    [Test]
    public void ANodeLambdaCallingAReadonlyFieldHelperAConstructorReplaces_IsNotReported()
    {
        ImmutableArray<Diagnostic> diagnostics = Analyze("""
            using Beutl.Graphics;
            using Beutl.Graphics.Rendering;

            internal static class Settings
            {
                public static float Offset;
            }

            internal class Shifter
            {
                public virtual float Shift(float value) => value + Settings.Offset;
            }

            internal sealed class QuietShifter : Shifter
            {
                public override float Shift(float value) => value;
            }

            internal sealed class ShiftedNode : RenderNode
            {
                private readonly Shifter _shifter = new Shifter();

                public ShiftedNode() => _shifter = new QuietShifter();

                public RenderBoundsContract Build()
                    => RenderBoundsContract.Create(
                        value => new Rect(
                            _shifter.Shift(value.X), value.Y, value.Width, value.Height),
                        value => value);
            }
            """);

        Assert.That(
            diagnostics.Select(static d => d.Id),
            Does.Not.Contain("BESG004"),
            "a constructor that writes the field puts an instance there the initialiser does not name, so "
            + "the initialiser is not evidence of what the callback runs");
    }

    [Test]
    public void ANodeLambdaCallingAReadonlyFieldWhoseOverrideReadsAMutableStatic_IsReported()
    {
        ImmutableArray<Diagnostic> diagnostics = Analyze("""
            using Beutl.Graphics;
            using Beutl.Graphics.Rendering;

            internal static class Settings
            {
                public static float Offset;
            }

            internal class Shifter
            {
                public virtual float Shift(float value) => value;
            }

            internal sealed class LoudShifter : Shifter
            {
                public override float Shift(float value) => value + Settings.Offset;
            }

            internal sealed class ShiftedNode : RenderNode
            {
                private readonly Shifter _shifter = new LoudShifter();

                public RenderBoundsContract Build()
                    => RenderBoundsContract.Create(
                        value => new Rect(
                            _shifter.Shift(value.X), value.Y, value.Width, value.Height),
                        value => value);
            }
            """);

        Assert.That(
            diagnostics.Select(static d => d.Id),
            Does.Contain("BESG004"),
            "the field holds an instance made as LoudShifter for its whole life, so the override is what "
            + "the call runs and the declaration it binds to is not evidence of anything");
    }

    /// <remarks>
    /// The control for the case above: the same spelling with the read on the other side of the override,
    /// which reports only if the walk answers to the shape rather than to the body it runs.
    /// </remarks>
    [Test]
    public void ANodeLambdaCallingAReadonlyFieldWhoseOverrideReadsNothingStatic_IsNotReported()
    {
        ImmutableArray<Diagnostic> diagnostics = Analyze("""
            using Beutl.Graphics;
            using Beutl.Graphics.Rendering;

            internal static class Settings
            {
                public static float Offset;
            }

            internal class Shifter
            {
                public virtual float Shift(float value) => value + Settings.Offset;
            }

            internal sealed class QuietShifter : Shifter
            {
                public override float Shift(float value) => value;
            }

            internal sealed class ShiftedNode : RenderNode
            {
                private readonly Shifter _shifter = new QuietShifter();

                public RenderBoundsContract Build()
                    => RenderBoundsContract.Create(
                        value => new Rect(
                            _shifter.Shift(value.X), value.Y, value.Width, value.Height),
                        value => value);
            }
            """);

        Assert.That(
            diagnostics.Select(static d => d.Id),
            Does.Not.Contain("BESG004"),
            "the override the created instance runs reads nothing static, and the base body it replaces is "
            + "not a body the callback ever reaches");
    }

    [Test]
    public void ANodeLambdaReadingAReadonlyFieldWhosePropertyOverrideReadsAMutableStatic_IsReported()
    {
        ImmutableArray<Diagnostic> diagnostics = Analyze("""
            using Beutl.Graphics;
            using Beutl.Graphics.Rendering;

            internal static class Settings
            {
                public static float Offset;
            }

            internal class Shifter
            {
                public virtual float Shift => 0f;
            }

            internal sealed class LoudShifter : Shifter
            {
                public override float Shift => Settings.Offset;
            }

            internal sealed class ShiftedNode : RenderNode
            {
                private readonly Shifter _shifter = new LoudShifter();

                public RenderBoundsContract Build()
                    => RenderBoundsContract.Create(
                        value => new Rect(
                            value.X + _shifter.Shift, value.Y, value.Width, value.Height),
                        value => value);
            }
            """);

        Assert.That(
            diagnostics.Select(static d => d.Id),
            Does.Contain("BESG004"),
            "a getter dispatches the same way a method does, so reading through the base declaration reads "
            + "the override's body");
    }

    [Test]
    public void ANodeLambdaCallingAReadonlyFieldDeclaredAsAnInterfaceItImplements_IsReported()
    {
        ImmutableArray<Diagnostic> diagnostics = Analyze("""
            using Beutl.Graphics;
            using Beutl.Graphics.Rendering;

            internal static class Settings
            {
                public static float Offset;
            }

            internal interface IShifter
            {
                float Shift(float value);
            }

            internal sealed class Shifter : IShifter
            {
                public float Shift(float value) => value + Settings.Offset;
            }

            internal sealed class ShiftedNode : RenderNode
            {
                private readonly IShifter _shifter = new Shifter();

                public RenderBoundsContract Build()
                    => RenderBoundsContract.Create(
                        value => new Rect(
                            _shifter.Shift(value.X), value.Y, value.Width, value.Height),
                        value => value);
            }
            """);

        Assert.That(
            diagnostics.Select(static d => d.Id),
            Does.Contain("BESG004"),
            "an interface declaration has no body to read, and the implementation the made instance "
            + "carries does");
    }

    [Test]
    public void AStaticLambdaCallingAMethodOnAReadonlyFieldOfAReceiverItWasHanded_IsNotReported()
    {
        ImmutableArray<Diagnostic> diagnostics = Analyze("""
            using Beutl.Graphics;
            using Beutl.Graphics.Rendering;

            internal static class Settings
            {
                public static float Offset;
            }

            internal sealed class Shifter
            {
                public float Shift(float value) => value + Settings.Offset;
            }

            internal sealed class Toolbox
            {
                public readonly Shifter Shifter = new Shifter();
            }

            internal static class Author
            {
                private static float Apply(Toolbox toolbox, float value) => toolbox.Shifter.Shift(value);

                public static RenderBoundsContract Build()
                    => RenderBoundsContract.Create(
                        static value => new Rect(
                            Apply(new Toolbox(), value.X), value.Y, value.Width, value.Height),
                        static value => value);
            }
            """);

        Assert.That(
            diagnostics.Select(static d => d.Id),
            Is.Empty,
            "the callback did not make this receiver, and what it holds in a readonly field is still its "
            + "own state and not something read off the call site");
    }

    [Test]
    public void AStaticLambdaConditionallyCallingAMethodOnAFreshHelperThatReadsAMutableStatic_IsReported()
    {
        ImmutableArray<Diagnostic> diagnostics = Analyze("""
            using Beutl.Graphics;
            using Beutl.Graphics.Rendering;

            internal static class Settings
            {
                public static float Offset;
            }

            internal sealed class Shifter
            {
                public float Shift(float value) => value + Settings.Offset;
            }

            internal static class Author
            {
                public static RenderBoundsContract Build()
                    => RenderBoundsContract.Create(
                        static value => new Rect(
                            new Shifter()?.Shift(value.X) ?? value.X,
                            value.Y,
                            value.Width,
                            value.Height),
                        static value => value);
            }
            """);

        Assert.That(
            diagnostics.Select(static d => d.Id),
            Does.Contain("BESG004"),
            "the chain still makes the instance it runs on, however the call is spelled");
    }

    [Test]
    public void AStaticLambdaConditionallyCallingAMethodOnAReceiverItDidNotCreate_IsNotReported()
    {
        ImmutableArray<Diagnostic> diagnostics = Analyze("""
            using Beutl.Graphics;
            using Beutl.Graphics.Rendering;

            internal static class Settings
            {
                public static float Offset;
            }

            internal sealed class Shifter
            {
                public float Shift(float value) => value + Settings.Offset;
            }

            internal static class Author
            {
                private static float Apply(Shifter shifter, float value)
                    => shifter?.Shift(value) ?? value;

                public static RenderBoundsContract Build()
                    => RenderBoundsContract.Create(
                        static value => new Rect(
                            Apply(new Shifter(), value.X), value.Y, value.Width, value.Height),
                        static value => value);
            }
            """);

        Assert.That(
            diagnostics.Select(static d => d.Id),
            Is.Empty,
            "the callback did not make this receiver, so what it carries is not read off the call site");
    }

    [Test]
    public void AStaticLambdaConditionallyCallingAMethodOverItsArguments_IsNotReported()
    {
        ImmutableArray<Diagnostic> diagnostics = Analyze("""
            using Beutl.Graphics;
            using Beutl.Graphics.Rendering;

            internal sealed class Scaler
            {
                private readonly float _factor;

                public Scaler(float factor) => _factor = factor;

                public float Scale(float value) => value * _factor;
            }

            internal static class Author
            {
                public static RenderBoundsContract Build()
                    => RenderBoundsContract.Create(
                        static value => new Rect(
                            new Scaler(2f)?.Scale(value.X) ?? value.X,
                            value.Y,
                            value.Width,
                            value.Height),
                        static value => value);
            }
            """);

        Assert.That(
            diagnostics.Select(static d => d.Id),
            Is.Empty,
            "a helper reading its own arguments and fields answers the same way twice");
    }

    [Test]
    public void AStaticLambdaCallingASourceExtensionThatReadsAMutableStatic_IsReported()
    {
        ImmutableArray<Diagnostic> diagnostics = Analyze("""
            using Beutl.Graphics;
            using Beutl.Graphics.Rendering;

            internal static class Settings
            {
                public static float Offset;
            }

            internal static class RectExtensions
            {
                public static Rect Shift(this Rect value)
                    => new Rect(value.X + Settings.Offset, value.Y, value.Width, value.Height);
            }

            internal static class Author
            {
                public static RenderBoundsContract Build()
                    => RenderBoundsContract.Create(
                        static value => value.Shift(),
                        static value => value);
            }
            """);

        Assert.That(
            diagnostics.Select(static d => d.Id),
            Does.Contain("BESG004"),
            "the extension is a static method, so the read inside it is one the walk can reach without "
            + "knowing anything about the receiver");
    }

    [Test]
    public void AStaticLambdaCallingASourceExtensionInStaticFormThatReadsAMutableStatic_IsReported()
    {
        ImmutableArray<Diagnostic> diagnostics = Analyze("""
            using Beutl.Graphics;
            using Beutl.Graphics.Rendering;

            internal static class Settings
            {
                public static float Offset;
            }

            internal static class RectExtensions
            {
                public static Rect Shift(this Rect value)
                    => new Rect(value.X + Settings.Offset, value.Y, value.Width, value.Height);
            }

            internal static class Author
            {
                public static RenderBoundsContract Build()
                    => RenderBoundsContract.Create(
                        static value => RectExtensions.Shift(value),
                        static value => value);
            }
            """);

        Assert.That(diagnostics.Select(static d => d.Id), Does.Contain("BESG004"));
    }

    [Test]
    public void AStaticLambdaCallingASourceExtensionOverItsArguments_IsNotReported()
    {
        ImmutableArray<Diagnostic> diagnostics = Analyze("""
            using Beutl.Graphics;
            using Beutl.Graphics.Rendering;

            internal static class RectExtensions
            {
                public static Rect Inflate(this Rect value, float amount)
                    => new Rect(value.X - amount, value.Y - amount, value.Width, value.Height);
            }

            internal static class Author
            {
                public static RenderBoundsContract Build()
                    => RenderBoundsContract.Create(
                        static value => value.Inflate(2f),
                        static value => value);
            }
            """);

        Assert.That(
            diagnostics.Select(static d => d.Id),
            Is.Empty,
            "an extension reading only its own parameters answers the same way twice");
    }

    [Test]
    public void AStaticLambdaCallingAnExtensionWithNoSource_IsNotReported()
    {
        ImmutableArray<Diagnostic> diagnostics = AnalyzeWithLibrary(
            """
            namespace External.Library
            {
                using Beutl.Graphics;

                public static class RectExtensions
                {
                    public static float Offset;

                    public static Rect Shift(this Rect value)
                        => new Rect(value.X + Offset, value.Y, value.Width, value.Height);
                }
            }
            """,
            """
            using External.Library;
            using Beutl.Graphics;
            using Beutl.Graphics.Rendering;

            internal static class Author
            {
                public static RenderBoundsContract Build()
                    => RenderBoundsContract.Create(
                        static value => value.Shift(),
                        static value => value);
            }
            """);

        Assert.That(
            diagnostics.Select(static d => d.Id),
            Is.Empty,
            "nothing of that body is in this compilation, so the walk stops where it always stops");
    }

    [Test]
    public void AStaticLambdaDeclaringALocalFunctionItNeverCalls_IsNotReported()
    {
        ImmutableArray<Diagnostic> diagnostics = Analyze("""
            using Beutl.Graphics;
            using Beutl.Graphics.Rendering;

            internal static class Settings
            {
                public static float Offset;
            }

            internal static class Author
            {
                public static RenderBoundsContract Build()
                    => RenderBoundsContract.Create(
                        static value =>
                        {
                            static float Unused() => Settings.Offset;

                            return value;
                        },
                        static value => value);
            }
            """);

        Assert.That(
            diagnostics.Select(static d => d.Id),
            Is.Empty,
            "nothing calls it, so the callback answers the same way twice whatever that body names");
    }

    [Test]
    public void AStaticLambdaDeclaringALocalFunctionThatOnlyCallsItself_IsNotReported()
    {
        ImmutableArray<Diagnostic> diagnostics = Analyze("""
            using Beutl.Graphics;
            using Beutl.Graphics.Rendering;

            internal static class Settings
            {
                public static float Offset;
            }

            internal static class Author
            {
                public static RenderBoundsContract Build()
                    => RenderBoundsContract.Create(
                        static value =>
                        {
                            static float Unused(int depth)
                                => depth <= 0 ? Settings.Offset : Unused(depth - 1);

                            return value;
                        },
                        static value => value);
            }
            """);

        Assert.That(
            diagnostics.Select(static d => d.Id),
            Is.Empty,
            "the only call to it is its own, and the callback never makes the first one");
    }

    [Test]
    public void AStaticLambdaCallingANonStaticLocalFunctionThatReadsAMutableStatic_IsReported()
    {
        ImmutableArray<Diagnostic> diagnostics = Analyze("""
            using Beutl.Graphics;
            using Beutl.Graphics.Rendering;

            internal static class Settings
            {
                public static float Offset;
            }

            internal static class Author
            {
                public static RenderBoundsContract Build()
                    => RenderBoundsContract.Create(
                        static value =>
                        {
                            float Read() => value.X + Settings.Offset;

                            return new Rect(Read(), value.Y, value.Width, value.Height);
                        },
                        static value => value);
            }
            """);

        Assert.That(
            diagnostics.Select(static d => d.Id),
            Does.Contain("BESG004"),
            "the call runs that body whether or not the local function says static");
    }

    [Test]
    public void AStaticLambdaHoldingALambdaItNeverInvokes_IsNotReported()
    {
        ImmutableArray<Diagnostic> diagnostics = Analyze("""
            using System;
            using Beutl.Graphics;
            using Beutl.Graphics.Rendering;

            internal static class Settings
            {
                public static float Offset;
            }

            internal static class Author
            {
                public static RenderBoundsContract Build()
                    => RenderBoundsContract.Create(
                        static value =>
                        {
                            Func<float> unused = static () => Settings.Offset;

                            return value;
                        },
                        static value => value);
            }
            """);

        Assert.That(
            diagnostics.Select(static d => d.Id),
            Is.Empty,
            "the delegate is made and dropped, so that body is never a body the callback runs");
    }

    [Test]
    public void AStaticLambdaInvokingALambdaThatReadsAMutableStatic_IsReported()
    {
        ImmutableArray<Diagnostic> diagnostics = Analyze("""
            using System;
            using Beutl.Graphics;
            using Beutl.Graphics.Rendering;

            internal static class Settings
            {
                public static float Offset;
            }

            internal static class Author
            {
                public static RenderBoundsContract Build()
                    => RenderBoundsContract.Create(
                        static value =>
                        {
                            Func<float> read = static () => Settings.Offset;

                            return new Rect(read(), value.Y, value.Width, value.Height);
                        },
                        static value => value);
            }
            """);

        Assert.That(
            diagnostics.Select(static d => d.Id),
            Does.Contain("BESG004"),
            "the callback invokes it, so that read is one the callback makes");
    }

    [Test]
    public void AStaticLambdaPassingALambdaThatReadsAMutableStatic_IsReported()
    {
        ImmutableArray<Diagnostic> diagnostics = Analyze("""
            using System;
            using System.Linq;
            using Beutl.Graphics;
            using Beutl.Graphics.Rendering;

            internal static class Settings
            {
                public static float Offset;
            }

            internal static class Author
            {
                public static RenderBoundsContract Build()
                    => RenderBoundsContract.Create(
                        static value =>
                        {
                            float[] widths = [value.Width];

                            return new Rect(
                                widths.Select(static width => width + Settings.Offset).First(),
                                value.Y,
                                value.Width,
                                value.Height);
                        },
                        static value => value);
            }
            """);

        Assert.That(
            diagnostics.Select(static d => d.Id),
            Does.Contain("BESG004"),
            "the operator runs that body, and the rule cannot read the operator to find out how often");
    }

    [Test]
    public void AStaticLambdaDeconstructingAValueWhoseDeconstructReadsAMutableStatic_IsReported()
    {
        ImmutableArray<Diagnostic> diagnostics = Analyze("""
            using Beutl.Graphics;
            using Beutl.Graphics.Rendering;

            internal static class Settings
            {
                public static float Offset;
            }

            internal readonly struct BoundsState
            {
                public void Deconstruct(out float x, out float y)
                {
                    x = Settings.Offset;
                    y = 0f;
                }
            }

            internal static class Author
            {
                public static RenderBoundsContract Build()
                    => RenderBoundsContract.Create(
                        static value =>
                        {
                            var (x, y) = new BoundsState();

                            return new Rect(x, y, value.Width, value.Height);
                        },
                        static value => value);
            }
            """);

        Assert.That(
            diagnostics.Select(static d => d.Id),
            Does.Contain("BESG004"),
            "the deconstruction runs that body once per call, exactly as a named call would");
    }

    [Test]
    public void AStaticLambdaDeconstructingATuple_IsNotReported()
    {
        ImmutableArray<Diagnostic> diagnostics = Analyze("""
            using Beutl.Graphics;
            using Beutl.Graphics.Rendering;

            internal static class Author
            {
                public static RenderBoundsContract Build()
                    => RenderBoundsContract.Create(
                        static value =>
                        {
                            var (x, y) = (value.X, value.Y);

                            return new Rect(x, y, value.Width, value.Height);
                        },
                        static value => value);
            }
            """);

        Assert.That(
            diagnostics.Select(static d => d.Id),
            Is.Empty,
            "a tuple deconstruction runs no method at all, so there is nothing to follow");
    }

    [Test]
    public void AStaticLambdaDeconstructingAPositionalRecord_IsNotReported()
    {
        ImmutableArray<Diagnostic> diagnostics = Analyze("""
            using Beutl.Graphics;
            using Beutl.Graphics.Rendering;

            internal sealed record BoundsState(float X, float Y);

            internal static class Author
            {
                public static RenderBoundsContract Build()
                    => RenderBoundsContract.Create(
                        static value =>
                        {
                            var (x, y) = new BoundsState(1f, 2f);

                            return new Rect(x, y, value.Width, value.Height);
                        },
                        static value => value);
            }
            """);

        Assert.That(
            diagnostics.Select(static d => d.Id),
            Is.Empty,
            "nothing the compiler synthesised reads anything the rule has to prove");
    }

    [Test]
    public void AStaticLambdaDeconstructingAValueWhoseDeconstructReadsItsOwnFields_IsNotReported()
    {
        ImmutableArray<Diagnostic> diagnostics = Analyze("""
            using Beutl.Graphics;
            using Beutl.Graphics.Rendering;

            internal readonly struct BoundsState
            {
                private readonly float _x;
                private readonly float _y;

                public BoundsState(float x, float y)
                {
                    _x = x;
                    _y = y;
                }

                public void Deconstruct(out float x, out float y)
                {
                    x = _x;
                    y = _y;
                }
            }

            internal static class Author
            {
                public static RenderBoundsContract Build()
                    => RenderBoundsContract.Create(
                        static value =>
                        {
                            var (x, y) = new BoundsState(value.X, value.Y);

                            return new Rect(x, y, value.Width, value.Height);
                        },
                        static value => value);
            }
            """);

        Assert.That(
            diagnostics.Select(static d => d.Id),
            Is.Empty,
            "the body reads the instance the callback made and nothing static, which is what following a "
            + "Deconstruct is for");
    }

    [Test]
    public void AStaticLambdaDeconstructingInAForEachWhoseDeconstructReadsAMutableStatic_IsReported()
    {
        ImmutableArray<Diagnostic> diagnostics = Analyze("""
            using Beutl.Graphics;
            using Beutl.Graphics.Rendering;

            internal static class Settings
            {
                public static float Offset;
            }

            internal readonly struct BoundsState
            {
                public void Deconstruct(out float x, out float y)
                {
                    x = Settings.Offset;
                    y = 0f;
                }
            }

            internal static class Author
            {
                public static RenderBoundsContract Build()
                    => RenderBoundsContract.Create(
                        static value =>
                        {
                            float width = 0f;
                            foreach (var (x, y) in new BoundsState[1])
                                width += x + y;

                            return new Rect(value.X, value.Y, width, value.Height);
                        },
                        static value => value);
            }
            """);

        Assert.That(
            diagnostics.Select(static d => d.Id),
            Does.Contain("BESG004"),
            "the loop header runs that body once per element, which is more than once per call and not "
            + "less");
    }

    [Test]
    public void AStaticLambdaWhoseNestedDeconstructReadsAMutableStatic_IsReported()
    {
        ImmutableArray<Diagnostic> diagnostics = Analyze("""
            using Beutl.Graphics;
            using Beutl.Graphics.Rendering;

            internal static class Settings
            {
                public static float Offset;
            }

            internal readonly struct Inner
            {
                public void Deconstruct(out float x, out float y)
                {
                    x = Settings.Offset;
                    y = 0f;
                }
            }

            internal readonly struct Outer
            {
                public void Deconstruct(out float width, out Inner inner)
                {
                    width = 0f;
                    inner = default;
                }
            }

            internal static class Author
            {
                public static RenderBoundsContract Build()
                    => RenderBoundsContract.Create(
                        static value =>
                        {
                            var (width, (x, y)) = new Outer();

                            return new Rect(x, y, width, value.Height);
                        },
                        static value => value);
            }
            """);

        Assert.That(
            diagnostics.Select(static d => d.Id),
            Does.Contain("BESG004"),
            "the inner Deconstruct runs too, and a read moved one level in is still a read the callback "
            + "makes");
    }

    // The constructs below run members without naming them, and the rule does not follow them. A member
    // with a body in this compilation could read anything, so the rule says it did not look.
    private const string ListSource = """
        internal sealed class Widths
