using Microsoft.EntityFrameworkCore;
using Notifications.Core;
using Notifications.Host.Attachments;
using Notifications.Host.Features.Inbound;
using Notifications.Host.Features.Sending;
using Notifications.Host.Features.Users;
using Notifications.Host.Persistence;
using Notifications.Host.Transports;

namespace Notifications.Host.Workers;

internal sealed class DeliveryJobs(NotificationsDb db, QueueWriter queue, DatabaseLocks locks, AttachmentService attachments,
    ServiceConfiguration config, IPrefixedIdGenerator ids, TimeProvider clock, TransportRegistry transports,
    TelegramTransport telegram, NoticeDocuments documents, WorkerSignal signal)
{
    public async Task RouteAsync(string id, CancellationToken ct)
    {
        var notice = await db.Notices.FindAsync([id], ct);
        if (notice is null || notice.Cancelled || notice.Request is null ||
            await db.Deliveries.AnyAsync(item => item.NotificationId == id, ct)) return;
        var definition = await db.Events.FindAsync([notice.System, notice.Event], ct);
        if (definition is null) return;
        var request = documents.Read(notice);
        var preferences = await PreferencesAsync(notice.UserId, ct);
        var eventDefinition = Wire.Read<EventDefinition>(definition.Definition);
        var channels = DeliveryPolicy.Channels(request, eventDefinition, preferences, notice.System);
        var mode = DeliveryPolicy.ResolveMode(request, eventDefinition, preferences, notice.System);
        notice.DeliveryMode = mode;
        var bindings = await db.Bindings.AsNoTracking().Where(item => item.UserId == notice.UserId && item.Status == "active")
            .OrderBy(item => item.Id).ToListAsync(ct);
        var due = DueAt(notice, preferences, clock.GetUtcNow());
        var order = 0;
        foreach (var channel in channels)
        {
            var eligible = bindings.Where(item => item.Channel == channel && config.Account(item.AccountId)?.Serves(notice.System) == true)
                .OrderByDescending(item => config.Account(item.AccountId)!.OwnerSystem == notice.System);
            var candidates = mode == Wire.DeliveryModeAll ? eligible : eligible.Take(1);
            foreach (var binding in candidates)
            {
                var queuedNow = mode != Wire.DeliveryModeFallback || order == 0;
                var delivery = new Delivery { Id = ids.Create("dlv"), NotificationId = id, System = notice.System,
                    UserId = notice.UserId, Channel = channel, AccountId = binding.AccountId, BindingId = binding.Id,
                    Order = order++, DeliveryMode = mode, StatusAt = clock.GetUtcNow(), NextAttemptAt = queuedNow ? due : null };
                db.Deliveries.Add(delivery);
                if (queuedNow)
                    queue.Add("deliver", id, delivery.Id, due);
            }
        }
    }

    public async Task SendAsync(Job job, string id, CancellationToken ct)
    {
        var item = await db.Deliveries.FindAsync([id], ct);
        if (item is null || item.Status is not ("queued" or "sending")) return;
        var notice = await db.Notices.FindAsync([item.NotificationId], ct);
        if (notice is null) return;
        var now = clock.GetUtcNow();
        if (notice.Cancelled) { SetStatus(item, notice, "cancelled", null); return; }
        if (notice.ExpiresAt <= now || notice.Request is null || notice.Content is null)
        {
            SetStatus(item, notice, "expired", null);
            return;
        }
        if (item.StartedAt is { } started && now >= started.AddDays(1))
        {
            SetStatus(item, notice, "dead", item.LastErrorCode ?? "retry_deadline");
            await AdvanceFallbackAsync(item, notice, ct);
            return;
        }
        var request = documents.Read(notice);
        if (item.DeliveryMode == Wire.DeliveryModeFallback && item.Order > 0 && item.Attempts == 0)
        {
            var earlier = await db.Deliveries.Where(row => row.NotificationId == notice.Id && row.Order < item.Order)
                .Select(row => row.Status).ToArrayAsync(ct);
            if (earlier.Any(status => status is "sent" or "delivered" or "read"))
            {
                SetStatus(item, notice, "cancelled", "fallback_not_needed");
                return;
            }
            if (earlier.Any(status => status is "queued" or "sending"))
            {
                Defer(job, item, now.AddSeconds(5), notice);
                return;
            }
        }
        var preferences = await PreferencesAsync(item.UserId, ct);
        var due = DueAt(notice, preferences, now);
        if (due > now) { Defer(job, item, due, notice); return; }

        var binding = await db.Bindings.FindAsync([item.BindingId], ct);
        var account = config.Account(item.AccountId);
        if (account is null || !account.Serves(item.System) || binding?.Address is null || binding.Status != "active")
        {
            SetStatus(item, notice, "blocked", "channel_not_linked");
            await AdvanceFallbackAsync(item, notice, ct);
            return;
        }
        await using var lane = await locks.AcquireAsync($"channel:{item.Channel}:{item.UserId}", ct);
        var snapshot = await db.Deliveries.AsNoTracking().Where(row => row.UserId == item.UserId &&
            row.Channel == item.Channel && row.StatusAt > now.AddDays(-1) &&
            (row.Status == "sent" || row.Status == "delivered" || row.Status == "read"))
            .Join(db.Notices, delivery => delivery.NotificationId, row => row.Id,
                (delivery, original) => new { delivery.StatusAt, original.Priority }).ToListAsync(ct);
        if (notice.Priority == "urgent" && snapshot.Count(row => row.Priority == "urgent") >= 100)
        {
            Defer(job, item, snapshot.Where(row => row.Priority == "urgent").Min(row => row.StatusAt).AddDays(1), notice);
            return;
        }
        if (notice.Priority != "urgent" && snapshot.Count(row => row.Priority != "urgent" && row.StatusAt > now.AddHours(-1)) >= 30)
        {
            var summaryDue = now.AddHours(1);
            item.NextAttemptAt = summaryDue;
            item.LastErrorCode = "summary_pending";
            queue.Add("summary", null, item.Id, summaryDue);
            return;
        }
        if (item.Channel == "telegram" && snapshot.Any(row => row.StatusAt > now.AddSeconds(-1)))
        {
            Defer(job, item, now.AddSeconds(1), notice);
            return;
        }

        var transport = transports.Get(item.Channel);
        var renderer = transport.Capabilities;
        if (item.Status != "sending")
        {
            item.Status = "sending";
            item.Attempts++;
            item.StartedAt ??= now;
            item.StatusAt = now;
            await SaveCheckpointAsync(job, ct);
        }
        SendResult result;
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(40));
            var files = await ResolveFilesAsync(item.System, request.Attachments ?? [], renderer, timeout.Token);
            var buttons = BuildButtons(notice, item, binding, request.Actions ?? []);
            var message = DeliveryPolicy.Render(Wire.Read<Content>(notice.Content), renderer, buttons, files, notice.Priority);
            var providerKey = item.Generation == 0 ? item.Id : FormattableString.Invariant($"{item.Id}:{item.Generation}");
            result = transport is TelegramTransport telegramTransport
                ? await telegramTransport.SendTrackedAsync(account, binding.Address, message, item.ProviderId, async progress =>
                {
                    item.ProviderId = progress;
                    await SaveCheckpointAsync(job, ct);
                }, timeout.Token)
                : await transport.SendAsync(account, binding.Address, providerKey, message, timeout.Token);
        }
        catch (ApiProblem problem) { result = new(Code: problem.Code, Retryable: problem.Status >= 500); }
        catch (Exception error) when (!ct.IsCancellationRequested && error is HttpRequestException or IOException or OperationCanceledException)
        {
            result = new(Code: "transport_unavailable", Retryable: true);
        }
        if (result.ProviderId is not null) item.ProviderId = result.ProviderId;
        if (result.Successful)
        {
            SetStatus(item, notice, "sent", null);
            await AdvanceFallbackAsync(item, notice, ct);
            return;
        }
        if (result.Blocked)
        {
            if (binding.Status == "active" && !await db.Bindings.AsNoTracking().AnyAsync(row => row.Id == binding.Id && row.Status != "active", ct))
                binding.Status = "blocked_by_user";
            SetStatus(item, notice, "blocked", result.Code);
            await AdvanceFallbackAsync(item, notice, ct);
            return;
        }
        if (!result.Retryable)
        {
            SetStatus(item, notice, "failed", result.Code);
            await AdvanceFallbackAsync(item, notice, ct);
            return;
        }

        now = clock.GetUtcNow();
        var delay = result.RetryAfter is { } after && after < TimeSpan.FromSeconds(1) ? TimeSpan.FromSeconds(1) : result.RetryAfter;
        var retry = DeliveryPolicy.RetryAt(now, item.StartedAt ?? now, notice.ExpiresAt, item.Attempts, delay,
            jitter: 0.85 + Random.Shared.NextDouble() * 0.3);
        if (retry is null)
        {
            SetStatus(item, notice, notice.ExpiresAt <= now ? "expired" : "dead", result.Code);
            await AdvanceFallbackAsync(item, notice, ct);
            return;
        }
        item.LastErrorCode = result.Code;
        Defer(job, item, retry.Value, notice);
    }

    public async Task DirectAsync(Job job, DirectSend direct, CancellationToken ct)
    {
        var account = config.Account(direct.AccountId);
        if (account is null) return;
        if (direct.BindingId is not null)
        {
            var binding = await db.Bindings.FindAsync([direct.BindingId], ct);
            if (binding is null || binding.Address != direct.Address ||
                (job.Kind == "verify_link" ? binding.Status != "pending" || binding.ExpiresAt <= clock.GetUtcNow()
                    : binding.Status != "active"))
                return;
        }
        var result = await transports.Get(account.Channel).SendAsync(account, direct.Address, job.Id,
            new(direct.Title, direct.Text, null, null, [], []), ct);
        if (result.Retryable) throw new HttpRequestException("Direct message failed.");
        if (!result.Successful) { job.State = "dead"; job.Error = result.Code; }
    }

    public async Task SummaryAsync(Job job, string id, CancellationToken ct)
    {
        var item = await db.Deliveries.FindAsync([id], ct);
        if (item is null) return;
        await using var lane = await locks.AcquireAsync($"channel:{item.Channel}:{item.UserId}", ct);
        await db.Entry(item).ReloadAsync(ct);
        if (item.Status != "queued" || item.LastErrorCode != "summary_pending") return;
        var now = clock.GetUtcNow();
        var notice = await db.Notices.FindAsync([item.NotificationId], ct);
        if (notice is null) return;
        if (notice.Cancelled || notice.ExpiresAt <= now)
        {
            SetStatus(item, notice, notice.Cancelled ? "cancelled" : "expired", null);
            return;
        }
        var quiet = DueAt(notice, await PreferencesAsync(item.UserId, ct), now);
        if (quiet > now) { job.DueAt = quiet; job.State = "queued"; return; }
        var account = config.Account(item.AccountId);
        var binding = await db.Bindings.FindAsync([item.BindingId], ct);
        if (account is null || binding?.Address is null || binding.Status != "active")
        {
            SetStatus(item, notice, "blocked", "channel_not_linked");
            return;
        }
        var other = await db.Deliveries.Where(row => row.UserId == item.UserId && row.BindingId == item.BindingId &&
            row.System == item.System && row.Status == "queued" && row.LastErrorCode == "summary_pending" &&
            row.Id != item.Id && row.NextAttemptAt <= now).Join(db.Notices.Where(row => !row.Cancelled &&
                (row.ExpiresAt == null || row.ExpiresAt > now)), row => row.NotificationId, row => row.Id,
                (delivery, original) => new { Delivery = delivery, Notice = original }).ToListAsync(ct);
        var count = other.Count + 1;
        var text = notice.Locale switch { "en" => $"{count} new notifications", "ru" => $"Новых уведомлений: {count}", _ => $"{count} yeni bildiriş" };
        var result = await transports.Get(item.Channel).SendAsync(account, binding.Address, job.Id, new("", text, null, null, [], []), ct);
        if (result.Retryable) throw new HttpRequestException("Summary delivery failed.");
        foreach (var pair in other.Select(entry => (entry.Delivery, entry.Notice)).Prepend((Delivery: item, Notice: notice)))
            SetStatus(pair.Delivery, pair.Notice, result.Successful ? "sent" : "failed", result.Code ?? "summarized");
    }

    public async Task PatchAsync(string id, PatchMessage patch, CancellationToken ct)
    {
        var rows = await db.Deliveries.AsNoTracking().Where(row => row.NotificationId == id && row.Channel == "telegram" &&
            (row.Status == "sent" || row.Status == "delivered" || row.Status == "read") && row.ProviderId != null).ToListAsync(ct);
        foreach (var row in rows)
        {
            var binding = await db.Bindings.FindAsync([row.BindingId], ct);
            if (config.Account(row.AccountId) is { } account && binding?.Address is { } address && binding.Status == "active")
                await telegram.EditAsync(account, address, row.ProviderId!, patch.UpdateMessage is { } text ? Wire.Redact(text) : null,
                    patch.RemoveActions, ct);
        }
    }

    internal void SetStatus(Delivery item, Notice notice, string status, string? code)
    {
        item.Status = status;
        item.LastErrorCode = code;
        item.StatusAt = clock.GetUtcNow();
        item.NextAttemptAt = null;
        if (notice.Request is not null && documents.Read(notice).StatusWebhook)
        {
            var reportId = ids.Create("st");
            queue.Add("status", null, new StatusWork(notice.System, reportId, notice.Id, item.Id, item.Channel, status,
                item.Attempts, code, item.StatusAt));
        }
    }

    private async Task AdvanceFallbackAsync(Delivery item, Notice notice, CancellationToken ct)
    {
        if (item.DeliveryMode != Wire.DeliveryModeFallback) return;
        var remaining = await db.Deliveries
            .Where(row => row.NotificationId == notice.Id && row.Order > item.Order && row.Status == "queued")
            .OrderBy(row => row.Order)
            .ToListAsync(ct);
        if (remaining.Count == 0) return;

        if (item.Status is "sent" or "delivered" or "read")
        {
            foreach (var next in remaining)
                SetStatus(next, notice, "cancelled", "fallback_not_needed");
            return;
        }

        if (item.Status is "failed" or "blocked" or "dead")
        {
            var next = remaining[0];
            var now = clock.GetUtcNow();
            next.NextAttemptAt = now;
            queue.Add("deliver", notice.Id, next.Id, now);
            signal.Wake();
        }
    }

    private async Task<List<Media>> ResolveFilesAsync(string system, AttachmentRef[] refs, ChannelCapabilities capabilities, CancellationToken ct)
    {
        if (refs.Length > 0 && !capabilities.Attachments) throw ApiProblem.Invalid("attachment_unsupported");
        var files = new List<Media>(refs.Length);
        var remaining = capabilities.MaxTotalBytes;
        foreach (var reference in refs)
        {
            var limit = Math.Min(remaining, capabilities.MaxFileBytes);
            Media media;
            if (reference.Url is { } url)
                media = await attachments.DownloadAsync(system, url, reference.Name, limit, ct);
            else
            {
                var record = await db.Files.FindAsync([reference.Id], ct);
                if (record is null || record.System != system || record.ExpiresAt <= clock.GetUtcNow()) throw ApiProblem.Invalid("attachment_not_found");
                if (record.Size > limit) throw ApiProblem.Invalid("attachment_size");
                media = await attachments.ReadStoredAsync(record, ct);
            }
            files.Add(media);
            remaining -= media.Bytes.Length;
        }
        return files;
    }

    private Button[] BuildButtons(Notice notice, Delivery delivery, Binding binding, ActionDefinition[] actions) =>
        actions.Select((action, index) =>
        {
            var label = action.Label.GetValueOrDefault(notice.Locale) ?? action.Label["az"];
            if (action.Url is not null)
                return new Button(label, null, action.Url);
            if (delivery.Channel == "telegram")
                return new Button(label, ActionTokens.Create(config.SigningKey, notice, delivery.AccountId, index, false), null);
            var webUrl = $"{config.PublicUrl}/v1/actions/{ActionTokens.CreateWeb(config.SigningKey, notice, delivery, binding, action.Id, index, true)}";
            return delivery.Channel == "ntfy" ? new Button(label, webUrl, null) : new Button(label, null, webUrl);
        }).ToArray();

    private async Task<Preferences> PreferencesAsync(string user, CancellationToken ct) =>
        (await db.Settings.FindAsync([user], ct)) is { } row ? Wire.Read<Preferences>(row.Value) : Preferences.Default;

    private async Task SaveCheckpointAsync(Job job, CancellationToken ct)
    {
        job.State = "queued";
        await db.SaveChangesAsync(ct);
        job.State = "done";
    }

    private static DateTimeOffset DueAt(Notice notice, Preferences preferences, DateTimeOffset now)
    {
        var due = DeliveryPolicy.QuietUntil(now, preferences.QuietHours, notice.Priority) ?? now;
        return notice.ExpiresAt is { } expiration && expiration < due ? expiration : due;
    }

    private static void Defer(Job job, Delivery item, DateTimeOffset due, Notice notice)
    {
        job.DueAt = notice.ExpiresAt is { } expiration && expiration < due ? expiration : due;
        job.State = "queued";
        item.Status = "queued";
        item.NextAttemptAt = job.DueAt;
    }
}
