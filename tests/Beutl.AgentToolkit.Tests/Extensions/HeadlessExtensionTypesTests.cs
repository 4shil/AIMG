using System.Runtime.Loader;
using System.Text.Json.Nodes;
using Beutl.AgentToolkit.Common;
using Beutl.AgentToolkit.Extensions;
using Beutl.AgentToolkit.Rendering;
using Beutl.AgentToolkit.Schema;
using Beutl.AgentToolkit.Sessions;
using Beutl.AgentToolkit.Tests.Helpers;
using Beutl.AgentToolkit.Tools;
using Beutl.Api.Services;
using Beutl.Graphics.Shapes;
using Beutl.Media;
using Beutl.ProjectSystem;
using Beutl.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace Beutl.AgentToolkit.Tests.Extensions;

// The installed server loads the assemblies of every installed extension package, with tools or not, so that the objects a
// project holds of one are read as what they are: a drawable of an extension that adds no tool is no longer a fallback that
// draws nothing. A package that cannot load here is named by open_project instead of being called not installed.
[TestFixture]
public sealed class HeadlessExtensionTypesTests
{
    private const string Text = "Hello";

    private string _profile = null!;

    [SetUp]
    public void SetUp() => _profile = TestWorkspace.CreateDirectory();

    [Test]
    public void Library_formats_map_each_library_base_type()
    {
        System.Reflection.MethodInfo findFormats = typeof(HeadlessExtensionLoader)
            .GetMethod("FindLibraryFormats", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!;

        Assert.Multiple(() =>
        {
            Assert.That(findFormats, Is.Not.Null);
            Assert.That(findFormats.Invoke(null, [typeof(Beutl.Graphics.Drawable)]),
                Is.EqualTo(new[] { KnownLibraryItemFormats.Drawable, KnownLibraryItemFormats.EngineObject }));
            Assert.That(findFormats.Invoke(null, [typeof(Beutl.Audio.Sound)]),
                Is.EqualTo(new[] { KnownLibraryItemFormats.Sound, KnownLibraryItemFormats.EngineObject }));
            Assert.That(findFormats.Invoke(null, [typeof(Beutl.Graphics.Effects.FilterEffect)]),
                Is.EqualTo(new[] { KnownLibraryItemFormats.FilterEffect }));
            Assert.That(findFormats.Invoke(null, [typeof(Beutl.Audio.Effects.AudioEffect)]),
                Is.EqualTo(new[] { KnownLibraryItemFormats.AudioEffect }));
            Assert.That(findFormats.Invoke(null, [typeof(Beutl.Graphics.Transformation.Transform)]),
                Is.EqualTo(new[] { KnownLibraryItemFormats.Transform }));
            Assert.That(findFormats.Invoke(null, [typeof(Beutl.Media.Brush)]),
                Is.EqualTo(new[] { KnownLibraryItemFormats.Brush }));
            Assert.That(findFormats.Invoke(null, [typeof(Beutl.Media.Geometry)]),
                Is.EqualTo(new[] { KnownLibraryItemFormats.Geometry }));
            Assert.That(findFormats.Invoke(null, [typeof(Beutl.Graphics.Transitions.ClipTransition)]),
                Is.EqualTo(new[] { KnownLibraryItemFormats.ClipTransition }));
            Assert.That(findFormats.Invoke(null, [typeof(Beutl.Animation.Easings.Easing)]),
                Is.EqualTo(new[] { KnownLibraryItemFormats.Easing }));
            Assert.That(findFormats.Invoke(null, [typeof(Beutl.Media.Pen)]),
                Is.EqualTo(new[] { KnownLibraryItemFormats.Pen }));
            Assert.That(findFormats.Invoke(null, [typeof(Beutl.Engine.EngineObject)]),
                Is.EqualTo(new[] { KnownLibraryItemFormats.EngineObject }));
            Assert.That(findFormats.Invoke(null, [typeof(string)]), Is.Empty);
        });
    }

    [Test]
    public async Task A_package_without_library_types_loads_without_registering_items()
    {
        const string assembly = "TypesTestPlain";
        TestExtensionPackages.Install(_profile, "Test.Plain", assembly,
            "public sealed class PlainType { }", BeutlReferences());

        await using InProcessAgentToolkitServer server = await InProcessAgentToolkitServer.StartAsync(_profile);
        IInstalledExtensionPackages packages = server.Services.GetRequiredService<IInstalledExtensionPackages>();

        Assert.That(packages.Packages.Single().LoadFailure, Is.Null);
    }

    [Test]
    public async Task Throwing_constructors_and_internal_helpers_do_not_break_schema_or_effect_discovery()
    {
        const string assembly = "TypesTestDescribeFailures";
        InstallCharacterPackage("Test.DescribeFailures", assembly, """
            public sealed class ThrowingDrawable : TextBlock
            {
                public ThrowingDrawable() => throw new System.InvalidOperationException("needs the editor");
            }

            public sealed class ThrowingEffect : Beutl.Graphics.Effects.FilterEffect
            {
                public ThrowingEffect() => throw new System.InvalidOperationException("needs the editor");

                public override Resource ToResource(Beutl.Composition.CompositionContext context) => new Resource();

                public new sealed class Resource : Beutl.Graphics.Effects.FilterEffect.Resource
                {
                    protected override void ApplyTo(Beutl.Graphics.Effects.FilterEffectContext context) { }
                }
            }

            internal sealed class HiddenDrawable : TextBlock
            {
                public HiddenDrawable() => ScanProperties<HiddenDrawable>();
            }
            """);

        await using InProcessAgentToolkitServer server = await InProcessAgentToolkitServer.StartAsync(_profile);
        CapabilitySchema schema = (await CallAsync<CapabilitySchema>(server, "get_schema", new())).Value!;
        ListEffectsResponse effects = (await CallAsync<ListEffectsResponse>(server, "list_effects", new())).Value!;
        IInstalledExtensionPackages packages = server.Services.GetRequiredService<IInstalledExtensionPackages>();
        TypeDescriptor drawable = schema.Types.Single(type => type.Type == "FakeCharacters.ThrowingDrawable");
        TypeDescriptor effect = schema.Types.Single(type => type.Type == "FakeCharacters.ThrowingEffect");

        Assert.Multiple(() =>
        {
            Assert.That(packages.Packages.Single().LoadFailure, Is.Null);
            Assert.That(drawable.Properties, Is.Empty);
            Assert.That(drawable.BaseFields, Is.Empty);
            Assert.That(effect.Properties, Is.Empty);
            Assert.That(effects.Effects.Select(item => item.Discriminator), Does.Contain(effect.Discriminator));
            Assert.That(schema.Types.Select(type => type.Type), Has.None.EqualTo("FakeCharacters.HiddenDrawable"));
        });
    }

    [Test]
    public async Task A_drawable_of_a_package_without_tools_opens_without_incidents_draws_and_round_trips()
    {
        // An extension that only adds a drawable, as PSD characters and focus lines do: no McpToolExtension in it.
        const string assembly = "TypesTestCharacters";
        InstallCharacterPackage("Test.Characters", assembly);
        string typeName = $"[{assembly}]FakeCharacters:CharacterDrawable";
        (string projectPath, string[] elementPaths) = CreateProject(typeName);

        await using InProcessAgentToolkitServer server = await InProcessAgentToolkitServer.StartAsync(_profile);
        CollectGarbage();
        OpenProjectResponse opened = (await CallAsync<OpenProjectResponse>(server, "open_project", new() { ["path"] = projectPath })).Value!;
        string still = Path.Combine(Path.GetDirectoryName(projectPath)!, "still.png");
        RenderStillResponse rendered = (await CallAsync<RenderStillResponse>(
            server, "render_still", new() { ["outputPath"] = still, ["timeSeconds"] = 0.0 })).Value!;
        await CallAsync<SaveProjectResponse>(server, "save_project", new());
        InstalledExtensionPackage package = server.Services.GetRequiredService<IInstalledExtensionPackages>().Packages.Single();

        JsonObject saved = JsonNode.Parse(File.ReadAllText(elementPaths[0]))!.AsObject()["Objects"]!.AsArray()[0]!.AsObject();
        Assert.Multiple(() =>
        {
            // Neither a TypeNotFound incident nor the warning that an extension is missing.
            Assert.That(opened.RecoveryIncidents, Is.Empty);
            Assert.That(opened.Warnings, Is.Empty);
            // The object is its own type and draws its text; a fallback would draw nothing.
            Assert.That(rendered.VisibilityAnalysis!.VisiblePixels, Is.GreaterThan(0));
            // It is written back as what it is, with the member that only that type has.
            Assert.That(saved["$type"]!.GetValue<string>(), Is.EqualTo(typeName));
            Assert.That(saved["Pose"]?.GetValue<int>(), Is.EqualTo(3));
            Assert.That(AssemblyLoadContext.All.SelectMany(context => context.Assemblies).Select(loaded => loaded.GetName().Name),
                Does.Contain(assembly));
            // The host lists the package as loaded, with the assembly its types are written with.
            Assert.That(package.Name, Is.EqualTo("Test.Characters"));
            Assert.That(package.LoadFailure, Is.Null);
            Assert.That(package.Assemblies, Is.EqualTo(new[] { assembly }));
        });
    }

    [Test]
    public async Task A_package_without_tools_has_its_library_types_described_by_get_schema_without_running_its_extensions()
    {
        // An extension that only adds library types, as extensions without agent tools do. Its Load needs the editor,
        // which the host does not have, so it must not run there.
        const string assembly = "TypesTestSchema";
        string markers = Path.Combine(_profile, "markers.txt");
        TestExtensionPackages.Install(_profile, "Test.Schema", assembly, $$"""
            using System.IO;
            using Beutl;
            using Beutl.Animation.Easings;
            using Beutl.Composition;
            using Beutl.Engine;
            using Beutl.Extensibility;
            using Beutl.Graphics.Effects;
            using Beutl.Graphics.Shapes;

            namespace FakeCharacters;

            public sealed class CharacterDrawable : TextBlock
            {
                public CharacterDrawable() => ScanProperties<CharacterDrawable>();

                public IProperty<int> Pose { get; } = Property.CreateValue(0);
            }

            public sealed class CharacterEffect : FilterEffect
            {
                public CharacterEffect() => ScanProperties<CharacterEffect>();

                public override Resource ToResource(CompositionContext context) => new Resource();

                public new sealed class Resource : FilterEffect.Resource
                {
                    protected override void ApplyTo(FilterEffectContext context) { }
                }
            }

            public sealed class CharacterEasing : Easing
            {
                public override float Ease(float progress) => progress;
            }

            public abstract class HelperDrawable : TextBlock
            {
            }

            [Export]
            public sealed class EditorOnlyExtension : Extension
            {
                public override void Load(IExtensionContext context)
                {
                    File.AppendAllText({{Literal(markers)}}, "load\n");
                    throw new System.InvalidOperationException("needs the editor");
                }
            }
            """, BeutlReferences());

        await using InProcessAgentToolkitServer server = await InProcessAgentToolkitServer.StartAsync(_profile);
        CapabilitySchema schema = (await CallAsync<CapabilitySchema>(
            server, "get_schema", new() { ["includeProperties"] = false })).Value!;
        CapabilitySchema detailedSchema = (await CallAsync<CapabilitySchema>(
            server, "get_schema", new() { ["includeProperties"] = true })).Value!;
        ListEffectsResponse effects = (await CallAsync<ListEffectsResponse>(
            server, "list_effects", new() { ["includePropertyNames"] = false })).Value!;

        TypeDescriptor drawable = schema.Types.Single(type => type.Type == "FakeCharacters.CharacterDrawable");
        TypeDescriptor detailedDrawable = detailedSchema.Types.Single(type => type.Type == "FakeCharacters.CharacterDrawable");
        TypeDescriptor effect = schema.Types.Single(type => type.Type == "FakeCharacters.CharacterEffect");
        TypeDescriptor easing = schema.Types.Single(type => type.Type == "FakeCharacters.CharacterEasing");
        IInstalledExtensionPackages packages = server.Services.GetRequiredService<IInstalledExtensionPackages>();

        Assert.Multiple(() =>
        {
            Assert.That(File.Exists(markers), Is.False, "the extension's Load is for the editor and does not run in the host");
            Assert.That(packages.Packages.Single().LoadFailure, Is.Null);
            Assert.That(drawable.Discriminator, Is.EqualTo($"[{assembly}]FakeCharacters:CharacterDrawable"));
            Assert.That(drawable.Category, Is.EqualTo(KnownLibraryItemFormats.Drawable));
            Assert.That(detailedDrawable.Properties.Select(property => property.Name), Does.Contain("Pose"));
            Assert.That(effect.Discriminator, Is.EqualTo($"[{assembly}]FakeCharacters:CharacterEffect"));
            Assert.That(effect.Category, Is.EqualTo(KnownLibraryItemFormats.FilterEffect));
            Assert.That(easing.Category, Is.EqualTo(KnownLibraryItemFormats.Easing));
            Assert.That(schema.Types.Select(type => type.Type), Has.None.EqualTo("FakeCharacters.HelperDrawable"));
            Assert.That(effects.Effects.Select(item => item.Discriminator), Does.Contain(effect.Discriminator));
        });
    }

    [Test]
    public async Task A_tool_that_cannot_be_created_costs_the_tool_and_not_the_types_of_its_package()
    {
        const string assembly = "TypesTestToolFails";
        InstallCharacterPackage("Test.ToolFails", assembly, """

            [Export]
            public sealed class ThrowsOnCreate : McpToolExtension
            {
                public ThrowsOnCreate() => throw new System.InvalidOperationException("cannot create");

                public override System.Collections.Generic.IReadOnlyList<McpToolDefinition> Tools { get; } = new McpToolDefinition[] { new("never", "Never listed.") };

                public override System.Threading.Tasks.ValueTask<McpToolResult> InvokeAsync(McpToolCall call, System.Threading.CancellationToken cancellationToken)
                    => new(McpToolResult.Text("no"));
            }
            """);
        (string projectPath, _) = CreateProject($"[{assembly}]FakeCharacters:CharacterDrawable");
