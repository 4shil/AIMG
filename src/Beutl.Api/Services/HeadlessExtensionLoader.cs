using System.Diagnostics;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using Beutl.Animation.Easings;
using Beutl.Audio;
using Beutl.Audio.Effects;
using Beutl.Engine;
using Beutl.Extensibility;
using Beutl.Graphics;
using Beutl.Graphics.Effects;
using Beutl.Graphics.Transformation;
using Beutl.Graphics.Transitions;
using Beutl.Media;
using Beutl.Services;
using Microsoft.Extensions.Logging;
using NuGet.Packaging;
using NuGet.Packaging.Core;

namespace Beutl.Api.Services;

/// <summary>
/// Loads the installed packages of a profile into a process that has no editor, such as the MCP server agents install. The
/// assemblies of every extension package load, so that the types a project names, such as the drawables an extension adds,
/// resolve when it is read; the concrete drawables, effects and other engine types of the assemblies are registered in the
/// host's library so that get_schema describes them; and the <see cref="McpToolExtension"/>s of those assemblies are
/// created, which are the tools the server offers, with the <see cref="RuntimeComponentExtension"/>s beside them, which are
/// the software that the tools can have installed. Nothing else of a package is created: its other extensions are for the
/// editor. A package that cannot load here is skipped, logged and listed in <see cref="Packages"/> with why; an extension
/// that cannot load here, for example because it needs the editor's UI types, is skipped and logged, and the rest of its
/// package still loads.
/// </summary>
internal sealed class HeadlessExtensionLoader : IAsyncDisposable
{
    private static readonly TimeSpan s_drainTimeout = TimeSpan.FromSeconds(5);

    private readonly string _profileDirectory;
    private readonly ExtensionProvider _provider;
    private readonly ExtensionContext _context;
    private readonly ExtensionSettingsStore _settings;
    private readonly PackageAssemblyLoader _assemblies;
    private readonly Beutl.Services.LibraryService _library;
    private readonly ILogger _logger;
    private readonly object _gate = new();
    // Every package whose assemblies are loaded, with or without tools. The list keeps each load context alive: a
    // collectible context that nothing refers to is unloaded, and its types would stop resolving.
    private readonly List<LoadedPackage> _loaded = [];
    private readonly List<PackageStatus> _statuses = [];
    private bool _disposed;

