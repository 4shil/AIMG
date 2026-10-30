using System.ComponentModel.DataAnnotations;
using Beutl.Engine;
using Beutl.Graphics;
using Beutl.Graphics.Backend;
using Beutl.Graphics.Shaders;
using Beutl.Language;
using Beutl.NodeGraph.Composition;
using Beutl.Serialization;

namespace Beutl.NodeGraph.Nodes.Shaders;

/// <summary>How a pass mixes its color outputs with what the target holds.</summary>
public partial class ShaderBlendNode : GraphNode
{
    public ShaderBlendNode()
    {
        Output = AddOutput<ShaderPassConfiguration>("Output", ShaderPortDisplays.Get("Settings"));
        SourceColor = AddBlendFactor("SourceColor", BlendFactor.One);
        DestinationColor = AddBlendFactor("DestinationColor", BlendFactor.OneMinusSrcAlpha);
        ColorOperation = AddInput<BlendOp>("ColorOperation", ShaderPortDisplays.Get("ColorOperation"));
        SourceAlpha = AddBlendFactor("SourceAlpha", BlendFactor.One);
        DestinationAlpha = AddBlendFactor("DestinationAlpha", BlendFactor.OneMinusSrcAlpha);
        AlphaOperation = AddInput<BlendOp>("AlphaOperation", ShaderPortDisplays.Get("AlphaOperation"));
    }

    private InputPort<BlendFactor> AddBlendFactor(string name, BlendFactor value)
    {
        InputPort<BlendFactor> port = AddInput<BlendFactor>(name, ShaderPortDisplays.Get(name));
        port.Property?.SetValue(value);
        return port;
    }

    public OutputPort<ShaderPassConfiguration> Output { get; }

    public InputPort<BlendFactor> SourceColor { get; }

    public InputPort<BlendFactor> DestinationColor { get; }

    public InputPort<BlendOp> ColorOperation { get; }

    public InputPort<BlendFactor> SourceAlpha { get; }

    public InputPort<BlendFactor> DestinationAlpha { get; }

    public InputPort<BlendOp> AlphaOperation { get; }

    public partial class Resource
    {
        public override void Update(GraphCompositionContext context)
        {
            var state = new BlendState(true, SourceColor, DestinationColor, ColorOperation, SourceAlpha, DestinationAlpha, AlphaOperation);
            Output = new(_ => recorded => recorded.Pass.Blend(state));
        }
    }
}

/// <summary>A depth image for a pass, and how the pass tests and writes it.</summary>
public partial class ShaderDepthNode : GraphNode
{
    public ShaderDepthNode()
    {
        Output = AddOutput<ShaderPassConfiguration>("Output", ShaderPortDisplays.Get("Settings"));
        Image = AddInput<ShaderGraphValue<ShaderImage>>("Image", ShaderPortDisplays.Get("Image"));
        Load = AddInput<AttachmentLoadOp>("Load", ShaderPortDisplays.Get("Load"));
        Load.Property?.SetValue(AttachmentLoadOp.Clear);
        ClearDepth = AddInput<float>("ClearDepth", ShaderPortDisplays.Get("ClearDepth"));
        ClearDepth.Property?.SetValue(1f);
        ClearStencil = AddInput<uint>("ClearStencil", ShaderPortDisplays.Get("ClearStencil"));
        Test = AddInput<bool>("Test", ShaderPortDisplays.Get("DepthTest"));
        Test.Property?.SetValue(true);
        Write = AddInput<bool>("Write", ShaderPortDisplays.Get("DepthWrite"));
        Write.Property?.SetValue(true);
        Compare = AddInput<CompareFunction>("Compare", ShaderPortDisplays.Get("Compare"));
        StencilFront = AddInput<StencilFaceState>("StencilFront", ShaderPortDisplays.Get("StencilFront"));
        StencilBack = AddInput<StencilFaceState>("StencilBack", ShaderPortDisplays.Get("StencilBack"));
    }

    public OutputPort<ShaderPassConfiguration> Output { get; }

    public InputPort<ShaderGraphValue<ShaderImage>> Image { get; }

    public InputPort<AttachmentLoadOp> Load { get; }

    public InputPort<float> ClearDepth { get; }

    public InputPort<uint> ClearStencil { get; }

    public InputPort<bool> Test { get; }

    public InputPort<bool> Write { get; }

    public InputPort<CompareFunction> Compare { get; }

    public InputPort<StencilFaceState> StencilFront { get; }

    public InputPort<StencilFaceState> StencilBack { get; }

