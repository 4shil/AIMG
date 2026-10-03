using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Silk.NET.Assimp;
using AssimpFile = Silk.NET.Assimp.File;

namespace Beutl.Graphics3D.Models;

// Record the files Assimp actually opens, including buffers and material libraries.
// Callbacks return native errors: managed I/O exceptions must never cross the C ABI.
internal sealed unsafe class ModelImportFileIO : IDisposable
{
    private readonly string _directory;
    private readonly GCHandle _self;
    private readonly Dictionary<nint, (FileStream Stream, GCHandle Handle)> _openFiles = [];

    public ModelImportFileIO(string directory)
    {
        _directory = directory;
        _self = GCHandle.Alloc(this);
        FileIO = new FileIO
        {
            UserData = (byte*)GCHandle.ToIntPtr(_self),
            OpenProc = (delegate* unmanaged[Cdecl]<FileIO*, byte*, byte*, AssimpFile*>)&Open,
            CloseProc = (delegate* unmanaged[Cdecl]<FileIO*, AssimpFile*, void>)&Close,
        };
    }

    public FileIO FileIO { get; }

    public HashSet<string> Paths { get; } = new(StringComparer.Ordinal);
    public HashSet<string> MissingPaths { get; } = new(StringComparer.Ordinal);

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static AssimpFile* Open(FileIO* io, byte* name, byte* mode)
    {
        FileStream? stream = null;
        GCHandle handle = default;
        AssimpFile* file = null;
        ModelImportFileIO? owner = null;
        string? path = null;
        try
        {
            if (Marshal.PtrToStringUTF8((nint)mode) is not ("r" or "rb" or "rt"))
                return null;
            owner = (ModelImportFileIO)GCHandle.FromIntPtr((nint)io->UserData).Target!;
            path = Path.GetFullPath(Marshal.PtrToStringUTF8((nint)name)!.Replace('\\', Path.DirectorySeparatorChar), owner._directory);
            stream = System.IO.File.OpenRead(path);
            handle = GCHandle.Alloc(stream);
            file = (AssimpFile*)NativeMemory.Alloc((nuint)sizeof(AssimpFile));
            *file = new AssimpFile
            {
                UserData = (byte*)GCHandle.ToIntPtr(handle),
                ReadProc = (delegate* unmanaged[Cdecl]<AssimpFile*, byte*, nuint, nuint, nuint>)&Read,
