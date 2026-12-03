using System.Threading.Channels;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Notifications.Core;
using Notifications.Host.Attachments;
using Notifications.Host.Features.Inbound;
using Notifications.Host.Features.Sending;
using Notifications.Host.Features.Users;
using Notifications.Host.Persistence;

namespace Notifications.Host.Workers;

public sealed class WorkerSignal
{
    private readonly Channel<bool> channel = Channel.CreateBounded<bool>(1);
    public void Wake() => channel.Writer.TryWrite(true);

    internal async Task WaitAsync(CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(2));
        try { await channel.Reader.ReadAsync(timeout.Token); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
    }
}

public static class QueueWakeHandler
{
    public static void Handle(NotificationsQueued _, WorkerSignal signal) => signal.Wake();
}

internal sealed class NotificationWorker(IServiceScopeFactory scopes, WorkerSignal signal, TimeProvider clock,
    ILogger<NotificationWorker> logger) : BackgroundService
{
    private DateTimeOffset nextCleanup;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Leave startup (including Wolverine schema initialization) free to finish.
        await Task.Yield();
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await using var listing = scopes.CreateAsyncScope();
                var db = listing.ServiceProvider.GetRequiredService<NotificationsDb>();
                var now = clock.GetUtcNow();
                if (now >= nextCleanup)
                {
                    await CleanupAsync(listing.ServiceProvider, db, now, stoppingToken);
                    nextCleanup = now.AddHours(1);
                }
                var work = await db.Jobs.AsNoTracking().Where(job => job.State == "queued" && job.DueAt <= now)
                    .OrderBy(job => job.DueAt).ThenBy(job => job.Id).Select(job => job.Id).Take(30).ToArrayAsync(stoppingToken);
                foreach (var id in work)
                {
                    await using var execution = scopes.CreateAsyncScope();
                    await execution.ServiceProvider.GetRequiredService<JobExecutor>().RunAsync(id, stoppingToken);
                }
                if (work.Length < 30) await signal.WaitAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception exception)
            {
                // Provider exception text can include URLs containing credentials.
                NotifyLog.WorkerFailed(logger, exception.GetType().Name);
                await Task.Delay(TimeSpan.FromSeconds(3), clock, stoppingToken);
            }
        }
    }

    private static async Task CleanupAsync(IServiceProvider services, NotificationsDb db, DateTimeOffset now, CancellationToken ct)
    {
        await using var lease = await services.GetRequiredService<DatabaseLocks>().AcquireAsync("retention", ct);
        var recent = now.AddDays(-30);
        var oldest = now.AddDays(-180);
        var minute = now.ToUnixTimeSeconds() / 60 - 60;
        await db.Database.ExecuteSqlInterpolatedAsync($"delete from notify.command_rate where minute < {minute}", ct);
        await db.Acceptances.Where(row => row.ExpiresAt <= now).ExecuteDeleteAsync(ct);
        await db.Bindings.Where(row => row.Status == "pending" && row.ExpiresAt <= now).ExecuteUpdateAsync(setters => setters
            .SetProperty(row => row.Status, "disabled").SetProperty(row => row.CodeHash, (string?)null), ct);
        await db.Bindings.Where(row => row.Status == "disabled" && row.CreatedAt < recent).ExecuteDeleteAsync(ct);
        await db.Conversations.Where(row => row.ExpiresAt <= now).ExecuteDeleteAsync(ct);
        await db.InboundReceipts.Where(row => row.CreatedAt < recent).ExecuteDeleteAsync(ct);
        await db.CallbackReceipts.Where(row => row.CreatedAt < oldest).ExecuteDeleteAsync(ct);
        await db.Jobs.Where(job => job.CreatedAt < recent && job.State != "queued").ExecuteDeleteAsync(ct);
        await db.Jobs.Where(job => job.CreatedAt < oldest).ExecuteDeleteAsync(ct);
        await db.Deliveries.Where(row => row.StatusAt < oldest || row.Status == "dead" && row.StatusAt < recent).ExecuteDeleteAsync(ct);
        await db.Notices.Where(row => row.CreatedAt < recent && row.Request != null).ExecuteUpdateAsync(setters => setters
            .SetProperty(row => row.Request, (string?)null).SetProperty(row => row.Content, (string?)null), ct);
        await db.Notices.Where(row => row.CreatedAt < oldest).ExecuteDeleteAsync(ct);
        var files = await db.Files.Where(file => file.ExpiresAt <= now).OrderBy(file => file.ExpiresAt).Take(100).ToListAsync(ct);
        var storage = services.GetRequiredService<IObjectStorage>();
        foreach (var file in files) await storage.DeleteAsync(file.Id);
        db.Files.RemoveRange(files);
        await db.SaveChangesAsync(ct);
    }
}

