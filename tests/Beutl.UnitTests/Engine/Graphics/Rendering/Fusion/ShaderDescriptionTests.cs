using System.Buffers.Binary;
using System.Numerics;
using Beutl.Graphics;
using Beutl.Graphics.Effects;
using Beutl.Graphics.Rendering;
using Beutl.Graphics.Shaders;
using Beutl.Media;
using SkiaSharp;

namespace Beutl.UnitTests.Engine.Graphics.Rendering.Fusion;

[TestFixture]
public sealed class ShaderDescriptionTests
{
    private const string IdentityCurrentPixel = "half4 apply(half4 color) { return color; }";

    [Test]
    public void CurrentPixel_NormalizesSourceAndRejectsUnsafeGrammar()
    {
        ShaderDescription first = ShaderDescription.CurrentPixel(
            "\r\nhalf4 apply(half4 color) {\r\n    return color;\r\n}\r\n");
        ShaderDescription second = ShaderDescription.CurrentPixel(
            "half4 apply(half4 color) {\n    return color;\n}");

        Assert.Multiple(() =>
        {
            Assert.That(first.Kind, Is.EqualTo(ShaderDescriptionKind.CurrentPixel));
            Assert.That(first.Source.Text, Is.EqualTo(second.Source.Text));
            Assert.That(first.Source.IdentityHash, Is.EqualTo(second.Source.IdentityHash));
            Assert.That(first.Bounds, Is.EqualTo(RenderBoundsContract.Identity));
        });

        string[] invalidSources =
        [
            "half4 main(float2 coord) { return half4(1); }",
            "half4 apply(half4 pixel) { return pixel; }",
            "half4 apply(half4 color) { return half4(sk_FragCoord.xy, 0, 1); }",
            "uniform shader src; half4 apply(half4 color) { return src.eval(color.rg); }",
            "uniform float left, right; half4 apply(half4 color) { return color; }",
            "struct Payload { float value; }; half4 apply(half4 color) { return color; }",
            "half4 apply(half4 color) { return color; } half4 apply(half4 color) { return color; }",
        ];

        foreach (string source in invalidSources)
        {
            Assert.That(
                () => ShaderDescription.CurrentPixel(source),
                Throws.TypeOf<ArgumentException>(),
                source);
        }
    }

    [Test]
    public void CurrentPixel_SpirvProgramIdentityIncludesTheNativeSource()
    {
        const string sksl = "half4 apply(half4 color) { return color; }";
        const string glsl =
            "#version 450\nlayout(location=0) out vec4 color; void main() { color = vec4(1); }";
        var firstLowering = new SpirvShaderLowering(
            glsl,
            []);
        var equivalentLowering = new SpirvShaderLowering(
            glsl,
            []);
        var differentLowering = new SpirvShaderLowering(
            "#version 450\nlayout(location=0) out vec4 color; void main() { color = vec4(0); }",
            []);
        SkslSource source = new(sksl, ShaderDescriptionKind.CurrentPixel);
        ShaderDescription first = ShaderDescription.CurrentPixel(source, firstLowering, bindings: null);
        ShaderDescription equivalent = ShaderDescription.CurrentPixel(source, equivalentLowering, bindings: null);
        ShaderDescription different = ShaderDescription.CurrentPixel(source, differentLowering, bindings: null);

        Assert.Multiple(() =>
        {
            Assert.That(first.SpirvLowering!.ProgramIdentity,
                Is.EqualTo(equivalent.SpirvLowering!.ProgramIdentity));
            Assert.That(first.SpirvLowering.ProgramIdentity,
                Is.Not.EqualTo(different.SpirvLowering!.ProgramIdentity));
        });
    }

    [Test]
    public void LumaColor_ReusesOneSkslDescriptionWithoutNativeLowering()
    {
        ShaderDescription first = BuiltInColorFilterShader.LumaColor();
        ShaderDescription second = BuiltInColorFilterShader.LumaColor();

        Assert.Multiple(() =>
        {
            Assert.That(first, Is.SameAs(second));
            Assert.That(first.SpirvLowering, Is.Null);
        });
    }

    [Test]
    public void SpirvLowering_RejectsDuplicateAndInvalidPushConstantOffsets()
    {
        const string glsl =
            "#version 450\nlayout(location=0) out vec4 color; void main() { color = vec4(1); }";

        Assert.Multiple(() =>
        {
            Assert.That(
                () => new SpirvShaderLowering(
                    glsl,
                    [new SpirvPushConstantBinding("value", 16), new SpirvPushConstantBinding("value", 20)]),
                Throws.TypeOf<ArgumentException>());
            Assert.That(
                () => new SpirvShaderLowering(
                    glsl,
                    [new SpirvPushConstantBinding("value", SpirvPushConstants.UserByteOffset - 4)]),
                Throws.TypeOf<ArgumentException>());
            Assert.That(
                () => new SpirvShaderLowering(
                    glsl,
                    [new SpirvPushConstantBinding("value", SpirvPushConstants.UserByteOffset + 2)]),
                Throws.TypeOf<ArgumentException>());
        });
    }

