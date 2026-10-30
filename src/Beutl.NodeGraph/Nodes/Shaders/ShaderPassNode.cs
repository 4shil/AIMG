using System.Collections.Immutable;
using System.ComponentModel.DataAnnotations;
using Beutl.Graphics;
using Beutl.Graphics.Backend;
using Beutl.Graphics.Shaders;
using Beutl.Language;
using Beutl.NodeGraph.Composition;
using Beutl.Serialization;

namespace Beutl.NodeGraph.Nodes.Shaders;

/// <summary>Everything one pass read from its wires and settings in one evaluation.</summary>
internal sealed record ShaderPassCapture(
    string Label,
    ShaderProgram Program,
    ShaderPassReflection Reflection,
    IReadOnlyDictionary<string, object?> Inputs,
    IReadOnlyList<ShaderPassConfiguration?> Settings,
    IReadOnlyList<ShaderGraphValue<ShaderImage>?> Targets,
    TextureFormat Format,
    float Padding,
    float ResolutionScale);

/// <summary>What a recorded pass made available to the wires after it.</summary>
internal sealed record ShaderPassResult(IReadOnlyDictionary<string, object> Resources, ShaderImage? Depth);

/// <summary>One shader pass. Its code declares the ports: reading the declarations spares every binding by hand.</summary>
public abstract partial class ShaderPassNode : ShaderDynamicNode, IShaderPictureOwner
{
    private const string InputPrefix = "In.";
    private const string OutputPrefix = "Out.";
    private readonly ShaderErrorReports _errors;

    protected ShaderPassNode()
    {
        Padding = CreateInput<float>("Padding", ShaderPortDisplays.Get("Padding"));
        ResolutionScale = CreateInput<float>("ResolutionScale", ShaderPortDisplays.Get("ResolutionScale"));
        ResolutionScale.Property?.SetValue(1f);
        Settings = new ListInputPort<ShaderPassConfiguration>
        {
            Name = { Value = "Settings" },
            Display = { Value = ShaderPortDisplays.Get("Settings") }
        };
        Error = new NodeMonitor<string?>
        {
            Name = { Value = "Error" },
            Display = { Value = NodePortDisplays.Error },
            ContentKind = NodeMonitorContentKind.Text
        };
        _errors = new ShaderErrorReports(Error);
    }

    public override double EditorWidth => 380;

    public InputPort<float> Padding { get; }

    public InputPort<float> ResolutionScale { get; }

    public ListInputPort<ShaderPassConfiguration> Settings { get; }

    public NodeMonitor<string?> Error { get; }

    /// <summary>The name a pass goes by in the graph and in messages about it.</summary>
    private protected abstract string PassLabel { get; }

    /// <summary>The stages this node's code fills, with no entry for an optional one left empty.</summary>
    private protected abstract IReadOnlyList<(ShaderStage Stage, string Code)> GetStages();

    private protected abstract ShaderProgram CreateProgram(IReadOnlyList<(ShaderStage Stage, string Code)> stages);

    private protected abstract void RecordPass(ShaderGraphBuilder builder, string name, ShaderProgram program, Action<ShaderPassBuilder> record);

    /// <summary>Records what the pass does when no setting chooses its draw or dispatch.</summary>
    private protected abstract void RecordDefaultWork(ShaderPassBuilder pass, ShaderImage workImage);

    /// <summary>Whether the coordinates the pass reads with run across its output, where a mesh brings its own.</summary>
    private protected virtual bool ReadsAcrossItsOutput => true;

    // A saved node keeps its ports; code only needs reading when it changes.
    private void OnCodeChanged()
    {
        if (!IsRestoring) RefreshPorts();
    }

    private protected void AddCodeInput(IProperty<string> code)
    {
        AddInput(this, code);
        code.ValueChanged += (_, _) => OnCodeChanged();
    }

    // The inputs the code declares follow the error monitor.
    private protected void AddFixedPorts(params ReadOnlySpan<INodeMember> beforeSettings)
    {
        Items.Add(Error);
        Items.Add(Padding);
        Items.Add(ResolutionScale);
        foreach (INodeMember item in beforeSettings)
            Items.Add(item);
        Items.Add(Settings);
        SealFixedPorts(Error);
    }