internal sealed class JobExecutor(NotificationsDb db, DatabaseLocks locks, DeliveryJobs deliveries, InboundService inbound,
    CallbackJobs callbacks, IDataProtectionProvider protection, TimeProvider clock, ILogger<JobExecutor> logger)
{
    public async Task RunAsync(string id, CancellationToken ct)
    {
        await using var jobLease = await locks.AcquireAsync("worker-dispatch", ct);
        var job = await db.Jobs.FindAsync([id], ct);
        if (job is null || job.State != "queued" || job.DueAt > clock.GetUtcNow()) return;
        await using var noticeLease = job.Subject is not null && job.Kind is ("route" or "deliver" or "patch" or "callback")
            ? await locks.AcquireAsync($"notice:{job.Subject}", ct) : null;
        var plain = "";
        var previousAttempts = job.Attempts;
        job.State = "done";
        try
        {
            plain = protection.CreateProtector("notifications.job", job.Kind).Unprotect(job.Payload);
            switch (job.Kind)
            {
                case "route": await deliveries.RouteAsync(Wire.Read<string>(plain), ct); break;
                case "deliver": await deliveries.SendAsync(job, Wire.Read<string>(plain), ct); break;
                case "direct":
                case "verify_link": await deliveries.DirectAsync(job, Wire.Read<DirectSend>(plain), ct); break;
                case "patch": await deliveries.PatchAsync(job.Subject!, Wire.Read<PatchMessage>(plain), ct); break;
                case "inbound": await inbound.ProcessAsync(Wire.Read<InboundWork>(plain), ct); break;
                case "callback": await callbacks.PostAsync(job, Wire.Read<CallbackWork>(plain), ct); break;
                case "status": await callbacks.StatusAsync(job, Wire.Read<StatusWork>(plain), ct); break;
                case "summary": await deliveries.SummaryAsync(job, Wire.Read<string>(plain), ct); break;
                default: throw new InvalidOperationException("Unrecognized queue job.");
            }
        }
        catch (Exception exception) when (exception is System.Security.Cryptography.CryptographicException or System.Text.Json.JsonException)
        {
            job.State = "dead";
            job.Error = "invalid_job_payload";
            NotifyLog.RetriesExhausted(logger, job.Id, job.Kind);
        }
        catch (ApiProblem problem) when (problem.Status < 500)
        {
            job.State = "dead";
            job.Error = problem.Code;
        }
        catch (Exception exception) when (!ct.IsCancellationRequested &&
            exception is HttpRequestException or IOException or OperationCanceledException or ApiProblem)
        {
            job.Attempts = previousAttempts + 1;
            var callback = job.Kind is "callback" or "status";
            var now = clock.GetUtcNow();
            var next = DeliveryPolicy.RetryAt(now, job.CreatedAt, null, job.Attempts, null, callback);
            job.Error = callback ? "callback_unavailable" : "provider_unavailable";
            if (next is null)
            {
                job.State = "dead";
                if (callback) await callbacks.AlertAsync(job, plain, ct);
                NotifyLog.RetriesExhausted(logger, job.Id, job.Kind);
            }
            else
            {
                job.DueAt = next.Value;
                job.State = "queued";
            }
        }
        if (job.State != "queued") job.Payload = "";
        await db.SaveChangesAsync(ct);
    }
}
