using System.Numerics;
using Beutl.Composition;
using Beutl.Graphics;
using Beutl.Graphics.Backend;
using Beutl.Graphics.Effects;
using Beutl.Graphics.Rendering;
using Beutl.Graphics.Shaders;
using Beutl.Graphics.Shapes;
using Beutl.Media;
using Beutl.NodeGraph;
using Beutl.NodeGraph.Nodes;
using Beutl.NodeGraph.Nodes.Shaders;
using Beutl.NodeGraph.Nodes.Utilities;
using Beutl.UnitTests.Engine.Graphics.Backend;
using Beutl.UnitTests.Engine.Graphics.Rendering.Golden;
using Beutl.UnitTests.TestInfrastructure;

namespace Beutl.UnitTests.NodeGraph;

public partial class ShaderNodeRenderingTests
{
    private const string StageVertexCode = """
        #version 450
        layout(location=0) out vec4 tint;
        void main() {
            vec2 p=vec2((gl_VertexIndex<<1)&2,gl_VertexIndex&2);
            gl_Position=vec4(p*2-1,0,1);
            tint=vec4(0.5,0.25,0.125,1);
        }
        """;

    private const string StageFragmentCode = """
        #version 450
        layout(location=0) in vec4 tint;
        layout(location=0) out vec4 color;
        void main() { color=tint; }
        """;

    private const string StageGeometryCode = """
        #version 450
        layout(triangles) in;
        layout(triangle_strip, max_vertices=3) out;
        layout(location=0) in vec4 inputTint[];
        layout(location=0) out vec4 tint;
        void main() {
            for(int i=0;i<3;i++) {
                gl_Position=gl_in[i].gl_Position;
                tint=vec4(inputTint[i].rgb*0.5,inputTint[i].a);
                EmitVertex();
            }
            EndPrimitive();
        }
        """;

    private const string StageControlCode = """
        #version 450
        layout(vertices=3) out;
        layout(location=0) in vec4 inputTint[];
        layout(location=0) out vec4 tint[];
        void main() {
            gl_out[gl_InvocationID].gl_Position=gl_in[gl_InvocationID].gl_Position;
            tint[gl_InvocationID]=inputTint[gl_InvocationID];
            gl_TessLevelOuter[0]=1; gl_TessLevelOuter[1]=1; gl_TessLevelOuter[2]=1;
            gl_TessLevelInner[0]=1;
        }
        """;

    private const string StageEvaluationCode = """
        #version 450
        layout(triangles, equal_spacing, ccw) in;
        layout(location=0) in vec4 inputTint[];
        layout(location=0) out vec4 tint;
        void main() {
            gl_Position=gl_in[0].gl_Position*gl_TessCoord.x+gl_in[1].gl_Position*gl_TessCoord.y+gl_in[2].gl_Position*gl_TessCoord.z;
            tint=vec4(inputTint[0].rg,0.75,inputTint[0].a);
        }
        """;

    private static float Channel(ushort[] pixels, int index) => (float)BitConverter.UInt16BitsToHalf(pixels[index]);

    private static GraphModel WithOutput(Func<GraphModel, IOutputPort> image)
    {
        var graph = new GraphModel();
        var output = graph.Add(new OutputNode());
        graph.Connect(output.InputPort, image(graph));
        return graph;
    }

    [TestCase(true, false)]
    [TestCase(false, true)]
    public void OptionalStagesDrawLikeTheBuilder(bool geometry, bool tessellation)
    {
        VulkanTestEnvironment.EnsureAvailable();
        ShaderCapabilities capabilities = VulkanTestEnvironment.InvokeOnRenderThread(
            () => ShaderCapabilities.Query(GraphicsContextFactory.SharedContext!));
        if (geometry && !capabilities.GeometryShaders || tessellation && !capabilities.TessellationShaders)
            Assert.Ignore("This device does not run these stages.");

        GraphModel graph = WithOutput(graph =>
        {
            var pass = graph.Add(new ShaderExtendedRenderPassNode
            {
                Vertex = { Value = StageVertexCode },
                Fragment = { Value = StageFragmentCode },
                Geometry = { Value = geometry ? StageGeometryCode : "" },
                TessellationControl = { Value = tessellation ? StageControlCode : "" },
                TessellationEvaluation = { Value = tessellation ? StageEvaluationCode : "" }
            });
            Assert.That(pass.Error.Value, Is.Null);
            if (tessellation)
            {
                var rasterizer = graph.Add(new ShaderRasterizerNode());
                rasterizer.Topology.Property!.SetValue(PrimitiveTopology.PatchList);
                graph.Connect(pass.Settings, rasterizer.Output);
            }

            return pass.Out("color");
        });

        AssertMatches(graph, ShaderGraphBuilder.Build((geometry, tessellation), static (builder, stages) =>
        {
            ShaderImage output = builder.Image2D("output", builder.Source);
            output.RasterSource = builder.Source;
            builder.Render("stages", ShaderProgram.Graphics(new ShaderSource(StageVertexCode), new ShaderSource(StageFragmentCode),
                stages.geometry ? new ShaderSource(StageGeometryCode) : null,
                stages.tessellation ? new ShaderSource(StageControlCode) : null,
                stages.tessellation ? new ShaderSource(StageEvaluationCode) : null), pass =>
            {
                pass.ColorAttachment(0, output);
                if (stages.tessellation) pass.PatchControlPoints(3);
                pass.Draw(3);
            });
            return builder.Output(output);
        }));
    }

