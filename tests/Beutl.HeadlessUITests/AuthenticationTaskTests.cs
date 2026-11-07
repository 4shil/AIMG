using System.Text.Json;
using System.Text.Json.Nodes;
using Beutl.Api;
using Beutl.Api.Services;
using Beutl.Services;
using Beutl.Services.StartupTasks;

namespace Beutl.HeadlessUITests;

[TestFixture]
[NonParallelizable]
public sealed class AuthenticationTaskTests
{
    [Test]
    public async Task A_saved_sign_in_is_not_restored_and_no_sign_in_is_offered()
    {
        using var notifications = new NotificationCapture();
        await using var scope = new AccountTestSupport.ApiScope(signIn: false);
        string file = Path.Combine(Helper.AppRoot, BeutlApiApplication.UserFileName);
        string saved = new JsonObject
        {
            ["token"] = "access",
            ["refresh_token"] = "refresh",
            // Encrypted on another system.
            ["dpop_private_key"] = "elsewhere:AAAA",
            ["expiration"] = DateTime.UtcNow.AddMinutes(10),
            ["profile"] = JsonSerializer.SerializeToNode(AccountTestSupport.CreateUser(scope.Clients).Profile.Response.Value),
        }.ToJsonString();
        await File.WriteAllTextAsync(file, saved);
        try
        {
            await new AuthenticationTask(scope.Clients, notifications).Task;

            Assert.Multiple(() =>
            {
                Assert.That(notifications.All, Is.Empty);
                Assert.That(scope.Clients.AuthenticatedUser.Value, Is.Null);
                Assert.That(File.ReadAllText(file), Is.EqualTo(saved));
            });
        }
        finally
        {
            File.Delete(file);
        }
    }
}