    // services are what Extension.Load sees as IExtensionContext.Services.
    public HeadlessExtensionLoader(
        string profileDirectory,
        ExtensionProvider provider,
        IServiceProvider services,
        Beutl.Services.LibraryService library,
        ILogger logger)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(profileDirectory);
        ArgumentNullException.ThrowIfNull(provider);
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(library);
        ArgumentNullException.ThrowIfNull(logger);
        _profileDirectory = profileDirectory;
        _provider = provider;
        _context = new ExtensionContext(services);
        _library = library;
        _logger = logger;
        _settings = new ExtensionSettingsStore(Path.Combine(profileDirectory, "extensionsSettings.json"));
        // The editor's check results name the assemblies of the editor, which this host does not have, so this host keeps
        // its own: one file for both would have each overwrite the other's result for the same package.
        _assemblies = new PackageAssemblyLoader(new PackageCompatibility(
            new PackageApiCheckCache(Path.Combine(profileDirectory, "packageApiChecks.mcp.json"))));
    }

    // The extension packages the profile has installed, in the order they were loaded, with whether each loaded: what a
    // project says about an object whose type this host cannot load names the package that holds it.
    public IReadOnlyList<PackageStatus> Packages
    {
        get
        {
            lock (_gate)
            {
                return [.. _statuses];
            }
        }
    }

    // Loads the packages the profile has installed, in the order of their names, as the editor does.
    public void LoadInstalledPackages()
    {
        long started = Stopwatch.GetTimestamp();
        var repository = new InstalledPackageRepository(_profileDirectory);
        var resolver = new PackagePathResolver(Path.Combine(_profileDirectory, "packages"));
        foreach (PackageIdentity identity in repository.GetLocalPackages().OrderBy(package => package.Id, StringComparer.OrdinalIgnoreCase))
        {
            try
            {
                if (PackageManager.ReadInstalledPackage(identity, resolver) is { } package)
                {
                    LoadPackage(package);
                }
                else
                {
                    // The profile lists it, and its folder is gone: its types are named by the package's own id.
                    _logger.LogWarning("Skipping package {PackageId}: its folder is not in the profile's packages folder.", identity.Id);
                    RecordStatus(new PackageStatus(
                        identity.Id, identity.Version.ToString(), [], "its files are not in the profile's packages folder"));
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Skipping package {PackageId}: it could not be read.", identity.Id);
                // Its assemblies are not known, so a type name is matched to it by the package's own id.
                RecordStatus(new PackageStatus(identity.Id, identity.Version.ToString(), [], Describe(ex)));
            }
        }

        // What the start of the server spends on the packages, which grows with the number installed.
        IReadOnlyList<PackageStatus> packages = Packages;
        _logger.LogInformation(
            "Loaded the installed packages in {Elapsed} ms: {Loaded} loaded, {Failed} could not be loaded here.",
            (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds,
            packages.Count(package => package.Failure is null),
            packages.Count(package => package.Failure is not null));
    }

    private void LoadPackage(LocalPackage package)
    {
        if (package.Tags.GetPackageKind() != PackageKind.Extension)
            return;

        // The assemblies of every package load, with or without tools: the types of the objects in a project resolve
        // by the name of the assembly that holds them, and an extension that only adds drawables or effects has no
        // tools to be loaded for.
        Assembly[] assemblies;
        PluginLoadContext loadContext;
        try
        {
            (assemblies, loadContext) = _assemblies.Load(package, package.InstalledPath);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(
                ex,
                "Skipping package {PackageId}: it could not be loaded here, so a project keeps the data of its types and does not draw them.",
                package.Name);
            RecordStatus(new PackageStatus(package.Name, package.Version, FindAssemblyNames(package), Describe(ex)));
            return;
        }

        // The package stays loaded whatever its tools do: a tool that cannot load here costs the tool, not the types.
        var extensions = new List<Extension>();
        try
        {
            // A package that never mentions McpToolExtension cannot hold one, so it is not scanned or created from. The
            // check is for the whole package: an exported tool can inherit McpToolExtension through a base class in
            // another assembly of the package, and its own assembly then need not name McpToolExtension.
            bool mayHoldTools = assemblies.Any(assembly => ReferencesMcpToolExtension(assembly.Location));
            IEnumerable<Type> types = mayHoldTools ? assemblies.SelectMany(assembly => FindExtensionTypes(assembly, package)) : [];
            // The software first, which a tool may look for as it loads.
            foreach (Type type in types.OrderBy(type => type.IsAssignableTo(typeof(McpToolExtension))))
            {
                if (TryCreate(type, package) is { } extension)
                    extensions.Add(extension);
            }

            if (extensions.Count > 0)
            {
                foreach (Extension extension in extensions)
                    ExtensionGuard.SetPackage(extension, package);
                _provider.AddExtensions(package.LocalId, extensions);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Skipping the MCP tools of package {PackageId}: they could not be loaded here.", package.Name);
            foreach (Extension extension in extensions)
                RollBack(extension, unload: true);
            extensions.Clear();
        }

        RegisterLibraryItems(package, assemblies);

        lock (_gate)
        {
            _loaded.Add(new LoadedPackage(package, loadContext, extensions));
        }

        RecordStatus(new PackageStatus(
            package.Name, package.Version, [.. assemblies.Select(assembly => assembly.GetName().Name).OfType<string>()], null));

        if (extensions.OfType<McpToolExtension>().Count() is > 0 and var toolExtensions)
        {
            _logger.LogInformation(
                "Loaded {Count} MCP tool extension(s) of package {PackageId}.", toolExtensions, package.Name);
        }
        else
        {
            _logger.LogInformation(
                "Loaded the assemblies of package {PackageId}, which have no MCP tools, so that its types resolve.", package.Name);
        }
    }

    private void RecordStatus(PackageStatus status)
    {
        lock (_gate)
        {
            _statuses.Add(status);
        }
    }

    // The assemblies of a package that did not load, by name, when they can be found.
    private IReadOnlyList<string> FindAssemblyNames(LocalPackage package)
    {
        try
        {
            return [.. _assemblies.FindAssemblyPaths(package.InstalledPath).Select(Path.GetFileNameWithoutExtension).OfType<string>()];
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return [];
        }
    }

    // One line for a warning that an agent reads: for a package built for another Beutl, which APIs of it this one lacks, and
    // for any other failure the first line of what went wrong with the kind of exception that raised it.
    private static string Describe(Exception exception)
    {
        if (exception is PackageApiMismatchException mismatch)
        {
            string examples = string.Join(", ", mismatch.Problems.Take(3).Select(problem => problem.Api));
            string builtFor = mismatch.Package.TargetVersion is { } target ? $"it was built for Beutl {target} and uses" : "it uses";
            return $"{builtFor} {mismatch.Problems.Count} API(s) that Beutl {BeutlApplication.Version} does not have, such as {examples}";
        }

        Exception cause = exception.GetBaseException();
        string line = cause.Message.Split('\n', 2)[0].Trim();
        if (line.Length > 200)
            line = line[..200] + "...";

        return line.Length == 0 ? cause.GetType().Name : $"{cause.GetType().Name}: {line}";
    }

    // The public types that are exported as extensions and derive from McpToolExtension or RuntimeComponentExtension. A type
    // that needs what this host lacks, such as the editor's UI types, cannot load, and the others of the assembly still do.
    private IEnumerable<Type> FindExtensionTypes(Assembly assembly, LocalPackage package)
    {
        Type[] types;
        try
        {
            types = assembly.GetTypes();
        }
        catch (ReflectionTypeLoadException ex)
        {
            _logger.LogInformation(
                "{Count} type(s) of {Assembly} in package {PackageId} cannot load here and are skipped: {Reason}",
                ex.Types.Count(type => type is null), assembly.GetName().Name, package.Name,
                ex.LoaderExceptions.FirstOrDefault()?.Message);
            types = [.. ex.Types.OfType<Type>()];
        }

        foreach (Type type in types)
        {
            bool isExtension;
            try