    [Test]
    public void AMipLevelOfAFixedImageIsReadThroughAView()
    {
        VulkanTestEnvironment.EnsureAvailable();
        var value = new Vector4(0.25f, 0.5f, 0.75f, 1);
        GraphModel graph = WithOutput(graph =>
        {
            var image = graph.Add(new ShaderFixedImageNode());
            image.Width.Property!.SetValue(8);
            image.Height.Property!.SetValue(8);
            image.MipLevels.Property!.SetValue(3);
            var clear = graph.Add(new ShaderClearImageNode());
            clear.Value.Property!.SetValue(value);
            graph.Connect(clear.Image, image.Output);
            var mipmaps = graph.Add(new ShaderGenerateMipmapsNode());
            graph.Connect(mipmaps.Image, clear.Output);
            var view = graph.Add(new ShaderImageViewNode());
            view.BaseMip.Property!.SetValue(2);
            graph.Connect(view.Image, mipmaps.Output);
            var pass = graph.Add(new ShaderFullscreenPassNode());
            graph.Connect(pass.In("source"), view.Output);
            return pass.Out("color");
        });

        ShaderGraphDescription reference = ShaderGraphBuilder.Build(value, static (builder, value) =>
        {
            ShaderImage image = builder.Image("image", new ImageDescription(ImageKind.Image2D, 8, 8, TextureFormat.RGBA16Float) { MipLevels = 3 });
            builder.Clear("clear", image, ImageClearValue.Float(value));
            builder.GenerateMipmaps("mipmaps", image);
            ShaderImage view = builder.View("view", image, ImageKind.Image2D, baseMip: 2);
            ShaderImage output = builder.Image2D("output", builder.Source);
            output.RasterSource = builder.Source;
            builder.Fullscreen("pass", ShaderProgram.Fullscreen(new ShaderSource(ShaderFullscreenPassNode.DefaultCode)), pass =>
            {
                pass.SampledImage(0, view);
                pass.ColorAttachment(0, output);
            });
            return builder.Output(output);
        });

        AssertMatches(graph, reference);
        // The middle of the frame: a texture this small meets its transparent border near the edges.
        ushort[] pixels = ShaderNodeTestHelpers.Render(reference, 1);
        int middle = (12 * 32 + 16) * 4;
        Assert.That(Enumerable.Range(middle, 4).Select(i => Channel(pixels, i)), Is.EqualTo(new[] { 0.25f, 0.5f, 0.75f, 1f }).Within(1e-3f));
    }

    [Test]
    public void ACopyConvertsToAnEncodingAndBack()
    {
        VulkanTestEnvironment.EnsureAvailable();
        GraphModel graph = WithOutput(graph =>
        {
            var pass = graph.Add(new ShaderFullscreenPassNode());
            var destination = graph.Add(new ShaderImageNode());
            var copy = graph.Add(new ShaderCopyImageNode());
            graph.Connect(copy.Source, pass.Out("color"));
            graph.Connect(copy.Destination, destination.Output);
            var encode = graph.Add(new ShaderConvertColorNode());
            graph.Connect(encode.Image, copy.Output);
            var decode = graph.Add(new ShaderConvertColorNode());
            decode.From.Property!.SetValue(ColorEncoding.SrgbStraight);
            decode.To.Property!.SetValue(ColorEncoding.LinearPremultiplied);
            graph.Connect(decode.Image, encode.Output);
            return decode.Output;
        });

        AssertMatches(graph, ShaderGraphBuilder.Build(0, static (builder, _) =>
        {
            ShaderImage first = builder.Image2D("first", builder.Source);
            first.RasterSource = builder.Source;
            builder.Fullscreen("pass", ShaderProgram.Fullscreen(new ShaderSource(ShaderFullscreenPassNode.DefaultCode)), pass =>
            {
                pass.SampledImage(0, builder.Source);
                pass.ColorAttachment(0, first);
            });
            ShaderImage destination = builder.Image2D("destination", builder.Source);
            destination.RasterSource = builder.Source;
            builder.Copy("copy", first, destination);
            ShaderImage encoded = builder.ConvertColor("encode", destination, ColorEncoding.LinearPremultiplied, ColorEncoding.SrgbStraight);
            return builder.Output(builder.ConvertColor("decode", encoded, ColorEncoding.SrgbStraight, ColorEncoding.LinearPremultiplied));
        }));
    }