    // The ports the default code declares, made without compiling it.
    private protected void InsertDefaultPorts(ReadOnlySpan<string> outputs, ReadOnlySpan<string> inputs)
    {
        for (int i = 0; i < outputs.Length; i++)
            Items.Insert(i, CreateOutput<ShaderGraphValue<ShaderImage>>(OutputPrefix + outputs[i], Label(outputs[i])));
        int index = Items.IndexOf(Error) + 1;
        foreach (string input in inputs)
            Items.Insert(index++, CreateInput<ShaderGraphValue<ShaderImage>>(InputPrefix + input, Label(input)));
    }

    /// <summary>Reads the code and shows its declarations as ports. Code that does not compile keeps the ports and connections it had.</summary>
    internal bool RefreshPorts()
    {
        ShaderPassReflection reflection;
        try
        {
            IReadOnlyList<(ShaderStage Stage, string Code)> stages = GetStages();
            reflection = ShaderPassReflection.Compile(stages);
            // Compiling each stage alone cannot tell which of them do not go together.
            CreateProgram(stages);
        }
        catch (Exception ex)
        {
            ReportError(ex.Message);
            return false;
        }

        // What a picture failed on may be gone with the code it was about; the next evaluation says if it is not.
        _errors.ReportPicture(null, null);
        ReportError(null);
        SyncPorts(CreatePortSpecs(reflection));
        return true;
    }

    internal void ReportError(string? message) => _errors.ReportOwn(message);

    void IShaderPictureOwner.ReportPictureFailure(object picture, string? message) => _errors.ReportPicture(picture, message);

    void IShaderPictureOwner.WithdrawPictureFailure(object picture) => _errors.WithdrawPicture(picture);

    private static IReadOnlyList<ShaderPortSpec> CreatePortSpecs(ShaderPassReflection reflection)
    {
        var outputs = new List<ShaderPortSpec>();
        var inputs = new List<ShaderPortSpec>();
        foreach (ShaderColorOutputLayout color in reflection.ColorOutputs)
            outputs.Add(new(OutputPrefix + color.Name, typeof(ShaderGraphValue<ShaderImage>), true, Label(color.Name)));

        foreach (ShaderDescriptorLayout descriptor in reflection.Descriptors)
        {
            Type wire = descriptor.Type is DescriptorType.StorageBuffer or DescriptorType.UniformBuffer
                ? typeof(ShaderGraphValue<ShaderBuffer>) : typeof(ShaderGraphValue<ShaderImage>);
            inputs.Add(new(InputPrefix + descriptor.Name, wire, false, Label(descriptor.Name)));
            if (descriptor.Type == DescriptorType.UniformBuffer)
            {
                foreach (ShaderValueLayout member in descriptor.Members)
                    inputs.Add(MemberPort(descriptor.Name, member));
            }
            else if ((descriptor.Access & ResourceAccess.Write) != 0)
            {
                outputs.Add(new(OutputPrefix + descriptor.Name, wire, true, Label(descriptor.Name)));
            }
        }

        foreach (ShaderValueLayout member in reflection.PushConstants)
            inputs.Add(MemberPort(reflection.PushConstantName ?? "", member));

        foreach ((ShaderSpecializationLayout layout, _) in reflection.Specializations)
        {
            if (ShaderParameterPacking.ScalarType(layout.ScalarKind, layout.BitWidth) is { } type)
                inputs.Add(new(InputPrefix + layout.Name, type, false, Label(layout.Name), ShaderParameterPacking.DefaultValue(layout)));
        }

        return [.. outputs, .. inputs];
    }

    private static ShaderPortSpec MemberPort(string block, ShaderValueLayout member)
        => new(MemberName(block, member), ShaderParameterPacking.PortType(member), false, Label(member.Name),
            ShaderParameterPacking.DefaultValue(member));

    private static string MemberName(string block, ShaderValueLayout member) => $"{InputPrefix}{block}.{member.Name}";

    private static DisplayAttribute Label(string name) => new() { Name = name };

    // A member is named after its block; its label is the name the code gives it.
    private protected override DisplayAttribute DisplayOf(string portName)
        => Label(portName[(portName.LastIndexOf('.') + 1)..]);

    public partial class Resource
    {
        private IReadOnlyList<(ShaderStage Stage, string Code)>? _stages;
        private ShaderPassReflection? _reflection;
        private string? _reflectionError;
        private ShaderProgram? _program;
        private ImmutableArray<SpecializationConstant> _constants = [];
        private ShaderPassReflection? _specialized;

