using Beutl.Logging;
using Microsoft.Extensions.Logging;

namespace Beutl.Services;

public interface INotificationService
{
    void Show(Notification notification);
}

public sealed class NotificationService(INotificationServiceHandler? handler = null) : INotificationService
{
    private static ILogger? s_logger;

    private static ILogger Logger => Log.GetLoggerOnceConfigured(ref s_logger, typeof(NotificationService));

    public void Show(Notification notification)
    {
        int failureReported = 0;

        void ReportShowFailure()
        {
            if (Interlocked.Exchange(ref failureReported, 1) != 0)
                return;

            try
            {
                notification.OnShowFailed?.Invoke();
            }
            catch (Exception e)
            {
                Logger.LogError(
                    e,
                    "Notification OnShowFailed callback failed (Type={Type}, Title={Title})",
                    notification.Type, notification.Title);
            }
        }

        if (handler is null)
        {
            ReportShowFailure();
            return;
        }

        try
        {
            handler.Show(notification with { OnShowFailed = ReportShowFailure });
        }
        catch (Exception e)
        {
