using System.Collections.Immutable;
using System.Runtime.InteropServices;
using Beutl.Graphics.Backend;
using Beutl.Graphics.Backend.Vulkan;

namespace Beutl.Graphics.Shaders;

/// <summary>
/// Reads the interface of compiler-produced SPIR-V. This does not parse or restrict shader expressions.
/// Unsupported resource shapes are diagnosed before a device pipeline is created.
/// </summary>
internal sealed partial class ShaderInterface
{
    private readonly Dictionary<uint, (ushort Op, uint[] Args)> _types = [];
    private readonly Dictionary<(uint Id, uint Decoration), uint> _decorations = [];
    private readonly Dictionary<(uint Id, uint Member, uint Decoration), uint> _members = [];
    private readonly Dictionary<uint, ulong> _constants = [];
    private readonly List<(uint Type, uint Id, uint Storage)> _variables = [];
    private readonly Dictionary<(uint Location, uint Component, bool Patch), string> _inputs = [];
    private readonly Dictionary<(uint Location, uint Component, bool Patch), uint> _inputTypes = [];
    private readonly Dictionary<(uint Location, uint Component, bool Patch), string> _outputs = [];

    internal sealed record Binding(int Slot, DescriptorType Type, int MinimumSize, int ArrayStride,
        bool ReadOnly, TextureFormat? ImageFormat, ImageKind? Kind, NumericType? NumericType, bool Comparison);

    public List<Binding> Bindings { get; } = [];
    public HashSet<int> ColorLocations { get; } = [];
    private readonly Dictionary<int, NumericType> _colorCategories = [];
    public Dictionary<uint, uint> ExecutionModes { get; } = [];
    public HashSet<uint> Capabilities { get; } = [];
    public (uint X, uint Y, uint Z) LocalSize { get; private set; } = (1, 1, 1);
    public int PushConstantSize { get; private set; }
    public int SharedMemorySize { get; private set; }