    private const string TriangleVertexCode = """
        #version 450
        void main() {
            vec2 corners[3]=vec2[](vec2(-1,-1),vec2(1,-1),vec2(-1,1));
            gl_Position=vec4(corners[gl_VertexIndex],0,1);
        }
        """;

    private const string PaintCode = """
        #version 450
        layout(location=0) out vec4 color;
        void main() { color=vec4(0.5,0,0,0.5); }
        """;

    [TestCase(FrontFace.Clockwise)]
    [TestCase(FrontFace.CounterClockwise)]
    public void WindingStencilAndBlendingShapeWhatAPassPaints(FrontFace front)
    {
        VulkanTestEnvironment.EnsureAvailable();
        TextureFormat format = VulkanTestEnvironment.InvokeOnRenderThread(() =>
            ShaderCapabilities.Query(GraphicsContextFactory.SharedContext!).SupportsImage(
                new ImageDescription(ImageKind.Image2D, 4, 4, TextureFormat.Depth24Stencil8), ImageUsage.DepthStencilAttachment)
                ? TextureFormat.Depth24Stencil8 : TextureFormat.Depth32FloatStencil8);

        GraphModel graph = WithOutput(graph =>
        {
            var background = graph.Add(new ShaderFullscreenPassNode());
            var depthImage = graph.Add(new ShaderImageNode());
            depthImage.Format.Property!.SetValue(format);
            var replace = graph.Add(new ShaderStencilNode());
            replace.Pass.Property!.SetValue(StencilOperation.Replace);
            replace.Reference.Property!.SetValue(5u);
            var writeMask = graph.Add(new ShaderDepthNode());
            writeMask.ClearStencil.Property!.SetValue(2u);
            writeMask.Test.Property!.SetValue(false);
            writeMask.Write.Property!.SetValue(false);
            graph.Connect(writeMask.Image, depthImage.Output);
            graph.Connect(writeMask.StencilFront, replace.Output);
            var rasterizer = graph.Add(new ShaderRasterizerNode());
            rasterizer.Cull.Property!.SetValue(CullMode.Back);
            rasterizer.Front.Property!.SetValue(front);
            var mask = graph.Add(new ShaderRenderPassNode
            {
                Vertex = { Value = TriangleVertexCode },
                Fragment = { Value = "#version 450\nvoid main() {}\n" }
            });
            Assert.That(mask.Error.Value, Is.Null);
            graph.Connect(mask.Settings, writeMask.Output);
            graph.Connect(mask.Settings, rasterizer.Output);
            var equal = graph.Add(new ShaderStencilNode());
            equal.Compare.Property!.SetValue(CompareFunction.Equal);
            equal.WriteMask.Property!.SetValue(0u);
            equal.Reference.Property!.SetValue(5u);
            var readMask = graph.Add(new ShaderDepthNode());
            readMask.Load.Property!.SetValue(AttachmentLoadOp.Load);
            readMask.Test.Property!.SetValue(false);
            readMask.Write.Property!.SetValue(false);
            graph.Connect(readMask.Image, mask.DepthOutput);
            graph.Connect(readMask.StencilFront, equal.Output);
            var paint = graph.Add(new ShaderFullscreenPassNode { Code = { Value = PaintCode } });
            graph.Connect(paint.Targets, background.Out("color"));
            graph.Connect(paint.Settings, readMask.Output);
            graph.Connect(paint.Settings, graph.Add(new ShaderBlendNode()).Output);
            return paint.Out("color");
        });

        ShaderGraphDescription reference = ShaderGraphBuilder.Build((format, front), static (builder, state) =>
        {
            ShaderImage color = builder.Image2D("color", builder.Source);
            color.RasterSource = builder.Source;
            builder.Fullscreen("background", ShaderProgram.Fullscreen(new ShaderSource(ShaderFullscreenPassNode.DefaultCode)), pass =>
            {
                pass.SampledImage(0, builder.Source);
                pass.ColorAttachment(0, color);
            });
            ShaderImage depth = builder.Image2D("depth", builder.Source, state.format);
            depth.RasterSource = builder.Source;
            builder.ClearDepth("depth.clear", depth);
            var replace = new StencilFaceState(CompareFunction.Always, StencilOperation.Keep, StencilOperation.Keep, StencilOperation.Replace, Reference: 5);
            builder.Render("mask", ShaderProgram.Graphics(new ShaderSource(TriangleVertexCode), new ShaderSource("#version 450\nvoid main() {}\n")), pass =>
            {
                pass.DepthAttachment(depth, clearStencil: 2);
                pass.DepthStencil(new(false, false, StencilEnabled: true, Front: replace, Back: replace));
                pass.Cull(CullMode.Back, state.front);
                pass.Draw(3);
            });
            var equal = replace with { Compare = CompareFunction.Equal, Pass = StencilOperation.Keep, WriteMask = 0 };
            builder.Fullscreen("paint", ShaderProgram.Fullscreen(new ShaderSource(PaintCode)), pass =>
            {
                pass.ColorAttachment(0, color, AttachmentLoadOp.Load);
                pass.DepthAttachment(depth, AttachmentLoadOp.Load);
                pass.DepthStencil(new(false, false, StencilEnabled: true, Front: equal, Back: equal));
                pass.Blend(BlendState.PremultipliedAlpha);
            });
            return builder.Output(color);
        });

        AssertMatches(graph, reference);
    }