    [Test]
    public void CurrentPixel_SpirvLoweringRequiresOneMatchingMappingPerUniform()
    {
        const string source =
            "uniform float value; half4 apply(half4 color) { return color * value; }";

        Assert.Multiple(() =>
        {
            Assert.That(
                () => CreateSpirvDescription(source, [], bindings => bindings.Uniform("value", 1f)),
                Throws.TypeOf<ArgumentException>());
            Assert.That(
                () => CreateSpirvDescription(
                    source,
                    [new SpirvPushConstantBinding("other", SpirvPushConstants.UserByteOffset)],
                    bindings => bindings.Uniform("value", 1f)),
                Throws.TypeOf<ArgumentException>());
        });
    }

    [Test]
    public void CurrentPixel_SpirvLoweringRejectsOverlappingOrInvalidLayouts()
    {
        Assert.Multiple(() =>
        {
            Assert.That(
                () => CreateSpirvDescription(
                    "uniform float left; uniform float right; "
                    + "half4 apply(half4 color) { return color * left * right; }",
                    [
                        new SpirvPushConstantBinding("left", SpirvPushConstants.UserByteOffset),
                        new SpirvPushConstantBinding("right", SpirvPushConstants.UserByteOffset),
                    ],
                    bindings =>
                    {
                        bindings.Uniform("left", 1f);
                        bindings.Uniform("right", 1f);
                    }),
                Throws.TypeOf<ArgumentException>());
            Assert.That(
                () => CreateSpirvDescription(
                    "uniform float value; half4 apply(half4 color) { return color * value; }",
                    [new SpirvPushConstantBinding("value", SpirvPushConstants.ByteSize)],
                    bindings => bindings.Uniform("value", 1f)),
                Throws.TypeOf<ArgumentException>());
            Assert.That(
                () => CreateSpirvDescription(
                    "uniform float2 value; half4 apply(half4 color) { return color * value.x; }",
                    [new SpirvPushConstantBinding("value", SpirvPushConstants.UserByteOffset + 4)],
                    bindings => bindings.Uniform("value", Vector2.One)),
                Throws.TypeOf<ArgumentException>());
        });
    }

    [Test]
    public void SpirvLowering_BindsDirectUniformCanonicalValues()
    {
        ShaderDescription description = CreateSpirvDescription(
            "uniform float gain; uniform float2 offset; "
            + "half4 apply(half4 color) { return color * gain + half4(offset, 0, 0); }",
            [
                new SpirvPushConstantBinding("gain", SpirvPushConstants.UserByteOffset),
                new SpirvPushConstantBinding("offset", SpirvPushConstants.UserByteOffset + 8),
            ],
            bindings =>
            {
                bindings.Uniform("gain", 0.5f);
                bindings.Uniform("offset", new Vector2(1.25f, -2.5f));
            });

        SpirvPushConstants constants = description.SpirvLowering!.Bind(
            description,
            context: null,
            new PixelPoint(7, -3));
        ReadOnlySpan<byte> bytes = constants;
        int sourceX = BinaryPrimitives.ReadInt32LittleEndian(bytes);
        int sourceY = BinaryPrimitives.ReadInt32LittleEndian(bytes[sizeof(int)..]);
        float gain = ReadSingle(bytes, SpirvPushConstants.UserByteOffset);
        float offsetX = ReadSingle(bytes, SpirvPushConstants.UserByteOffset + 8);
        float offsetY = ReadSingle(bytes, SpirvPushConstants.UserByteOffset + 12);

        Assert.Multiple(() =>
        {
            Assert.That(description.HasExecutionContextBinder, Is.False);
            Assert.That(sourceX, Is.EqualTo(7));
            Assert.That(sourceY, Is.EqualTo(-3));
            Assert.That(gain, Is.EqualTo(0.5f));
            Assert.That(offsetX, Is.EqualTo(1.25f));
            Assert.That(offsetY, Is.EqualTo(-2.5f));
        });
    }