    public partial class Resource
    {
        public override void Update(GraphCompositionContext context)
        {
            (ShaderGraphValue<ShaderImage>? wire, AttachmentLoadOp load, float clearDepth, uint clearStencil)
                = (Image, Load, ClearDepth, ClearStencil);
            ShaderDepthNode node = RequireOriginal();
            bool hasFront = context.HasConnection(node.StencilFront);
            bool hasBack = context.HasConnection(node.StencilBack);
            var state = new DepthStencilState(Test, Write, Compare, hasFront || hasBack,
                hasFront ? StencilFront : StencilBack, hasBack ? StencilBack : StencilFront);
            Output = new(recording =>
            {
                ShaderImage image = recording.Require(wire, NodeGraphStrings.ShaderPort_Image);
                return recorded =>
                {
                    recorded.Pass.DepthAttachment(image, load, clearDepth, clearStencil);
                    recorded.Pass.DepthStencil(state);
                    recorded.DepthAttachment = image;
                };
            });
        }
    }
}

/// <summary>Stencil operations for one face orientation.</summary>
public partial class ShaderStencilNode : GraphNode
{
    public ShaderStencilNode()
    {
        Output = AddOutput<StencilFaceState>("Output", NodePortDisplays.Output);
        Compare = AddInput<CompareFunction>("Compare", ShaderPortDisplays.Get("Compare"));
        Compare.Property?.SetValue(CompareFunction.Always);
        Fail = AddInput<StencilOperation>("Fail", ShaderPortDisplays.Get("StencilFail"));
        DepthFail = AddInput<StencilOperation>("DepthFail", ShaderPortDisplays.Get("StencilDepthFail"));
        Pass = AddInput<StencilOperation>("Pass", ShaderPortDisplays.Get("StencilPass"));
        CompareMask = AddInput<uint>("CompareMask", ShaderPortDisplays.Get("CompareMask"));
        CompareMask.Property?.SetValue(uint.MaxValue);
        WriteMask = AddInput<uint>("WriteMask", ShaderPortDisplays.Get("WriteMask"));
        WriteMask.Property?.SetValue(uint.MaxValue);
        Reference = AddInput<uint>("Reference", ShaderPortDisplays.Get("Reference"));
    }

    public OutputPort<StencilFaceState> Output { get; }

    public InputPort<CompareFunction> Compare { get; }

    public InputPort<StencilOperation> Fail { get; }

    public InputPort<StencilOperation> DepthFail { get; }

    public InputPort<StencilOperation> Pass { get; }

    public InputPort<uint> CompareMask { get; }

    public InputPort<uint> WriteMask { get; }

    public InputPort<uint> Reference { get; }

    public partial class Resource
    {
        public override void Update(GraphCompositionContext context)
        {
            Output = new StencilFaceState(Compare, Fail, DepthFail, Pass, CompareMask, WriteMask, Reference);
        }
    }
}

/// <summary>How a pass assembles primitives and which of them it keeps.</summary>
public partial class ShaderRasterizerNode : GraphNode
{
    public ShaderRasterizerNode()
    {
        Output = AddOutput<ShaderPassConfiguration>("Output", ShaderPortDisplays.Get("Settings"));
        Topology = AddInput<PrimitiveTopology>("Topology", ShaderPortDisplays.Get("Topology"));
        Cull = AddInput<CullMode>("Cull", ShaderPortDisplays.Get("Cull"));
        Front = AddInput<FrontFace>("Front", ShaderPortDisplays.Get("Front"));
        Front.Property?.SetValue(FrontFace.CounterClockwise);
        PatchControlPoints = AddInput<int>("PatchControlPoints", ShaderPortDisplays.Get("PatchControlPoints"));
        PatchControlPoints.Property?.SetValue(3);
    }

    public OutputPort<ShaderPassConfiguration> Output { get; }

    public InputPort<PrimitiveTopology> Topology { get; }

    public InputPort<CullMode> Cull { get; }

    public InputPort<FrontFace> Front { get; }

    public InputPort<int> PatchControlPoints { get; }

    public partial class Resource
    {
        public override void Update(GraphCompositionContext context)
        {
            (PrimitiveTopology topology, CullMode cull, FrontFace front, int controlPoints) = (Topology, Cull, Front, PatchControlPoints);
            Output = new(_ => recorded =>
            {
                recorded.Pass.Topology(topology);
                recorded.Pass.Cull(cull, front);
                if (topology == PrimitiveTopology.PatchList) recorded.Pass.PatchControlPoints(controlPoints);
            });
        }
    }
}

/// <summary>One attribute a vertex shader reads from a vertex buffer.</summary>
public partial class ShaderVertexAttributeNode : GraphNode
{
    public ShaderVertexAttributeNode()
    {
        Output = AddOutput<VertexAttributeDescription>("Output", NodePortDisplays.Output);
        Location = AddInput<int>("Location", ShaderPortDisplays.Get("Location"));
        Format = AddInput<VertexFormat>("Format", ShaderPortDisplays.Get("Format"));
        Offset = AddInput<int>("Offset", ShaderPortDisplays.Get("Offset"));
    }

    public OutputPort<VertexAttributeDescription> Output { get; }

    public InputPort<int> Location { get; }

    public InputPort<VertexFormat> Format { get; }

    public InputPort<int> Offset { get; }

