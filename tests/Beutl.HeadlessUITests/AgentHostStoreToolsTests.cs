using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Avalonia.Headless.NUnit;
using Beutl.AgentHost;
using Beutl.AgentToolkit.Common;
using Beutl.Api;
using Beutl.Api.Clients;
using Beutl.Api.Objects;
using Beutl.Api.Services;
using Beutl.Language;
using Beutl.Services;
using Beutl.Testing.Headless;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using static Beutl.HeadlessUITests.AgentHostTestHelpers;

namespace Beutl.HeadlessUITests;

// An agent manages the signed-in user's Store projects as the developer dashboard does, through the owner API of
// b-editor/beutl-web#394, and nothing asks the user first (b-editor/beutl#5496).
[TestFixture, NonParallelizable]
public sealed class AgentHostStoreToolsTests
{
    private const string PackageId = "Agent.Store.Probe";
    private const string Root = $"/api/v3/developer/packages/{PackageId}";
    private static readonly TimeSpan s_timeout = TimeSpan.FromSeconds(10);
    private static readonly byte[] s_png = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0x00, 0x00, 0x00, 0x0D];
    private static readonly byte[] s_jpeg = [0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x10, 0x4A, 0x46];
    private static readonly byte[] s_gif = [.. Encoding.ASCII.GetBytes("GIF89a"), 0x01, 0x00, 0x01, 0x00];
    private static readonly byte[] s_webp = [.. Encoding.ASCII.GetBytes("RIFF"), 0x24, 0x00, 0x00, 0x00, .. Encoding.ASCII.GetBytes("WEBPVP8 ")];
    private string _directory = null!;

    [SetUp]
    public void SetUp() => _directory = CreateDirectory("beutl-mcp-store-");

    [TearDown]
    public void TearDown()
    {
        try
        {
            Directory.Delete(_directory, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    [AvaloniaTest]
    public async Task The_tools_say_which_of_them_only_read_and_which_delete()
    {
        await TestReset.ResetShellAsync();
        var store = new FakeDeveloperStore();
        await using BeutlApiApplication app = store.CreateApplication(null, out EditorService editor);
        await using var host = CreateHost(editor, _directory, "store-tools-list-token");
        await host.StartAsync();
        await using McpClient client = await ConnectAsync(host);

        Dictionary<string, ToolAnnotations?> tools = (await client.ListToolsAsync())
            .ToDictionary(tool => tool.Name, tool => tool.ProtocolTool.Annotations);

        Assert.Multiple(() =>
        {
            foreach (string name in new[] { "list_store_projects", "read_store_project" })
            {
                Assert.That(tools[name]?.ReadOnlyHint, Is.True, name);
                Assert.That(tools[name]?.OpenWorldHint, Is.True, name);
            }

            foreach (string name in new[] { "publish_extension", "update_store_project", "update_store_release" })
            {
                Assert.That(tools[name]?.ReadOnlyHint, Is.Not.True, name);
                Assert.That(tools[name]?.DestructiveHint, Is.False, name);
                Assert.That(tools[name]?.OpenWorldHint, Is.True, name);
            }

            foreach (string name in new[] { "delete_store_release", "delete_store_project" })
            {
                Assert.That(tools[name]?.DestructiveHint, Is.True, name);
                Assert.That(tools[name]?.OpenWorldHint, Is.True, name);
            }
        });
    }

    // Called over MCP, so that public and the translations bind as an agent sends them.
    [AvaloniaTest]
    public async Task The_listing_goes_first_and_the_project_goes_public_last()
    {
        await TestReset.ResetShellAsync();
        var store = new FakeDeveloperStore();
        store.Add(PackageId, project => project.Screenshots.AddRange(["a", "b", "c"]));
        // A PNG under a .jpg name goes as what its bytes are.
        string icon = WriteFile("icon.jpg", s_png);
        string screenshot = WriteFile("new.png", s_png);
        using var notifications = new NotificationCapture(TestShell.Notifications);
        await using BeutlApiApplication app = store.CreateApplication(null, out EditorService editor);
        await using var host = CreateHost(editor, _directory, "store-tools-update-token");
        await host.StartAsync();
        await using McpClient client = await ConnectAsync(host);

        JsonObject project = Success(await client.CallToolAsync("update_store_project", new Dictionary<string, object?>
        {
            ["packageId"] = PackageId,
            ["displayName"] = "Probe effects",
            ["tags"] = new[] { "glow" },
            ["translations"] = new[] { new Dictionary<string, object?> { ["lang"] = "ja", ["displayName"] = "プローブ効果" } },
            ["icon"] = icon,
            ["screenshots"] = new[] { "c", screenshot, "a" },
            ["public"] = true,
        }).AsTask().WaitAsync(s_timeout));

        FakeDeveloperStore.Request[] changes = [.. store.Changes];
        string added = store.Find(PackageId)!.Screenshots[1];
        Assert.Multiple(() =>
        {
            Assert.That(changes.Select(change => change.ToString()), Is.EqualTo(new[]
            {
                $"PATCH {Root}", $"PUT {Root}/icon", $"POST {Root}/screenshots", $"DELETE {Root}/screenshots/b",
                $"PUT {Root}/screenshots/order", $"PATCH {Root}",
            }));
            // A field that was not given is left out of the JSON, not sent as null, and visibility waits for the end.
            Assert.That(changes[0].Json.Select(pair => pair.Key), Is.EquivalentTo(new[] { "displayName", "tags", "translations" }));
            Assert.That(changes[0].Json["translations"]!.AsArray().Single()!.AsObject().Select(pair => pair.Key),
                Is.EquivalentTo(new[] { "lang", "displayName" }));
            Assert.That(changes[1].ContentType, Is.EqualTo("image/png"));
            Assert.That(changes[1].Body, Is.EqualTo(s_png));
            Assert.That(added, Is.Not.AnyOf("a", "b", "c"));
            Assert.That(changes[4].Json["ids"]!.AsArray().Select(id => id!.GetValue<string>()), Is.EqualTo(new[] { "c", added, "a" }));
            Assert.That(changes[5].Json.ToJsonString(), Is.EqualTo("""{"published":true}"""));

            Assert.That(project["public"]!.GetValue<bool>(), Is.True);
            Assert.That(project["displayName"]!.GetValue<string>(), Is.EqualTo("Probe effects"));
            Assert.That(project["screenshots"]!.AsArray().Select(item => item!["id"]!.GetValue<string>()),
                Is.EqualTo(new[] { "c", added, "a" }));
            Assert.That(project["translations"]!.AsArray().Single()!["displayName"]!.GetValue<string>(), Is.EqualTo("プローブ効果"));
            Assert.That(project["missing"]!.AsArray().Select(item => item!.GetValue<string>()),
                Is.EquivalentTo(new[] { "shortDescription", "description" }));

            Notification notice = notifications.Single();
            Assert.That(notice.Message, Is.EqualTo(string.Join(Environment.NewLine,
                string.Format(ExtensionsStrings.StoreProject_ListingUpdated, PackageId),
                string.Format(ExtensionsStrings.StoreProject_MadePublic, PackageId))));
            Assert.That(notice.Actions?.Select(action => action.Text), Is.EqualTo(new[] { ExtensionsStrings.StoreProject_OpenDashboard }));
        });
    }

    [AvaloniaTest]
    public async Task Screenshots_are_uploaded_and_removed_without_a_reorder_when_the_order_holds()
    {
        await TestReset.ResetShellAsync();
        var store = new FakeDeveloperStore();
        store.Add(PackageId, project => project.Screenshots.AddRange(["a", "b"]));
        string screenshot = WriteFile("new.webp", s_webp);
        await using BeutlApiApplication app = store.CreateApplication(null, out EditorService editor);
        var tools = new AgentHostStoreTools(editor);

        var result = await tools.UpdateStoreProject(PackageId, screenshots: ["a", screenshot]).WaitAsync(s_timeout);

        Assert.Multiple(() =>
        {
            Assert.That(result.Error, Is.Null, result.Error?.Message);
            Assert.That(store.Changes.Select(change => change.ToString()),
                Is.EqualTo(new[] { $"POST {Root}/screenshots", $"DELETE {Root}/screenshots/b" }));
            Assert.That(store.Changes[0].ContentType, Is.EqualTo("image/webp"));
            Assert.That(result.Value?.Screenshots.Select(item => item.Id), Is.EqualTo(store.Find(PackageId)!.Screenshots));
            Assert.That(result.Value?.Public, Is.False);
        });
    }

    [AvaloniaTest]
    [TestCase("unknown-id", "screenshot_not_found", "screenshots")]
    [TestCase("listed-twice", "invalid_value", "screenshots")]
    [TestCase("not-an-image", "invalid_image", "screenshots")]
    [TestCase("too-large", "image_too_large", "icon")]
    [TestCase("missing-file", "invalid_image", "icon")]
    [TestCase("relative-path", "invalid_value", "icon")]
    [TestCase("unknown-type", "invalid_value", "packageType")]
    [TestCase("duplicate-language", "invalid_value", "translations")]
    [TestCase("missing-language", "invalid_value", "translations")]
    [TestCase("nothing", "invalid_value", null)]
    public async Task What_would_be_refused_changes_nothing(string problem, string code, string? target)
    {
        await TestReset.ResetShellAsync();
        var store = new FakeDeveloperStore();
        store.Add(PackageId, project => project.Screenshots.AddRange(["a", "b"]));
        await using BeutlApiApplication app = store.CreateApplication(null, out EditorService editor);
        var tools = new AgentHostStoreTools(editor);
        string? icon = problem switch
        {
            // One byte over the Store's limit would do; a whole MiB more keeps the file obviously too large.
            "too-large" => WriteFile("large.png", [.. s_png, .. new byte[11 * 1024 * 1024 - s_png.Length]]),
            "missing-file" => Path.Combine(_directory, "missing.png"),
            "relative-path" => "icon.png",
            _ => null,
        };
        string[]? screenshots = problem switch
        {
            "unknown-id" => ["a", "zzz"],
            "listed-twice" => ["a", "a"],
            "not-an-image" => ["a", WriteFile("notes.png", Encoding.UTF8.GetBytes("not an image"))],
            _ => null,
        };

        var result = problem == "nothing"
            ? await tools.UpdateStoreProject(PackageId).WaitAsync(s_timeout)
            : await tools.UpdateStoreProject(PackageId, displayName: "Changed", @public: true, icon: icon, screenshots: screenshots,
                packageType: problem == "unknown-type" ? "plugin" : null,
                translations: problem switch
                {
                    "duplicate-language" => [new AgentHostStoreTools.ProjectTranslation("ja", "A"),
                        new AgentHostStoreTools.ProjectTranslation("ja", "B")],
                    "missing-language" => [new AgentHostStoreTools.ProjectTranslation("", "A")],
                    _ => null,
                })
                .WaitAsync(s_timeout);

        Assert.Multiple(() =>
        {
            Assert.That(result.Error?.Code, Is.EqualTo(code), result.Error?.Message);
            Assert.That(result.Error?.Target, Is.EqualTo(target));
            Assert.That(store.Changes, Is.Empty);
            // An id is checked against the project's screenshots; a file is checked before anything is asked.
            Assert.That(store.Requests.Select(request => request.ToString()),
                Is.EqualTo(problem is "unknown-id" or "listed-twice" ? new[] { $"GET {Root}" } : Array.Empty<string>()));
            Assert.That(store.Find(PackageId)!.DisplayName, Is.Empty);
        });
    }

    // The API owns the language list, so a language added there needs no change to these tools.
    [AvaloniaTest]
    [TestCase("fr")]
    [TestCase("zh-CN")]
    [TestCase("pt-BR")]
    public async Task A_translation_in_any_store_language_reaches_the_store(string lang)
    {
        await TestReset.ResetShellAsync();
        var store = new FakeDeveloperStore();
        store.Add(PackageId);
        await using BeutlApiApplication app = store.CreateApplication(null, out EditorService editor);
        var tools = new AgentHostStoreTools(editor);

        var result = await tools.UpdateStoreProject(PackageId,
            translations: [new AgentHostStoreTools.ProjectTranslation(lang, "Sonde")]).WaitAsync(s_timeout);

        Assert.Multiple(() =>
        {
            Assert.That(result.Error, Is.Null, result.Error?.Message);
            Assert.That(store.Changes.Select(change => change.ToString()), Is.EqualTo(new[] { $"PATCH {Root}" }));
            Assert.That(store.Changes[0].Json["translations"]!.AsArray().Single()!["lang"]!.GetValue<string>(), Is.EqualTo(lang));
            Assert.That(result.Value?.Translations, Is.EqualTo(new[] { new AgentHostStoreTools.ProjectTranslation(lang, "Sonde") }));
        });
    }

    [AvaloniaTest]
    [TestCase("icon.jpg", "png", "image/png")]
    [TestCase("icon.png", "jpeg", "image/jpeg")]
    [TestCase("icon.png", "gif", "image/gif")]
    [TestCase("icon.png", "webp", "image/webp")]
    public async Task An_icon_goes_as_what_its_bytes_are(string name, string kind, string contentType)
    {
        await TestReset.ResetShellAsync();
        var store = new FakeDeveloperStore();
        store.Add(PackageId);
        byte[] bytes = kind switch
        {
            "png" => s_png,
            "jpeg" => s_jpeg,
            "gif" => s_gif,
            _ => s_webp,
        };
        await using BeutlApiApplication app = store.CreateApplication(null, out EditorService editor);
        var tools = new AgentHostStoreTools(editor);

        var result = await tools.UpdateStoreProject(PackageId, icon: WriteFile(name, bytes)).WaitAsync(s_timeout);

        Assert.Multiple(() =>
        {
            Assert.That(result.Error, Is.Null, result.Error?.Message);
            Assert.That(store.Changes.Select(change => change.ToString()), Is.EqualTo(new[] { $"PUT {Root}/icon" }));
            Assert.That(store.Changes[0].ContentType, Is.EqualTo(contentType));
            Assert.That(store.Changes[0].Body, Is.EqualTo(bytes));
            Assert.That(result.Value?.IconUrl, Is.EqualTo(store.Find(PackageId)!.IconUrl));
            Assert.That(result.Value?.Missing, Does.Not.Contain("icon"));
        });
    }

    [AvaloniaTest]
    [TestCase(HttpStatusCode.BadRequest, "invalidRequestBody", "shortDescription", "invalid_value", "shortDescription")]
    [TestCase(HttpStatusCode.BadRequest, "invalidRequestBody", "published", "invalid_value", "public")]
    [TestCase(HttpStatusCode.BadRequest, "invalidRequestBody", "translations", "invalid_value", "translations")]
    [TestCase(HttpStatusCode.NotFound, "packageNotFound", null, "store_project_not_found", "packageId")]
    [TestCase(HttpStatusCode.Forbidden, "doNotHavePermissions", null, "store_project_not_owned", "packageId")]
    [TestCase(HttpStatusCode.Unauthorized, "authenticationIsRequired", null, "sign_in_required", null)]
    [TestCase(HttpStatusCode.InternalServerError, "unknown", null, "store_request_failed", null)]
    // A route this Store lacks answers 404 without an error body: that is not a missing project.
    [TestCase(HttpStatusCode.NotFound, null, null, "store_request_failed", null)]
    public async Task What_the_store_refuses_is_reported_by_kind(HttpStatusCode status, string? error, string? field,
        string code, string? target)
    {
        await TestReset.ResetShellAsync();
        var store = new FakeDeveloperStore
        {
            Intercept = request => request.Method == HttpMethod.Patch
                ? error is null ? new HttpResponseMessage(status) : FakeDeveloperStore.Error(status, error, field, "Refused here.")
                : null,
        };
        store.Add(PackageId);
        await using BeutlApiApplication app = store.CreateApplication(null, out EditorService editor);
        var tools = new AgentHostStoreTools(editor);

        var result = await tools.UpdateStoreProject(PackageId, shortDescription: "Glows.", @public: true).WaitAsync(s_timeout);

        Assert.Multiple(() =>
        {
            Assert.That(result.Error?.Code, Is.EqualTo(code), result.Error?.Message);
            Assert.That(result.Error?.Target, Is.EqualTo(target));
            if (error is not null and not "unknown")
                Assert.That(result.Error?.Message, Is.EqualTo("Refused here."));
            if (code == "store_request_failed")
            {
                string expected = error == "unknown"
                    ? $"The Beutl Store answered with an error ({(int)status}): Refused here."
                    : $"The Beutl Store answered with an error ({(int)status}).";
                Assert.That(result.Error?.Message, Is.EqualTo(expected));
                Assert.That(result.Error?.Hint, Is.EqualTo("Try again later."));
            }
            // Nothing was saved, so nothing tells the agent to look again.
            Assert.That(result.Error?.Hint ?? "", Does.Not.Contain("read_store_project shows"));
            Assert.That(store.Changes, Has.Count.EqualTo(1));
        });
    }

    [AvaloniaTest]
    [TestCase("list")]
    [TestCase("read")]
    [TestCase("update")]
    [TestCase("update-release")]
    [TestCase("delete-release")]
    [TestCase("delete")]
    public async Task Nothing_reaches_the_store_while_nobody_is_signed_in(string tool)
    {
        await TestReset.ResetShellAsync();
        var store = new FakeDeveloperStore();
        store.Add(PackageId);
        await using BeutlApiApplication app = store.CreateApplication(null, out EditorService editor);
        AccountTestSupport.SetAuthenticatedUser(app, null);
        var tools = new AgentHostStoreTools(editor);

        ToolError? error = tool switch
        {
            "list" => (await tools.ListStoreProjects()).Error,
            "read" => (await tools.ReadStoreProject(PackageId)).Error,
            "update" => (await tools.UpdateStoreProject(PackageId, displayName: "Changed")).Error,
            "update-release" => (await tools.UpdateStoreRelease(PackageId, "1.0.0", title: "Changed")).Error,
            "delete-release" => (await tools.DeleteStoreRelease(PackageId, "1.0.0")).Error,
            _ => (await tools.DeleteStoreProject(PackageId)).Error,
        };

        Assert.Multiple(() =>
        {
            Assert.That(error?.Code, Is.EqualTo("sign_in_required"), error?.Message);
            Assert.That(error?.Hint, Does.Contain("sign in"));
            Assert.That(store.Requests, Is.Empty);
        });
    }

    [AvaloniaTest]
    public async Task A_failure_after_a_change_says_so_and_the_project_stays_hidden()
    {
        await TestReset.ResetShellAsync();
        var store = new FakeDeveloperStore
        {
            Intercept = request => request.Path.EndsWith("/icon", StringComparison.Ordinal)
                ? FakeDeveloperStore.Error(HttpStatusCode.RequestEntityTooLarge, "storageQuotaExceeded")
                : null,
        };
        store.Add(PackageId);
        using var notifications = new NotificationCapture(TestShell.Notifications);
        await using BeutlApiApplication app = store.CreateApplication(null, out EditorService editor);
        var tools = new AgentHostStoreTools(editor);

        var result = await tools.UpdateStoreProject(PackageId, displayName: "Probe effects", icon: WriteFile("icon.png", s_png),
            @public: true).WaitAsync(s_timeout);

        Assert.Multiple(() =>
        {
            Assert.That(result.Error?.Code, Is.EqualTo("storage_quota_exceeded"), result.Error?.Message);
            Assert.That(result.Error?.Target, Is.EqualTo("icon"));
            Assert.That(result.Error?.Hint, Does.Contain("read_store_project"));
            Assert.That(store.Changes.Select(change => change.ToString()), Is.EqualTo(new[] { $"PATCH {Root}", $"PUT {Root}/icon" }));
            Assert.That(store.Find(PackageId)!.Published, Is.False);
            // The user still sees what the Store accepted.
            Assert.That(notifications.Single().Message, Is.EqualTo(string.Format(ExtensionsStrings.StoreProject_ListingUpdated, PackageId)));
        });