    [Test]
    public void SpirvLowering_CustomUniformBinderUsesAndInvalidatesExecutionContext()
    {
        ShaderUniformWriter? retainedWriter = null;
        ShaderExecutionContext? retainedContext = null;
        ShaderDescription description = CreateSpirvDescription(
            "uniform float gain; half4 apply(half4 color) { return color * gain; }",
            [new SpirvPushConstantBinding("gain", SpirvPushConstants.UserByteOffset)],
            bindings => bindings.Uniform(
                "gain",
                0.5f,
                (writer, value, execution) =>
                {
                    retainedWriter = writer;
                    retainedContext = execution;
                    writer.Set(value * execution.OutputScale);
                }));
        var token = new RenderExecutionSessionToken();
        var context = new ShaderExecutionContext(
            token,
            new Rect(0, 0, 10, 10),
            new Rect(0, 0, 10, 10),
            new Rect(0, 0, 10, 10),
            new PixelRect(0, 0, 10, 10),
            default,
            EffectiveScale.At(1),
            outputScale: 3,
            workingScale: 1,
            maxWorkingScale: 3,
            intent: RenderIntent.Preview,
            purpose: RenderRequestPurpose.Frame);

        SpirvPushConstants constants = token.RunAndComplete(
            () => description.SpirvLowering!.Bind(
                description,
                context,
                new PixelPoint(2, 4)));
        ReadOnlySpan<byte> bytes = constants;
        float gain = ReadSingle(bytes, SpirvPushConstants.UserByteOffset);

        Assert.Multiple(() =>
        {
            Assert.That(description.HasExecutionContextBinder, Is.True);
            Assert.That(gain, Is.EqualTo(1.5f));
            Assert.That(retainedWriter, Is.Not.Null);
            Assert.That(retainedContext, Is.SameAs(context));
            Assert.That(() => retainedWriter!.Set(1f), Throws.TypeOf<InvalidOperationException>());
            Assert.That(() => _ = retainedContext!.OutputBounds, Throws.TypeOf<InvalidOperationException>());
        });
    }

    private static float ReadSingle(ReadOnlySpan<byte> bytes, int offset)
        => BitConverter.Int32BitsToSingle(BinaryPrimitives.ReadInt32LittleEndian(bytes[offset..]));

    private static ShaderDescription CreateSpirvDescription(
        string source,
        IReadOnlyList<SpirvPushConstantBinding> mappings,
        Action<ShaderBindingBuilder> bindings)
        => ShaderDescription.CurrentPixel(
            new SkslSource(source, ShaderDescriptionKind.CurrentPixel),
            new SpirvShaderLowering(
                "#version 450\nlayout(location=0) out vec4 color; void main() { color = vec4(1); }",
                mappings),
            bindings);

    [Test]
    public void CurrentPixel_AcceptsOnlyRenameSafeValueDerivedGrammar()
    {
        using var registry = new RenderRequestResourceRegistry();
        RenderResource<object> resource = registry.RegisterBorrowed(new object());
        ShaderDescription description = ShaderDescription.CurrentPixel(
            """
            uniform float gain;
            uniform float2 offset;
            uniform shader lut;
            const float bias = 0.125;
            const float weights[2] = float[2](0.25, 0.75);

            half3 adjust(half3 value, float amount)
            {
                half3 adjusted = clamp(value * amount + bias, 0.0, 1.0);
                return adjusted;
            }

            half4 apply(half4 color)
            {
                float2 lookup = color.rg + offset;
                half3 rgb = adjust(color.rgb, gain) * weights[0] + color.rgb * weights[1];
                return half4(lut.eval(lookup).rgb * rgb, color.a);
            }
            """,
            bindings =>
            {
                bindings.Uniform("gain", 0.5f);
                bindings.Uniform("offset", Vector2.Zero);
                bindings.Resource(
                    "lut",
                    resource,
                    ShaderResourceCoordinateSpace.Value,
                    static (writer, _, _) => writer.Set(SKShader.CreateColor(StableColors.White)));
            });

        Assert.Multiple(() =>
        {
            Assert.That(description.Kind, Is.EqualTo(ShaderDescriptionKind.CurrentPixel));
            Assert.That(description.Uniforms, Has.Count.EqualTo(2));
            Assert.That(description.Resources, Has.Count.EqualTo(1));
        });
    }

