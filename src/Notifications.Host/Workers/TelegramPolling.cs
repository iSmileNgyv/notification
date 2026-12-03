using System.Globalization;
using System.Text.Json;
using Notifications.Core;
using Notifications.Host.Features.Inbound;
using Notifications.Host.Transports;

namespace Notifications.Host.Workers;

internal sealed class TelegramPolling(IServiceScopeFactory scopes, ServiceConfiguration config, TelegramTransport telegram,
    TimeProvider clock, ILogger<TelegramPolling> logger) : BackgroundService
{
    protected override Task ExecuteAsync(CancellationToken stoppingToken) =>
        Task.WhenAll(config.Accounts.Where(account => account.Channel == "telegram" && account.Polling)
            .Select(account => PollAsync(account, stoppingToken)));

    private async Task PollAsync(ChannelAccount account, CancellationToken ct)
    {
        long? offset = null;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var updates = await telegram.PollAsync(account, offset, ct);
                if (updates.ValueKind != JsonValueKind.Array) throw new HttpRequestException("Invalid Telegram response.");
                foreach (var raw in updates.EnumerateArray())
                {
                    if (TelegramTransport.ParseUpdate(raw) is { } update)
                    {
                        await using var scope = scopes.CreateAsyncScope();
                        await scope.ServiceProvider.GetRequiredService<InboundService>().EnqueueAsync(account, update, ct);
                    }
                    if (long.TryParse(raw.Str("update_id"), NumberStyles.None, CultureInfo.InvariantCulture, out var id))
                        offset = id + 1;
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
            catch (Exception exception)
            {
                NotifyLog.PollFailed(logger, account.Id, exception.GetType().Name);
                await Task.Delay(TimeSpan.FromSeconds(5), clock, ct);
            }
        }
    }
}
