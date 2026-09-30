using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Reflection;

using Microsoft.Extensions.Logging;

namespace Beutl;

public partial class BeutlApplication : Hierarchical, IHierarchicalRoot
{
    internal static readonly string s_version;

    static BeutlApplication()
    {
        // Read from this assembly rather than the entry assembly. Every assembly built from the repository
        // carries the version it was built as (root Directory.Build.targets), so this one matches the
        // application's, and a host that is not the application, such as a test runner, gets it too.
        var asm = typeof(BeutlApplication).Assembly;
        var att = asm.GetCustomAttributes<AssemblyMetadataAttribute>()
            .FirstOrDefault(i => i.Key == "NuGetVersion");
        s_version = att?.Value ?? "1.0.0";
    }

    public static BeutlApplication Current { get; } = new();
