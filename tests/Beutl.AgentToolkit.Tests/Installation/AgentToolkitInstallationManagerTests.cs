using System.Text.Json.Nodes;
using Beutl.AgentToolkit.Installation;

namespace Beutl.AgentToolkit.Tests.Installation;

[TestFixture]
public sealed class AgentToolkitInstallationManagerTests
{
    private static readonly AgentToolkitMcpServerCommand s_server = new("beutl-mcp", []);
    private static readonly IReadOnlySet<string> s_optional = new HashSet<string> { "group" };

    private static readonly AgentToolkitAsset[] s_assets =
    [
        new(AgentToolkitAssetKind.Skill, "edit/SKILL.md", "edit v1"),
        new(AgentToolkitAssetKind.Skill, "edit/references/more.md", "more v1"),
        new(AgentToolkitAssetKind.Skill, "film/SKILL.md", "film v1") { OptionalGroup = "group" },
        new(AgentToolkitAssetKind.Subagent, "builder.md", "---\nname: builder\ndescription: Builds.\n---\nBuild v1"),
    ];

    private string _root = null!;
    private string _home = null!;
    private string _manifest = null!;

    [SetUp]
    public void SetUp()
    {
        // Canonical, as the installer records a path: the temp folder of macOS is behind a link.
        _root = FilePathComparison.ResolveCanonicalPath(
            Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "beutl-installations-" + Guid.NewGuid().ToString("N"))).FullName);
        _home = Directory.CreateDirectory(Path.Combine(_root, "home")).FullName;
        _manifest = Path.Combine(_root, "manifest.json");
    }

    [TearDown]
    public void TearDown() => Directory.Delete(_root, recursive: true);

    private AgentToolkitInstallationManager Manager(AgentToolkitAsset[]? assets = null, string? preferred = null) => new()
    {
        ManifestPath = _manifest,
        UserProfile = _home,
        Assets = assets ?? s_assets,
        PreferredAgentId = preferred,
        RunMcpCli = _ => Task.FromResult(new McpCliResult(true, 0, "")),
    };

    private static AgentToolkitAsset[] Newer() => [s_assets[0] with { Content = "edit v2" }, .. s_assets.Skip(1)];

    private AgentToolkitInstallRequest Request(
        string agentId, string? project = null, bool skills = true, bool subagents = true, bool mcp = true,
        IReadOnlySet<string>? groups = null, AgentToolkitOverrides? overrides = null)
        => new(AgentToolkitTarget.Resolve(
            agentId, project is null ? AgentInstallScope.Global : AgentInstallScope.Project, project ?? "",
            overrides ?? new AgentToolkitOverrides(), _home))
        {
            InstallSkills = skills,
            InstallSubagents = subagents,
            InstallMcp = mcp,
            McpServer = s_server,
            OptionalGroups = groups ?? AgentToolkitOptionalGroups.None,
        };

    private string Project(string name = "project") => Directory.CreateDirectory(Path.Combine(_root, name)).FullName;

    private static AgentToolkitInstallationStatus Of(IEnumerable<AgentToolkitInstallationStatus> list, string agentId)
        => list.Single(status => status.Installation.AgentId == agentId);

    // What a version from before installations were recorded leaves in the manifest.
    private void ForgetInstallations(bool forgetMcp = false)
    {
        AgentToolkitInstallManifest manifest = AgentToolkitInstallManifestStore.Load(_manifest)!;
        AgentToolkitInstallManifestStore.Save(_manifest, manifest with
        {
            Installations = null,
            McpTargets = forgetMcp ? null : manifest.McpTargets,
            McpLayout = forgetMcp ? 0 : manifest.McpLayout,
        });
    }

    [Test]
    public async Task Each_installation_stays_outdated_until_it_is_updated_itself()
    {
        AgentToolkitInstallationManager old = Manager();
        await old.InstallAsync(Request("claude-code"));
        await old.InstallAsync(Request("cursor"));
        Assert.That(old.List(AgentToolkitOptionalGroups.None).Select(status => status.State),
            Is.All.EqualTo(AgentToolkitInstallationState.UpToDate));

        AgentToolkitInstallationManager updated = Manager(Newer());
        IReadOnlyList<AgentToolkitInstallationStatus> before = updated.List(AgentToolkitOptionalGroups.None);
        await updated.UpdateAsync(Of(before, "cursor"), s_server, AgentToolkitOptionalGroups.None);
        IReadOnlyList<AgentToolkitInstallationStatus> after = updated.List(AgentToolkitOptionalGroups.None);

        Assert.Multiple(() =>
        {
            Assert.That(before.Select(status => status.State), Is.All.EqualTo(AgentToolkitInstallationState.Outdated));
            Assert.That(before.Select(status => status.IsBehindBundle), Is.All.True);
            Assert.That(Of(after, "cursor").State, Is.EqualTo(AgentToolkitInstallationState.UpToDate));
            // One record of what the last install took used to hide this one.
            Assert.That(Of(after, "claude-code").State, Is.EqualTo(AgentToolkitInstallationState.Outdated));
            Assert.That(File.ReadAllText(Path.Combine(_home, ".cursor", "skills", "edit", "SKILL.md")), Is.EqualTo("edit v2"));
            Assert.That(File.ReadAllText(Path.Combine(_home, ".claude", "skills", "edit", "SKILL.md")), Is.EqualTo("edit v1"));
        });
    }

    [Test]
    public async Task An_update_installs_the_parts_the_installation_has_and_no_others()
    {
        string project = Project();
        await Manager().InstallAsync(Request("claude-code", project, skills: false, mcp: false));

        // A newer skill is no reason to update an installation without skills.
        AgentToolkitInstallationManager newerSkill = Manager(Newer());
        Assert.That(newerSkill.List(AgentToolkitOptionalGroups.None).Single().State,
            Is.EqualTo(AgentToolkitInstallationState.UpToDate));

        AgentToolkitInstallationManager newerAgent = Manager([.. s_assets.Take(3), s_assets[3] with { Content = "Build v2" }]);
        AgentToolkitInstallationStatus status = newerAgent.List(AgentToolkitOptionalGroups.None).Single();
        Assert.That(status, Is.EqualTo(status with
        {
            HasSkills = false,
            HasSubagents = true,
            HasMcp = false,
            State = AgentToolkitInstallationState.Outdated,
        }));
        await newerAgent.UpdateAsync(status, s_server, AgentToolkitOptionalGroups.None);

        Assert.Multiple(() =>
        {
            Assert.That(newerAgent.List(AgentToolkitOptionalGroups.None).Single().State,
                Is.EqualTo(AgentToolkitInstallationState.UpToDate));
            Assert.That(File.ReadAllText(Path.Combine(project, ".claude", "agents", "builder.md")), Is.EqualTo("Build v2"));
            Assert.That(Directory.Exists(Path.Combine(project, ".claude", "skills")), Is.False);
            Assert.That(File.Exists(Path.Combine(project, ".mcp.json")), Is.False);
        });
    }

    [Test]
    public async Task Parts_installed_one_after_another_are_one_installation()
    {
        string project = Project();
        AgentToolkitInstallationManager manager = Manager();
        await manager.InstallAsync(Request("claude-code", project, subagents: false, mcp: false));
        await Manager(Newer()).InstallAsync(Request("claude-code", project, skills: false));

        AgentToolkitInstallationStatus status = Manager(Newer()).List(AgentToolkitOptionalGroups.None).Single();
        Assert.Multiple(() =>
        {
            Assert.That((status.HasSkills, status.HasSubagents, status.HasMcp), Is.EqualTo((true, true, true)));
            // The second install did not touch the skills, which are the older ones.
            Assert.That(status.State, Is.EqualTo(AgentToolkitInstallationState.Outdated));
        });
    }

    // The settings turn the optional skills on and off: an installation then differs from them, but not from the bundle.
    [Test]
    public async Task Turning_an_optional_group_on_or_off_asks_to_update_the_installed_skills()
    {
        AgentToolkitInstallationManager manager = Manager();
        await manager.InstallAsync(Request("cursor"));
        await manager.InstallAsync(Request("claude-code", skills: false, mcp: false));

        AgentToolkitInstallationStatus turnedOn = Of(manager.List(s_optional), "cursor");
        AgentToolkitInstallationState withoutSkills = Of(manager.List(s_optional), "claude-code").State;
        await manager.UpdateAsync(turnedOn, s_server, s_optional);
        string film = Path.Combine(_home, ".cursor", "skills", "film", "SKILL.md");
        bool installed = File.Exists(film);
        AgentToolkitInstallationState on = Of(manager.List(s_optional), "cursor").State;
        AgentToolkitInstallationStatus turnedOff = Of(manager.List(AgentToolkitOptionalGroups.None), "cursor");
        await manager.UpdateAsync(turnedOff, s_server, AgentToolkitOptionalGroups.None);

        Assert.Multiple(() =>
        {
            Assert.That((turnedOn.State, turnedOn.IsBehindBundle), Is.EqualTo((AgentToolkitInstallationState.Outdated, false)));
            Assert.That(withoutSkills, Is.EqualTo(AgentToolkitInstallationState.UpToDate));
            Assert.That(installed, Is.True);
            Assert.That(on, Is.EqualTo(AgentToolkitInstallationState.UpToDate));
            Assert.That((turnedOff.State, turnedOff.IsBehindBundle), Is.EqualTo((AgentToolkitInstallationState.Outdated, false)));
            Assert.That(File.Exists(film), Is.False);
        });
    }

    [Test]
    public async Task A_change_to_an_optional_group_concerns_only_the_installations_that_took_it()
    {
        AgentToolkitInstallationManager manager = Manager();
        await manager.InstallAsync(Request("cursor"));
        await manager.InstallAsync(Request("claude-code", groups: s_optional));
        AgentToolkitInstallationManager newer = Manager([.. s_assets.Take(2), s_assets[2] with { Content = "film v2" }, s_assets[3]]);

        Assert.Multiple(() =>
        {
            Assert.That(Of(newer.List(AgentToolkitOptionalGroups.None), "cursor").IsBehindBundle, Is.False);
            Assert.That(Of(newer.List(s_optional), "claude-code").IsBehindBundle, Is.True);
        });
    }

    // As on a PC where several agents were set up over the months: only the paths are recorded.
    [Test]
    public async Task Installations_of_earlier_versions_are_told_from_their_folders()
    {
        string project = Project();
        AgentToolkitInstallationManager manager = Manager();
        await manager.InstallAsync(Request("codex"));
        await manager.InstallAsync(Request("claude-code", skills: false));
        await manager.InstallAsync(Request("opencode"));
        await manager.InstallAsync(Request("cursor", project));
        await manager.InstallAsync(Request(AgentToolkitTarget.CustomAgentId, Project("custom"), overrides: new("my-skills", "my-agents")));
        ForgetInstallations();

        AgentToolkitInstallationStatus[] list = [.. manager.List(AgentToolkitOptionalGroups.None)];

        Assert.That(
            list.Select(status => (
                status.Installation.AgentId, status.Installation.Scope, status.Installation.Root,
                (status.HasSkills, status.HasSubagents, status.HasMcp), status.State)),
            Is.EquivalentTo(new[]
            {
                ("codex", AgentInstallScope.Global, _home, (true, true, true), AgentToolkitInstallationState.UpToDate),
                ("claude-code", AgentInstallScope.Global, _home, (false, true, true), AgentToolkitInstallationState.UpToDate),
                ("opencode", AgentInstallScope.Global, _home, (true, false, false), AgentToolkitInstallationState.UpToDate),
                ("cursor", AgentInstallScope.Project, project, (true, false, true), AgentToolkitInstallationState.UpToDate),
                (AgentToolkitTarget.CustomAgentId, AgentInstallScope.Project, Path.Combine(_root, "custom"), (true, true, true),
                    AgentToolkitInstallationState.UpToDate),
            }));
    }

    [Test]
    public async Task Unrecorded_installations_are_compared_by_their_files_and_updated_one_by_one()
    {
        AgentToolkitInstallationManager manager = Manager();
        await manager.InstallAsync(Request("codex"));
        await manager.InstallAsync(Request("claude-code"));
        ForgetInstallations();

        AgentToolkitInstallationManager newer = Manager(Newer());
        IReadOnlyList<AgentToolkitInstallationStatus> before = newer.List(AgentToolkitOptionalGroups.None);
        await newer.UpdateAsync(Of(before, "codex"), s_server, AgentToolkitOptionalGroups.None);
        IReadOnlyList<AgentToolkitInstallationStatus> after = newer.List(AgentToolkitOptionalGroups.None);

        Assert.Multiple(() =>
        {
            Assert.That(before.Select(status => status.State), Is.All.EqualTo(AgentToolkitInstallationState.Outdated));
            Assert.That(Of(after, "codex").State, Is.EqualTo(AgentToolkitInstallationState.UpToDate));
            Assert.That(Of(after, "claude-code").State, Is.EqualTo(AgentToolkitInstallationState.Outdated));
            Assert.That(AgentToolkitInstallManifestStore.Load(_manifest)!.Installations!.Select(item => item.AgentId),
                Is.EquivalentTo(new[] { "codex", "claude-code" }));
        });
    }

    // An update deletes a skill that is no longer shipped only while it is as it was installed.
    [Test]
    public async Task A_retired_skill_asks_for_an_update_unless_it_was_edited()
    {
        await Manager([.. s_assets, new(AgentToolkitAssetKind.Skill, "retired/SKILL.md", "retired")]).InstallAsync(Request("opencode"));
        ForgetInstallations();
        AgentToolkitInstallationState unedited = Manager().List(AgentToolkitOptionalGroups.None).Single().State;

        File.WriteAllText(Path.Combine(_home, ".config", "opencode", "skills", "retired", "SKILL.md"), "mine now");

        Assert.Multiple(() =>
        {
            Assert.That(unedited, Is.EqualTo(AgentToolkitInstallationState.Outdated));
            Assert.That(Manager().List(AgentToolkitOptionalGroups.None).Single().State, Is.EqualTo(AgentToolkitInstallationState.UpToDate));
        });
    }

    [Test]
    public async Task A_shared_folder_goes_to_the_preferred_agent_and_else_to_the_shared_entry()
    {
        string project = Project();
        await Manager().InstallAsync(Request("zed", project));
        ForgetInstallations();

        string Shown(string? preferred) => Manager(preferred: preferred).List(AgentToolkitOptionalGroups.None).Single().Installation.AgentId;

        Assert.Multiple(() =>
        {
            Assert.That(Shown("zed"), Is.EqualTo("zed"));
            Assert.That(Shown("claude-code"), Is.EqualTo("universal"));
            Assert.That(Shown(null), Is.EqualTo("universal"));
        });
    }

    // Versions before the registrations were recorded wrote "beutl-agent" and "beutl-live", the latter with a token.
    [Test]
    public async Task An_unrecorded_registration_is_found_in_the_configuration_and_replaced()
    {
        string project = Project(), plain = Project("plain");
        await Manager().InstallAsync(Request("cursor", project));
        await Manager().InstallAsync(Request("cursor", plain, mcp: false));
        ForgetInstallations(forgetMcp: true);
        string config = Path.Combine(project, ".cursor", "mcp.json");
        File.WriteAllText(config, """{"mcpServers":{"beutl-agent":{},"beutl-live":{"url":"http://127.0.0.1/"},"other":{}}}""");

        AgentToolkitInstallationManager manager = Manager();
        IReadOnlyList<AgentToolkitInstallationStatus> before = manager.List(AgentToolkitOptionalGroups.None);
        AgentToolkitInstallationStatus outdated = before.Single(status => status.Installation.Root == project);
        await manager.UpdateAsync(outdated, s_server, AgentToolkitOptionalGroups.None);

        Assert.Multiple(() =>
        {
            Assert.That((outdated.HasMcp, outdated.State), Is.EqualTo((true, AgentToolkitInstallationState.Outdated)));
            AgentToolkitInstallationStatus other = before.Single(status => status.Installation.Root == plain);
            Assert.That((other.HasMcp, other.State), Is.EqualTo((false, AgentToolkitInstallationState.UpToDate)));
            Assert.That(JsonNode.Parse(File.ReadAllText(config))!["mcpServers"]!.AsObject().Select(entry => entry.Key),
                Is.EquivalentTo(new[] { "beutl-agent", "other" }));
            Assert.That(manager.List(AgentToolkitOptionalGroups.None).Select(status => status.State),
                Is.All.EqualTo(AgentToolkitInstallationState.UpToDate));
            Assert.That(AgentToolkitInstallManifestStore.Load(_manifest)!.McpLayout,
                Is.EqualTo(AgentToolkitInstallManifest.CurrentMcpLayout));
        });
    }

    // As a dotfiles manager keeps it: the agent's file is a link to the configuration.
    [Test]
    public async Task An_unrecorded_registration_behind_a_link_is_listed_once_after_the_update()
    {
        string project = Project(), kept = Path.Combine(project, "kept.json"), config = Path.Combine(project, ".cursor", "mcp.json");
        await Manager().InstallAsync(Request("cursor", project));
        ForgetInstallations(forgetMcp: true);
        File.Move(config, kept);
        try
        {
            File.CreateSymbolicLink(config, kept);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            Assert.Ignore("Symlink creation is unavailable.");
        }
