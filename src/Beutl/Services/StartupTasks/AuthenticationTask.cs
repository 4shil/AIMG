using Beutl.Api;
using Beutl.Editor.Components.Helpers;
using Beutl.Services;
using Microsoft.Extensions.Logging;
using Refit;

namespace Beutl.Services.StartupTasks;

public sealed class AuthenticationTask : StartupTask
{
    public AuthenticationTask(BeutlApiApplication beutlApiApplication, INotificationService notifications)
    {
        // AIMG does not restore a saved account or offer sign-in.
        _ = beutlApiApplication;
        _ = notifications;
        Task = Task.CompletedTask;
    }

    public override Task Task { get; }

    internal static async ValueTask HandleAuthErrorAsync(
        Exception ex,
        bool isDisposed,
        INotificationService notifications,
        ILogger logger,
        Activity? activity = null)
    {
        if (isDisposed
            && ex is OperationCanceledException
                or ObjectDisposedException
                or ApiRequestException { InnerException: OperationCanceledException })
        {
            // Shutdown cancellation is a normal exit, not a failed authentication:
            // the lifetime token is canceled when the application is disposed, so
            // skip telemetry and sign-in prompts.
            return;
        }

        if (ex is ApiRequestException or ApiException or HttpRequestException or OperationCanceledException)
        {
            // An API, OAuth refresh transport, or timeout error leaves the user signed out without
            // surfacing an error toast; a rejected sign-in has raised SignInRejected by now.
            logger.LogWarning(ex, "An error occurred during authentication");
            return;
        }

        activity?.SetStatus(ActivityStatusCode.Error);
        logger.LogError(ex, "An error occurred during authentication");
        await ex.Handle(notifications);
    }
}
