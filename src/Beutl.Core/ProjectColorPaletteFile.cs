using System.Collections.Immutable;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Beutl;

// The palettes kept with a project, in a JSON file beside the project file and named after it (MyProject.bep keeps
// MyProject.palettes.json) rather than in it, since the project file holds only what the project renders. A project
// without palettes has no file, and a file this version cannot read, such as one from a later version or one left
// with conflict markers, is never written over.
internal static class ProjectColorPaletteFile
{
    internal const string Suffix = ".palettes.json";

    // The format this version reads and writes. A change that this version could not read raises it.
    internal const int CurrentVersion = 1;

    private const string VersionProperty = "Version";
    private const string PalettesProperty = "Palettes";

    internal static string GetPath(string projectPath)
        => Path.Combine(
            Path.GetDirectoryName(projectPath) ?? string.Empty,
            Path.GetFileNameWithoutExtension(projectPath) + Suffix);

    // The palettes in the file, or none when there is no file. A file this version cannot read gives none and
    // canWrite false.
    internal static ImmutableArray<ColorPalette> Read(string path, out bool canWrite)
    {
        canWrite = false;
        try
        {