    [TestCase("float leaked; half4 apply(half4 color) { return color; }")]
    [TestCase("layout(color) uniform half4 tint; half4 apply(half4 color) { return color; }")]
    [TestCase("#define GAIN 2\nhalf4 apply(half4 color) { return color * GAIN; }")]
    [TestCase("half4 helper(half4 value); half4 apply(half4 color) { return helper(color); }")]
    [TestCase("half4 helper(inout half4 value) { return value; } half4 apply(half4 color) { return helper(color); }")]
    [TestCase("half4 apply(half4 color) { float left = 1, right = 2; return color * left; }")]
    [TestCase("half4 apply(half4 color) { for (int x = 0, y = 0; x < 1; ++x) { } return color; }")]
    [TestCase("half4 apply(half4 color) { float color = 1; return half4(color); }")]
    [TestCase("half4 apply(half4 color) { return half4(dFdx(color.r)); }")]
    [TestCase("uniform shader lut; half4 apply(half4 color) { return lut.eval(sk_FragCoord.xy); }")]
    [TestCase("uniform shader lut; half4 apply(half4 color) { return lut.eval(unknownValue); }")]
    [TestCase("uniform shader lut; half4 apply(half4 color) { float2 position; return lut.eval(position); }")]
    [TestCase("uniform shader lut; half4 apply(half4 color) { return lut.eval(); }")]
    [TestCase("uniform shader lut; half4 apply(half4 color) { return lut.eval(color.rg, color.ba); }")]
    [TestCase("uniform shader lut; const half4 sampled = lut.eval(); half4 apply(half4 color) { return sampled; }")]
    [TestCase("uniform shader lut; half4 apply(half4 color) { return half4(lut); }")]
    [TestCase("uniform float __beutl_value; half4 apply(half4 color) { return color; }")]
    public void CurrentPixel_RejectsGrammarThatCannotBeProvenValueOnly(string source)
    {
        Assert.That(
            () => new SkslSource(source, ShaderDescriptionKind.CurrentPixel),
            Throws.TypeOf<ArgumentException>());
    }

    [Test]
    public void WholeSource_RemainsACompleteCoordinateShader()
    {
        RenderBoundsContract bounds = RenderBoundsContract.Create(
            static input => input,
            static requested => requested);

        ShaderDescription description = ShaderDescription.WholeSource(
            """
            uniform shader src;
            half4 sampleSource(float2 position) { return src.eval(position); }
            half4 main(float2 coord)
            {
                float2 first = coord, second = coord + float2(1);
                return sampleSource(mix(first, second, 0.5));
            }
            """,
            bounds);

        Assert.That(description.Kind, Is.EqualTo(ShaderDescriptionKind.WholeSource));
    }

    [TestCase("const float __beutl_pixel = 1.0;")]
    [TestCase("half4 __beutl_s7_sample(float2 coord) { return src.eval(coord); }")]
    public void WholeSource_RejectsRendererReservedTopLevelDeclarations(string declaration)
    {
        Assert.That(
            () => ShaderDescription.WholeSource(
                $"uniform shader src; {declaration} half4 main(float2 coord) {{ return src.eval(coord); }}",
                RenderBoundsContract.Identity),
            Throws.TypeOf<ArgumentException>());
    }

    [Test]
    public void WholeSource_AllowsNonGeneratedRendererPrefixOnTopLevelNames()
    {
        ShaderDescription description = ShaderDescription.WholeSource(
            "uniform shader src; const float __beutl_custom = 1.0; "
            + "half4 main(float2 coord) { return src.eval(coord) * __beutl_custom; }",
            RenderBoundsContract.Identity);

        Assert.That(description.Kind, Is.EqualTo(ShaderDescriptionKind.WholeSource));
    }

    [Test]
    public void WholeSource_RejectsCommaSeparatedRendererGeneratedDeclaration()
    {
        Assert.That(
            () => ShaderDescription.WholeSource(
                """
                uniform shader src;
                half __beutl_head_main, keep;
                half4 main(float2 coord) { return src.eval(coord); }
                """,
                RenderBoundsContract.Identity),
            Throws.TypeOf<ArgumentException>()
                .With.Message.Contains("__beutl_head_main"));
    }

    [Test]
    public void WholeSource_AllowsRendererPrefixOnFunctionLocalNames()
    {
        ShaderDescription description = ShaderDescription.WholeSource(
            "uniform shader src; half4 main(float2 coord) { "
            + "float2 __beutl_pixel = coord; return src.eval(__beutl_pixel); }",
            RenderBoundsContract.Identity);

        Assert.That(description.Kind, Is.EqualTo(ShaderDescriptionKind.WholeSource));
    }

    [Test]
    public void WholeSource_RequiresImplicitSourceAndExplicitBounds()
    {
        RenderBoundsContract bounds = RenderBoundsContract.Create(
            static input => input.Inflate(new Thickness(2)),
            static requested => requested.Inflate(new Thickness(2)));
        ShaderDescription description = ShaderDescription.WholeSource(
            "uniform shader src; half4 main(float2 coord) { return src.eval(coord); }",
            bounds,
            sourceTileMode: SKShaderTileMode.Clamp);

        Assert.Multiple(() =>
        {