    public ShaderInterface(byte[] bytecode, ShaderStage stage,
        ImmutableArray<SpecializationConstant> specializationConstants = default)
    {
        ReadOnlySpan<uint> words = MemoryMarshal.Cast<byte, uint>(bytecode);
        if (words.Length < 5 || words[0] != 0x07230203)
            throw new InvalidOperationException("The compiler returned invalid SPIR-V.");
        var composites = new Dictionary<uint, uint[]>();
        var specializations = (specializationConstants.IsDefault ? [] : specializationConstants)
            .Where(c => (c.Stages & stage) != 0).ToDictionary(c => c.ConstantId);
        uint[]? localSizeIds = null;
        Span<byte> scalar = stackalloc byte[sizeof(ulong)];
        for (int offset = 5; offset < words.Length;)
        {
            int length = (int)(words[offset] >> 16);
            ushort op = (ushort)words[offset];
            if (length <= 0 || length > words.Length - offset)
                throw new InvalidOperationException("The compiler returned a truncated SPIR-V instruction.");
            uint[] args = words.Slice(offset + 1, length - 1).ToArray();
            switch (op)
            {
                case 5: // OpName
                    _names[args[0]] = ReadName(args.AsSpan(1));
                    break;
                case 6: // OpMemberName
                    _memberNames[(args[0], args[1])] = ReadName(args.AsSpan(2));
                    break;
                case 16 when args[1] == 17: // OpExecutionMode LocalSize
                    LocalSize = (args[2], args[3], args[4]);
                    break;
                case 16: // OpExecutionMode
                    ExecutionModes[args[1]] = args.Length > 2 ? args[2] : 1;
                    break;
                case 17: // OpCapability
                    Capabilities.Add(args[0]);
                    break;
                case >= 19 and <= 32: // type declarations
                    _types.Add(args[0], (op, args[1..]));
                    break;
                case 41 or 42 or 43: // OpConstantTrue, OpConstantFalse, OpConstant
                case 48 or 49 or 50: // OpSpecConstantTrue, OpSpecConstantFalse, OpSpecConstant
                    ulong value = op is 41 or 48 ? 1u : op is 42 or 49 ? 0u
                        : args.Length > 3 ? args[2] | ((ulong)args[3] << 32) : args[2];
                    if (op is 48 or 49 or 50 && _decorations.TryGetValue((args[1], 1u), out uint constantId))
                    {
                        _specializationDefaults.Add((constantId, args[0], args[1], value));
                        if (specializations.TryGetValue(constantId, out SpecializationConstant constant))
                        {
                            if (constant.SizeInBytes != SizeOf(args[0]))
                                throw new ArgumentException($"Specialization constant {constantId} in {stage} requires {SizeOf(args[0])} bytes; supplied {constant.SizeInBytes}.");
                            constant.CopyValueTo(scalar);
                            value = constant.SizeInBytes == sizeof(ulong) ? BitConverter.ToUInt64(scalar) : BitConverter.ToUInt32(scalar);
                        }
                    }
                    _constants.Add(args[1], value);
                    break;
                case 44 or 51: // OpConstantComposite / OpSpecConstantComposite (including WorkgroupSize)
                    composites.Add(args[1], args[2..]);
                    break;
                case 59: // OpVariable
                    _variables.Add((args[0], args[1], args[2]));
                    break;
                case 71: // OpDecorate
                    _decorations[(args[0], args[1])] = args.Length > 2 ? args[2] : 0;
                    break;
                case 72: // OpMemberDecorate
                    _members[(args[0], args[1], args[2])] = args.Length > 3 ? args[3] : 0;
                    break;
                case 331 when args[1] == 38: // OpExecutionModeId LocalSizeId
                    localSizeIds = args[2..];
                    break;
            }
            offset += length;
        }
        if (localSizeIds is { } ids)
            LocalSize = (Constant(ids[0]), Constant(ids[1]), Constant(ids[2]));
        foreach ((uint id, uint[] values) in composites)
        {
            if (_decorations.GetValueOrDefault((id, 11u), uint.MaxValue) == 25)
                LocalSize = (Constant(values[0]), Constant(values[1]), Constant(values[2]));
        }
        foreach ((uint pointer, uint id, uint storage) in _variables)
        {
            uint type = _types[pointer].Args[1];
            if (storage == 9) // PushConstant
            {
                PushConstantSize = Math.Max(PushConstantSize, SizeOf(type));
                continue;
            }
            if (storage == 4) // Workgroup
            {
                SharedMemorySize = checked(SharedMemorySize + SizeOf(type));
                continue;
            }
            if (storage == 1 || storage == 3 && stage is not (ShaderStage.Fragment or ShaderStage.Compute))
            {
                bool perVertexArray = storage == 1 && stage is ShaderStage.Geometry or ShaderStage.TessellationControl or ShaderStage.TessellationEvaluation
                    || storage == 3 && stage == ShaderStage.TessellationControl;
                if (perVertexArray && !_decorations.ContainsKey((id, 15)) && _types[type].Op == 28)
                    type = _types[type].Args[0];
                ReadStageVariables(type, id, storage == 1 ? _inputs : _outputs);
                continue;
            }
            if (storage == 3 && stage == ShaderStage.Fragment
                && _decorations.TryGetValue((id, 30), out uint location))
            {
                if (NumericTypeOf(type) is not { } colorType
                    || _decorations.GetValueOrDefault((id, 31u)) != 0
                    || _decorations.GetValueOrDefault((id, 32u)) != 0)
                    throw new NotSupportedException($"Color location {location}: a 32-bit scalar or vector output without component packing or dual-source blending is required.");
                ColorLocations.Add(checked((int)location));
                _colorCategories.Add((int)location, colorType);
                continue;
            }
            if (storage is not (0 or 2 or 12))
                continue;
            if (!_decorations.TryGetValue((id, 33), out uint slot)
                || _decorations.GetValueOrDefault((id, 34u), uint.MaxValue) != 0)
                throw new NotSupportedException("Shader graph resources must declare a binding in descriptor set zero.");
            (ushort op, uint[] args) = _types[type];
            if (op is 28 or 29)
                throw new NotSupportedException($"Binding {slot}: descriptor arrays are not supported yet.");
            DescriptorType descriptor;
            int size = 0;
            int stride = 0;
            bool readOnly = true;
            TextureFormat? imageFormat = null;
            ImageKind? kind = null;
            NumericType? numericType = null;
            bool comparison = false;
            if (storage == 0 && op is 25 or 27)
            {
                uint[] image = op == 27 ? _types[args[0]].Args : args;
                if (image[4] != 0)
                    throw new NotSupportedException($"Binding {slot}: multisampled images are not supported.");
                kind = (image[1], image[3]) switch
                {
                    (1, 0) => ImageKind.Image2D,
                    (1, 1) => ImageKind.Image2DArray,
                    (2, 0) => ImageKind.Image3D,
                    (3, 0) => ImageKind.Cube,
                    (3, 1) => ImageKind.CubeArray,
                    _ => throw new NotSupportedException($"Binding {slot}: unsupported image dimensionality."),
                };
                numericType = NumericTypeOf(image[0]);
                comparison = image[2] == 1;
                if (numericType is null)
                    throw new NotSupportedException($"Binding {slot}: image components must use 32-bit float or integer types.");
                descriptor = op == 27 ? DescriptorType.CombinedImageSampler : DescriptorType.StorageImage;
                if (descriptor == DescriptorType.StorageImage)
                {
                    // SPIR-V Image Format operands map to Vulkan image view formats, not texel byte size.
                    imageFormat = image[6] switch
                    {
                        1 => TextureFormat.RGBA32Float,
                        2 => TextureFormat.RGBA16Float,
                        3 => TextureFormat.R32Float,
                        4 => TextureFormat.RGBA8Unorm,
                        6 => TextureFormat.RG32Float,
                        21 => TextureFormat.RGBA32SInt,
                        24 => TextureFormat.R32SInt,
                        30 => TextureFormat.RGBA32UInt,
                        33 => TextureFormat.R32UInt,
                        9 => TextureFormat.R16Float,
                        15 => TextureFormat.R8Unorm,
                        _ => throw new NotSupportedException($"Binding {slot}: storage images require an explicit format supported by graph images."),
                    };
                    readOnly = _decorations.ContainsKey((id, 24)) || _decorations.ContainsKey((type, 24));
                }
            }
            else if (storage == 12 || storage == 2 && _decorations.ContainsKey((type, 3)))
            {
                descriptor = DescriptorType.StorageBuffer;
                size = SizeOf(type);
                readOnly = _decorations.ContainsKey((id, 24)) || _decorations.ContainsKey((type, 24))
                    || args.Select((_, member) => _members.ContainsKey((type, (uint)member, 24))).All(v => v);
                // A flat array block can be checked against the declared element stride. Struct/header
                // layouts still have their minimum byte length checked; their unmanaged layout is explicit.
                if (args.Length == 1 && _types[args[0]].Op is 28 or 29)
                    stride = checked((int)_decorations[(args[0], 6)]);
            }
            else if (storage == 2 && _decorations.ContainsKey((type, 2)))
            {
                descriptor = DescriptorType.UniformBuffer;
                size = SizeOf(type);
            }
            else
                throw new NotSupportedException($"Binding {slot}: this shader resource type is not supported yet.");
            Bindings.Add(new(checked((int)slot), descriptor, size, stride, readOnly, imageFormat, kind, numericType, comparison));
        }
