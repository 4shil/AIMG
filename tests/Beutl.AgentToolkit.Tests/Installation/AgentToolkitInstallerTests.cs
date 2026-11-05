using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using Beutl.AgentToolkit.Installation;

namespace Beutl.AgentToolkit.Tests.Installation;

public sealed class AgentToolkitInstallerTests
{
    private string _tempRoot = null!;

    [SetUp]
    public void SetUp()
    {
        _tempRoot = Path.Combine(
            TestContext.CurrentContext.WorkDirectory,
            "agent-toolkit-install-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempRoot);
    }

    [TearDown]
    public void TearDown()
    {
        if (Directory.Exists(_tempRoot))
        {
            Directory.Delete(_tempRoot, true);
        }
    }

    [Test]
    public async Task Removal_keeps_a_concurrent_edit_to_the_shared_config()
    {
        string path = Path.Combine(_tempRoot, ".mcp.json");
        File.WriteAllText(path, "{}");
        const string changed = """{"other":true}""";
        await Assert.ThrowsAsync<IOException>(() => McpConfigFile.ReplaceAsync(path, "{}", async (_, _, token) =>
        {
            await File.WriteAllTextAsync(path, changed, token);
        }, CancellationToken.None, "{}"));
        Assert.That(File.ReadAllText(path), Is.EqualTo(changed));
        Assert.That(Directory.GetFiles(_tempRoot), Has.Length.EqualTo(1));
    }

    // The film-craft skill: a Beutl SKILL.md and HyperFrames' references, copied unchanged.
    private static readonly string[] s_filmCraftFiles =
    [
        "beutl-agent-film-craft/SKILL.md",
        "beutl-agent-film-craft/references/LICENSE", "beutl-agent-film-craft/references/SOURCE.md",
        "beutl-agent-film-craft/references/story.md", "beutl-agent-film-craft/references/spec.md",
        "beutl-agent-film-craft/references/look.md", "beutl-agent-film-craft/references/motion.md",
        "beutl-agent-film-craft/references/film.md", "beutl-agent-film-craft/references/sound.md",
        "beutl-agent-film-craft/references/review.md", "beutl-agent-film-craft/references/storyboard.md",
        "beutl-agent-film-craft/references/types/launch.md", "beutl-agent-film-craft/references/types/vertical.md",
    ];

    [Test]
    public void BundledAssets_LoadsEditingSkillsAndSubagents()
    {
        IReadOnlyList<AgentToolkitAsset> assets = BundledAgentToolkitAssets.Load();
        Assert.Multiple(() =>
        {
            Assert.That(assets.Where(asset => asset.Kind == AgentToolkitAssetKind.Skill).Select(asset => asset.RelativePath),
                Is.EquivalentTo(new[]
                {
                    "beutl-agent-timeline-from-shotlist/SKILL.md", "beutl-agent-look-effect-chain/SKILL.md",
                    "beutl-agent-reanimate/SKILL.md",
                    "beutl-agent-sound-design/SKILL.md",
                    "beutl-agent-source-grounding/SKILL.md", "beutl-agent-source-grounding/agents/openai.yaml",
                    "media-asset-sourcing/SKILL.md", "media-asset-sourcing/references/sources.md"
                }.Concat(s_filmCraftFiles)));
            Assert.That(assets.Where(asset => asset.Kind == AgentToolkitAssetKind.Subagent).Select(asset => asset.RelativePath),
                Is.EquivalentTo(new[] { "beutl-agent-timeline-builder.md", "beutl-agent-look-applier.md" }));
            Assert.That(assets.All(asset => !string.IsNullOrWhiteSpace(asset.Content)), Is.True);
        });
    }

    // Only the film-craft skill is optional; every other asset is offered whatever the settings.
    [Test]
    public void BundledAssets_MarkTheFilmCraftSkillAsItsOwnOptionalGroup()
    {
        IReadOnlyList<AgentToolkitAsset> assets = BundledAgentToolkitAssets.Load();
        Assert.Multiple(() =>
        {
            Assert.That(assets.Where(asset => asset.OptionalGroup is not null).Select(asset => asset.RelativePath),
                Is.EquivalentTo(s_filmCraftFiles));
            Assert.That(assets.Where(asset => asset.OptionalGroup is not null).Select(asset => asset.OptionalGroup).Distinct(),
                Is.EqualTo(new[] { AgentToolkitOptionalGroups.FilmCraft }));
            Assert.That(assets.Offered(AgentToolkitOptionalGroups.None).Select(asset => asset.RelativePath),
                Is.EquivalentTo(assets.Select(asset => asset.RelativePath).Except(s_filmCraftFiles)));
            Assert.That(assets.Offered(AgentToolkitOptionalGroups.Parse(AgentToolkitOptionalGroups.FilmCraft)), Is.EqualTo(assets));
        });
    }

    // Every file under Installation/Assets is bundled with its text as it is on disk, so a file a sync adds to the
    // film-craft references cannot be left out of the csproj or of BundledAgentToolkitAssets.
    [Test]
    public void BundledAssets_AreEveryFileOfTheAssetsFolderAsItIsOnDisk()
    {
        string assetsDirectory = Path.Combine(
            FindRepositoryRoot(), "src", "Beutl.AgentToolkit", "Installation", "Assets");
        Dictionary<string, string> onDisk = Directory
            .EnumerateFiles(assetsDirectory, "*", SearchOption.AllDirectories)
            .ToDictionary(
                path => Path.GetRelativePath(assetsDirectory, path).Replace(Path.DirectorySeparatorChar, '/'),
                path => File.ReadAllText(path));
        Dictionary<string, string> bundled = BundledAgentToolkitAssets.Load().ToDictionary(
            asset => (asset.Kind == AgentToolkitAssetKind.Skill ? "skills/" : "agents/") + asset.RelativePath,
            asset => asset.Content);

        Assert.That(bundled, Is.EquivalentTo(onDisk));
    }

    private static string FindRepositoryRoot([CallerFilePath] string source = "")
    {
        for (DirectoryInfo? directory = new FileInfo(source).Directory; directory is not null; directory = directory.Parent)
        {
            if (File.Exists(Path.Combine(directory.FullName, "Beutl.slnx")))
                return directory.FullName;
        }

        throw new DirectoryNotFoundException("Could not locate the Beutl repository root.");
    }

    [Test]
    public async Task InstallAsync_WritesBundledSkillMetadata()
    {
        await AgentToolkitInstaller.InstallAsync(
            new AgentToolkitInstallOptions
            {
                AgentRoot = _tempRoot,
                InstallSubagents = false,
                InstallMcp = false,
            },
            BundledAgentToolkitAssets.Load());

        string metadataPath = Path.Combine(
            _tempRoot,
            "skills",
            "beutl-agent-source-grounding",
            "agents",
            "openai.yaml");
        string sourcesReferencePath = Path.Combine(
            _tempRoot,
            "skills",
            "media-asset-sourcing",
            "references",
            "sources.md");

        Assert.Multiple(() =>
        {
            Assert.That(File.Exists(metadataPath), Is.True);
            Assert.That(File.ReadAllText(metadataPath), Does.Contain("Beutl Agent Source Grounding"));
            Assert.That(File.Exists(sourcesReferencePath), Is.True);
            Assert.That(File.ReadAllText(sourcesReferencePath), Does.Contain("yt-dlp"));
        });
    }

    [Test]
    public async Task InstallAsync_LeavesOptionalSkillsOutByDefault()
    {
        AgentToolkitInstallResult result = await AgentToolkitInstaller.InstallAsync(
            new AgentToolkitInstallOptions
            {
                AgentRoot = _tempRoot,
                InstallSubagents = false,
                InstallMcp = false,
            },
            BundledAgentToolkitAssets.Load());

        string skills = Path.Combine(_tempRoot, "skills");
        Assert.Multiple(() =>
        {
            Assert.That(Directory.Exists(Path.Combine(skills, "beutl-agent-film-craft")), Is.False);
            Assert.That(File.Exists(Path.Combine(skills, "beutl-agent-timeline-from-shotlist", "SKILL.md")), Is.True);
            Assert.That(result.InstalledFiles, Has.None.Contains("beutl-agent-film-craft"));
            Assert.That(result.AssetFileRecords.Select(record => record.Path), Has.None.Contains("beutl-agent-film-craft"));
        });
    }

    [Test]
    public async Task InstallAsync_WritesAnOptionalSkillWhileItsGroupIsOn()
    {
        IReadOnlyList<AgentToolkitAsset> assets = BundledAgentToolkitAssets.Load();
        AgentToolkitInstallResult result = await AgentToolkitInstaller.InstallAsync(
            new AgentToolkitInstallOptions
            {
                AgentRoot = _tempRoot,
                InstallSubagents = false,
                InstallMcp = false,
                OptionalGroups = AgentToolkitOptionalGroups.Parse(AgentToolkitOptionalGroups.FilmCraft),
            },
            assets);

        string skills = Path.Combine(_tempRoot, "skills");
        Assert.Multiple(() =>
        {
            foreach (string relativePath in s_filmCraftFiles)
            {
                string path = Path.Combine(skills, relativePath.Replace('/', Path.DirectorySeparatorChar));
                // The references are written as they are bundled, so they stay HyperFrames' text.
                Assert.That(File.ReadAllBytes(path),
                    Is.EqualTo(System.Text.Encoding.UTF8.GetBytes(assets.Single(asset => asset.RelativePath == relativePath).Content)),
                    relativePath);
                Assert.That(result.AssetFileRecords.Select(record => record.Path), Does.Contain(path));
            }

            Assert.That(File.Exists(Path.Combine(skills, "beutl-agent-timeline-from-shotlist", "SKILL.md")), Is.True);
        });
    }

    // Skills off writes no skill, an optional one included.
    [Test]
    public async Task InstallAsync_WritesNoOptionalSkillWhenSkillsAreOff()
    {
        AgentToolkitInstallResult result = await AgentToolkitInstaller.InstallAsync(
            new AgentToolkitInstallOptions
            {
                AgentRoot = _tempRoot,
                InstallSkills = false,
                InstallSubagents = false,
                InstallMcp = false,
                OptionalGroups = AgentToolkitOptionalGroups.Parse(AgentToolkitOptionalGroups.FilmCraft),
            },
            BundledAgentToolkitAssets.Load());

        Assert.Multiple(() =>
        {
            Assert.That(result.AssetFileRecords, Is.Empty);
            Assert.That(Directory.Exists(Path.Combine(_tempRoot, "skills")), Is.False);
        });
    }

    [Test]
    public async Task InstallAsync_WritesDefaultDirectoriesAndMergesMcpConfig()
    {
        string configPath = Path.Combine(_tempRoot, ".mcp.json");
        await File.WriteAllTextAsync(
            configPath,
            """
            {
              "mcpServers": {
                "existing": { "type": "stdio", "command": "other" }
              },
              "otherSetting": true
            }
            """);

        AgentToolkitInstallResult result = await AgentToolkitInstaller.InstallAsync(
            new AgentToolkitInstallOptions
            {
                AgentRoot = _tempRoot,
                McpCommand = "dotnet",
                McpArguments = ["run", "--project", "server.csproj"],
            },
            [
                new AgentToolkitAsset(AgentToolkitAssetKind.Skill, "demo/SKILL.md", "skill"),
                new AgentToolkitAsset(AgentToolkitAssetKind.Subagent, "demo.md", "agent"),
            ]);

        Assert.That(File.ReadAllText(Path.Combine(_tempRoot, "skills", "demo", "SKILL.md")), Is.EqualTo("skill"));
        Assert.That(File.ReadAllText(Path.Combine(_tempRoot, "agents", "demo.md")), Is.EqualTo("agent"));
        Assert.That(result.InstalledFiles, Does.Contain(configPath));
        Assert.That(result.McpConfigPath, Is.EqualTo(configPath));

        JsonObject root = ReadJson(configPath);
        JsonObject servers = root["mcpServers"]!.AsObject();
        Assert.That(servers["existing"], Is.Not.Null);

        JsonObject beutlServer = servers["beutl-agent"]!.AsObject();
        Assert.That(beutlServer["type"], Is.Null);
        Assert.That(beutlServer["command"]!.GetValue<string>(), Is.EqualTo("dotnet"));
        Assert.That(beutlServer["args"]!.AsArray().Select(x => x!.GetValue<string>()).ToArray(),
            Is.EqualTo(new[] { "run", "--project", "server.csproj" }));
        Assert.That(beutlServer["env"], Is.Null);
        Assert.That(root["otherSetting"]!.GetValue<bool>(), Is.True);
    }

    [Test]
    public async Task InstallAsync_RemovesTheLiveEntryOfEarlierVersions()
    {
        string configPath = Path.Combine(_tempRoot, ".mcp.json");
        await File.WriteAllTextAsync(
            configPath,
            """
            {
              "mcpServers": {
                "existing": { "type": "stdio", "command": "other" },
                "beutl-agent": { "command": "old", "args": [], "env": { "BEUTL_WORKSPACE": "/old" } },
                "beutl-live": { "type": "http", "url": "http://127.0.0.1:59737/mcp", "headers": { "Authorization": "Bearer old-token" } }
              }
            }
            """);

        await AgentToolkitInstaller.InstallAsync(
            new AgentToolkitInstallOptions
            {
                AgentRoot = _tempRoot,
                InstallSkills = false,
                InstallSubagents = false,
                McpCommand = "beutl-mcp",
            },
            []);

        string json = await File.ReadAllTextAsync(configPath);
        JsonObject servers = ReadJson(configPath)["mcpServers"]!.AsObject();
        Assert.Multiple(() =>
        {
            Assert.That(servers.Select(pair => pair.Key), Is.EquivalentTo(new[] { "existing", "beutl-agent" }));
            Assert.That(servers["beutl-agent"]!["command"]!.GetValue<string>(), Is.EqualTo("beutl-mcp"));
            Assert.That(json, Does.Not.Contain("old-token"));
            Assert.That(json, Does.Not.Contain("BEUTL_WORKSPACE"));
        });
    }

    [Test]
    public async Task InstallAsync_WritesCatalogDirectoriesAndOneProfileBoundServer()
    {
        AgentDefinition claudeCode = AgentCatalog.Agents.Single(a => a.Id == "claude-code");

        await AgentToolkitInstaller.InstallAsync(
            new AgentToolkitInstallOptions
            {
                AgentRoot = _tempRoot,
                SkillsDirectory = claudeCode.SkillsDirectory(AgentInstallScope.Project),
                SubagentsDirectory = claudeCode.SubagentsDirectory(AgentInstallScope.Project)!,
                McpCommand = "/opt/beutl/Beutl.AgentToolkit.Mcp",
                McpEnvironment = new Dictionary<string, string> { ["AIMG_HOME"] = "/home/user/.aimg" },
            },
            [
                new AgentToolkitAsset(AgentToolkitAssetKind.Skill, "demo/SKILL.md", "skill"),
                new AgentToolkitAsset(AgentToolkitAssetKind.Subagent, "demo.md", "agent"),
            ]);

        Assert.That(File.Exists(Path.Combine(_tempRoot, ".claude", "skills", "demo", "SKILL.md")), Is.True);
        Assert.That(File.Exists(Path.Combine(_tempRoot, ".claude", "agents", "demo.md")), Is.True);

        string configPath = Path.Combine(_tempRoot, ".mcp.json");
        JsonObject servers = ReadJson(configPath)["mcpServers"]!.AsObject();
        JsonObject server = servers["beutl-agent"]!.AsObject();
        Assert.Multiple(() =>
        {
            // One stdio entry serves live and headless editing. It finds and authenticates to the
            // running editors through the profile, so the config holds no URL and no bearer token.
            Assert.That(servers.Select(pair => pair.Key), Is.EqualTo(new[] { "beutl-agent" }));
            Assert.That(server["type"], Is.Null);
            Assert.That(server["command"]!.GetValue<string>(), Is.EqualTo("/opt/beutl/Beutl.AgentToolkit.Mcp"));
            Assert.That(server["args"]!.AsArray(), Is.Empty);
            Assert.That(server["env"]!.AsObject().Select(pair => pair.Key), Is.EqualTo(new[] { "AIMG_HOME" }));
            Assert.That(server["env"]!.AsObject()["AIMG_HOME"]!.GetValue<string>(), Is.EqualTo("/home/user/.aimg"));
            Assert.That(server["url"], Is.Null);
            Assert.That(server["headers"], Is.Null);
            Assert.That(File.ReadAllText(configPath), Does.Not.Contain("Bearer").And.Not.Contain("127.0.0.1"));
        });
    }

    [Test]
    public async Task InstallAsync_WritesAgentSpecificEntryShapes()
    {
        await AgentToolkitInstaller.InstallAsync(
            new AgentToolkitInstallOptions
            {
                AgentRoot = _tempRoot,
                InstallSkills = false,
                InstallSubagents = false,
                McpConfigFileName = Path.Combine(".gemini", "settings.json"),
                McpCommand = "beutl-mcp",
                McpTypeValue = "stdio",
            },
            []);

        JsonObject servers = ReadJson(Path.Combine(_tempRoot, ".gemini", "settings.json"))["mcpServers"]!.AsObject();
        JsonObject server = servers["beutl-agent"]!.AsObject();
        Assert.Multiple(() =>