        /// <summary>What the node's outputs read, including any failure found in this evaluation.</summary>
        private protected ShaderGraphValue<ShaderPassResult>? Result { get; private set; }

        public override void Update(GraphCompositionContext context)
        {
            ShaderPassNode node = RequireOriginal();
            ShaderPassReflection? reflection = Reflect(node);
            string? failure = _reflectionError;
            ShaderPassCapture? capture = null;
            if (reflection != null)
            {
                try
                {
                    capture = Capture(node, context, reflection);
                }
                catch (Exception ex)
                {
                    failure = ex.Message;
                }
            }

            if (capture == null)
            {
                string error = failure!;
                if (ReadsCurrentCode(node)) node.ReportError(error);
                Result = new(_ => throw new ShaderPassFailureException(error));
            }
            else
            {
                Result = new(recording =>
                {
                    try
                    {
                        ShaderPassResult result = Record(node, recording, capture);
                        if (ReadsCurrentCode(node)) node.ReportError(null);
                        return result;
                    }
                    catch (ShaderPassFailureException)
                    {
                        if (ReadsCurrentCode(node)) node.ReportError(null);
                        throw;
                    }
                    catch (Exception ex)
                    {
                        if (ReadsCurrentCode(node)) node.ReportError(ex.Message);
                        throw new ShaderPassFailureException(ex.Message, ex);
                    }
                });
            }

            ShaderGraphValue<ShaderPassResult> pass = Result;
            for (int index = 0; index < Members.Length; index++)
            {
                string name = Members[index].Name.Value;
                if (!name.StartsWith(OutputPrefix, StringComparison.Ordinal)) continue;
                switch (ItemValues[index])
                {
                    case ItemValue<ShaderGraphValue<ShaderImage>> image:
                        image.Value = new(recording => (ShaderImage)Resolve(recording, pass, name));
                        break;
                    case ItemValue<ShaderGraphValue<ShaderBuffer>> buffer:
                        buffer.Value = new(recording => (ShaderBuffer)Resolve(recording, pass, name));
                        break;
                }
            }
        }

        private static object Resolve(ShaderGraphRecordingContext recording, ShaderGraphValue<ShaderPassResult> pass, string name)
            => recording.Evaluate(pass).Resources.TryGetValue(name, out object? resource)
                ? resource
                : throw new InvalidOperationException(string.Format(NodeGraphStrings.ShaderError_NotConnected, name));

        // Rendering runs alongside editing, and an edit has already reported on code newer than this evaluation read.
        private bool ReadsCurrentCode(ShaderPassNode node) => _stages != null && node.GetStages().SequenceEqual(_stages);

        // Comparing the sources is what a frame pays for; invalid code is not compiled again until it changes.
        private ShaderPassReflection? Reflect(ShaderPassNode node)
        {
            IReadOnlyList<(ShaderStage Stage, string Code)> stages = node.GetStages();
            if (_stages == null || !stages.SequenceEqual(_stages))
            {
                _stages = stages;
                _program = null;
                _specialized = null;
                try
                {
                    _reflection = ShaderPassReflection.Compile(stages);
                    _reflectionError = null;
                }
                catch (Exception ex)
                {
                    _reflection = null;
                    _reflectionError = ex.Message;
                }
            }

            return _reflection;
        }

        private ShaderPassCapture Capture(ShaderPassNode node, GraphCompositionContext context, ShaderPassReflection reflection)
        {
            var inputs = new Dictionary<string, object?>(StringComparer.Ordinal);
            for (int index = 0; index < Members.Length; index++)
            {
                if (Members[index] is IInputPort port && port.Name.Value.StartsWith(InputPrefix, StringComparison.Ordinal))
                    inputs[port.Name.Value] = ItemValues[index].GetBoxed();
            }

            ImmutableArray<SpecializationConstant> constants = ReadConstants(reflection, inputs);
            if (_program == null || !constants.AsSpan().SequenceEqual(_constants.AsSpan()))
            {
                ShaderProgram program = node.CreateProgram(_stages!);
                _program = constants.IsEmpty ? program : program.Specialize(constants.AsSpan());
                _specialized = constants.IsEmpty ? reflection : reflection.Specialize(constants);
                _constants = constants;
            }

