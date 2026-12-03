namespace Notifications.Host;

internal static partial class NotifyLog
{
    [LoggerMessage(Level = LogLevel.Error, Message = "Notifications worker iteration failed ({FailureType}).")]
    public static partial void WorkerFailed(ILogger logger, string failureType);

    [LoggerMessage(Level = LogLevel.Error, Message = "Notification job {JobId} ({Kind}) exhausted retries.")]
    public static partial void RetriesExhausted(ILogger logger, string jobId, string kind);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Telegram polling for account {Account} failed ({FailureType}).")]
    public static partial void PollFailed(ILogger logger, string account, string failureType);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Notification content was redacted for system {System}.")]
    public static partial void Redacted(ILogger logger, string system);
}