    [Test]
    public void ImageParametersGiveAPassWhatAlignedInputsGiveTheRest()
    {
        VulkanTestEnvironment.EnsureAvailable();
        GraphModel aligned = WithOutput(graph =>
        {
            var pass = graph.Add(new ShaderFullscreenPassNode());
            pass.Padding.Property!.SetValue(6f);
            return pass.Out("color");
        });
        GraphModel manual = WithOutput(graph =>
        {
            var target = graph.Add(new ShaderImageNode());
            target.Padding.Property!.SetValue(6f);
            var from = graph.Add(new ShaderImageParametersNode());
            var to = graph.Add(new ShaderImageParametersNode());
            graph.Connect(to.Image, target.Output);
            var pass = graph.Add(new ShaderFullscreenPassNode
            {
                Code =
                {
                    Value = """
                        #version 450
                        layout(location=0) in vec2 uv;
                        layout(location=0) out vec4 color;
                        layout(set=0,binding=0) uniform sampler2D source;
                        layout(set=0,binding=1) uniform From { vec4 logical; vec4 raster; vec4 size; } from_;
                        layout(set=0,binding=2) uniform To { vec4 logical; vec4 raster; vec4 size; } to;
                        void main() {
                            vec2 position=to.raster.xy+uv*to.raster.zw;
                            color=texture(source,(position-from_.raster.xy)/from_.raster.zw);
                        }
                        """
                }
            });
            graph.Connect(pass.In("from_"), from.Output);
            graph.Connect(pass.In("to"), to.Output);
            graph.Connect(pass.Targets, target.Output);
            return pass.Out("color");
        });

        ushort[] expected = ShaderNodeTestHelpers.Render(ShaderNodeTestHelpers.Record(aligned), 1);
        Assert.That(expected, Has.Length.EqualTo(44 * 36 * 4));
        float Alpha(ushort[] pixels, int x, int y) => Channel(pixels, ((y + 6) * 44 + x + 6) * 4 + 3);
        Assert.That(Alpha(expected, 4, 4), Is.EqualTo(1f).Within(1e-3f), "The picture is where it was.");
        Assert.That(Alpha(expected, 27, 19), Is.EqualTo(1f).Within(1e-3f));
        Assert.That(Alpha(expected, 3, 3), Is.Zero.Within(1e-3f));
        Assert.That(Alpha(expected, 28, 20), Is.Zero.Within(1e-3f));
        Assert.That(ShaderNodeTestHelpers.Render(ShaderNodeTestHelpers.Record(manual), 1), Is.EqualTo(expected));
    }

    [Test]
    public void AnImageCanTakeItsShapeFromAnImageNothingReads()
    {
        VulkanTestEnvironment.EnsureAvailable();
        GraphModel graph = WithOutput(graph =>
        {
            var shape = graph.Add(new ShaderFixedImageNode());
            shape.Width.Property!.SetValue(8);
            shape.Height.Property!.SetValue(8);
            var view = graph.Add(new ShaderImageViewNode());
            graph.Connect(view.Image, shape.Output);
            var target = graph.Add(new ShaderImageNode());
            graph.Connect(target.Like, view.Output);
            var clear = graph.Add(new ShaderClearImageNode());
            clear.Value.Property!.SetValue(new Vector4(0.25f, 0, 0, 1));
            graph.Connect(clear.Image, target.Output);
            return clear.Output;
        });

        ushort[] pixels = ShaderNodeTestHelpers.Render(ShaderNodeTestHelpers.Record(graph), 1);

        Assert.That(Channel(pixels, 0), Is.EqualTo(0.25f).Within(1e-3f));
    }

    private const string PackCode = """
        #version 450
        layout(location=0) out vec4 color;
        layout(set=0,binding=0) uniform Packed { vec2 first; float second; float third; } packed_;
        void main() { color=vec4(packed_.first.y,packed_.second,packed_.third,1); }
        """;

    [Test]