    public partial class Resource
    {
        public override void Update(GraphCompositionContext context)
        {
            Output = new VertexAttributeDescription { Location = (uint)Location, Format = Format, Offset = (uint)Offset };
        }
    }
}

/// <summary>A buffer a pass reads vertices or instances from, with the attributes laid out in it.</summary>
public partial class ShaderVertexBufferNode : GraphNode
{
    public ShaderVertexBufferNode()
    {
        Output = AddOutput<ShaderPassConfiguration>("Output", ShaderPortDisplays.Get("Settings"));
        Buffer = AddInput<ShaderGraphValue<ShaderBuffer>>("Buffer", ShaderPortDisplays.Get("Buffer"));
        Binding = AddInput<int>("Binding", ShaderPortDisplays.Get("Binding"));
        Offset = AddInput<int>("Offset", ShaderPortDisplays.Get("Offset"));
        Stride = AddInput<int>("Stride", ShaderPortDisplays.Get("Stride"));
        Rate = AddInput<VertexInputRate>("Rate", ShaderPortDisplays.Get("Rate"));
        Attributes = AddListInput<VertexAttributeDescription>("Attributes", ShaderPortDisplays.Get("Attributes"));
    }

    public OutputPort<ShaderPassConfiguration> Output { get; }

    public InputPort<ShaderGraphValue<ShaderBuffer>> Buffer { get; }

    public InputPort<int> Binding { get; }

    public InputPort<int> Offset { get; }

    public InputPort<int> Stride { get; }

    public InputPort<VertexInputRate> Rate { get; }

    public ListInputPort<VertexAttributeDescription> Attributes { get; }

    public partial class Resource
    {
        public override void Update(GraphCompositionContext context)
        {
            (ShaderGraphValue<ShaderBuffer>? wire, int binding, int offset, int stride, VertexInputRate rate)
                = (Buffer, Binding, Offset, Stride, Rate);
            List<VertexAttributeDescription> attributes = context.CollectListInputValues(RequireOriginal().Attributes);
            Output = new(recording =>
            {
                ShaderBuffer buffer = recording.Require(wire, NodeGraphStrings.ShaderPort_Buffer);
                return recorded =>
                {
                    recorded.Pass.VertexBuffer(binding, buffer, offset);
                    recorded.VertexBindings.Add(new VertexBindingDescription { Binding = (uint)binding, Stride = (uint)stride, InputRate = rate });
                    foreach (VertexAttributeDescription attribute in attributes)
                    {
                        VertexAttributeDescription bound = attribute;
                        bound.Binding = (uint)binding;
                        recorded.VertexAttributes.Add(bound);
                    }
                };
            });
        }
    }
}

/// <summary>A buffer a pass reads vertex indices from.</summary>
public partial class ShaderIndexBufferNode : GraphNode
{
    public ShaderIndexBufferNode()
    {
        Output = AddOutput<ShaderPassConfiguration>("Output", ShaderPortDisplays.Get("Settings"));
        Buffer = AddInput<ShaderGraphValue<ShaderBuffer>>("Buffer", ShaderPortDisplays.Get("Buffer"));
        Format = AddInput<IndexFormat>("Format", ShaderPortDisplays.Get("Format"));
        Format.Property?.SetValue(IndexFormat.UInt32);
        Offset = AddInput<int>("Offset", ShaderPortDisplays.Get("Offset"));
    }

    public OutputPort<ShaderPassConfiguration> Output { get; }

    public InputPort<ShaderGraphValue<ShaderBuffer>> Buffer { get; }

    public InputPort<IndexFormat> Format { get; }

    public InputPort<int> Offset { get; }

    public partial class Resource
    {
        public override void Update(GraphCompositionContext context)
        {
            (ShaderGraphValue<ShaderBuffer>? wire, IndexFormat format, int offset) = (Buffer, Format, Offset);
            Output = new(recording =>
            {
                ShaderBuffer buffer = recording.Require(wire, NodeGraphStrings.ShaderPort_Buffer);
                return recorded => recorded.Pass.IndexBuffer(buffer, format, offset);
            });
        }
    }
}

/// <summary>What a pass's color outputs start from, instead of keeping a connected target and clearing a new image.</summary>
public partial class ShaderLoadNode : GraphNode
{
    public ShaderLoadNode()
    {
        Output = AddOutput<ShaderPassConfiguration>("Output", ShaderPortDisplays.Get("Settings"));
        Load = AddInput<AttachmentLoadOp>("Load", ShaderPortDisplays.Get("Load"));
        Load.Property?.SetValue(AttachmentLoadOp.Clear);
    }

    public OutputPort<ShaderPassConfiguration> Output { get; }

    public InputPort<AttachmentLoadOp> Load { get; }

    public partial class Resource
    {
        public override void Update(GraphCompositionContext context)
        {
            AttachmentLoadOp load = Load;
            Output = new(_ => recorded => recorded.Load = load);
