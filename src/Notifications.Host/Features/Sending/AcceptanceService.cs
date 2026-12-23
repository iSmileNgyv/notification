using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Notifications.Core;
using Notifications.Host.Attachments;
using Notifications.Host.Persistence;
using Notifications.Host.Transports;

namespace Notifications.Host.Features.Sending;

internal sealed record Accepted(string NotificationId, string Status = "accepted", bool Duplicate = false);
internal sealed record BatchRequest(NotificationRequest[] Items);
internal sealed record PatchMessage(string? Toast, string? UpdateMessage, bool RemoveActions, AwaitingText? AwaitingText);
internal sealed record AwaitingText(int TtlSeconds, string? CorrelationId);

internal sealed class AcceptanceService(NotificationsDb db, QueueWriter queue, DatabaseLocks locks, TimeProvider clock,
    IPrefixedIdGenerator ids, TransportRegistry transports, ServiceConfiguration config, NoticeDocuments documents, ILogger<AcceptanceService> logger)
{
    public async Task<IResult> AcceptAsync(HttpContext context, bool batch, bool dryRun, CancellationToken ct)
    {
        var system = Identity.System(context);
        var key = context.Request.Headers["Idempotency-Key"].ToString();
        if (key.Length is < 8 or > 128) throw ApiProblem.Invalid("invalid_idempotency_key");
        var body = await Identity.ReadBodyAsync(context.Request, batch ? 100 * 16384 + 2048 : 16384, ct);
        var requests = batch ? Wire.Read<BatchRequest>(body).Items : [Wire.Read<NotificationRequest>(body)];
        if (requests is not { Length: >= 1 and <= 100 } ||
            requests.Any(request => request is null || Encoding.UTF8.GetByteCount(Wire.Write(request)) > 16384))
            throw ApiProblem.Invalid("invalid_batch");
        if (dryRun)
        {
            var preview = await PrepareAsync(system, requests[0], ct);
            var channels = DeliveryPolicy.Channels(requests[0], preview.Event, preview.Preferences, system);
            var bindings = await db.Bindings.AsNoTracking().Where(b => b.UserId == preview.Notice.UserId && b.Status == "active").ToListAsync(ct);
            var routed = channels.Where(channel => bindings.Any(b => b.Channel == channel && config.Account(b.AccountId)?.Serves(system) == true));
            return Results.Ok(new { content = Wire.Read<Content>(preview.Notice.Content!), channels = routed,
                delivery_mode = preview.Notice.DeliveryMode, dry_run = true });
        }

        var now = clock.GetUtcNow();
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes((batch ? "batch:" : "single:") + body)));
        // Serialize concurrent requests for one system, including different keys sharing a dedupe key.
        await using var lease = await locks.AcquireAsync($"accept:{system}", ct);
        var previous = await db.Acceptances.FindAsync([system, key], ct);
        if (previous is not null && previous.ExpiresAt > now)
        {
            if (previous.Hash != hash) throw new ApiProblem(409, "idempotency_conflict");
            return Reply(Wire.Read<Accepted[]>(previous.Result).Select(item => item with { Duplicate = true }).ToArray(),
                batch, batch ? 202 : 200);
        }

        var results = new List<Accepted>(requests.Length);
        foreach (var request in requests)
        {
            var prepared = await PrepareAsync(system, request, ct);
            var notice = prepared.Notice;
            Notice? duplicate = null;
            if (notice.DedupeKey is not null)
            {
                duplicate = db.Notices.Local.FirstOrDefault(row => row.System == system && row.UserId == notice.UserId &&
                    row.DedupeKey == notice.DedupeKey) ??
                    await db.Notices.AsNoTracking().Where(row => row.System == system && row.UserId == notice.UserId &&
                        row.DedupeKey == notice.DedupeKey && row.CreatedAt > now.AddDays(-1))
                        .OrderByDescending(row => row.Id).FirstOrDefaultAsync(ct);
            }
            results.Add(new(duplicate?.Id ?? notice.Id, Duplicate: duplicate is not null));
            if (duplicate is not null) continue;
            db.Notices.Add(notice);
            queue.Add("route", notice.Id, notice.Id, request.ScheduledAt?.ToUniversalTime());
        }
        if (previous is null)
        {
            previous = new Acceptance { System = system, Key = key };
            db.Acceptances.Add(previous);
        }
        previous.Hash = hash;
        previous.Result = Wire.Write(results);
        previous.ExpiresAt = now.AddDays(1);
        await queue.CommitAsync(ct);
        return Reply([.. results], batch, 202);
    }

    private static IResult Reply(Accepted[] results, bool batch, int status) =>
        batch ? Results.Json(new { items = results }, statusCode: status)
            : Results.Json(results[0], statusCode: status);

    private async Task<(Notice Notice, EventDefinition Event, Preferences Preferences)> PrepareAsync(
        string system, NotificationRequest request, CancellationToken ct)
    {
        if (request.Recipient?.UserId is not { Length: > 0 and <= 255 } userId ||
            userId.Any(char.IsWhiteSpace) || request.Recipient.TenantId is { Length: > 255 })
            throw ApiProblem.Invalid("invalid_recipient");
        if (request.Event is null || !Wire.Key().IsMatch(request.Event)) throw ApiProblem.Invalid("invalid_event");
        if ((request.Template is null) == (request.Content is null)) throw ApiProblem.Invalid("content_or_template_required");
        if (request.Locale is not null && !Wire.Locale(request.Locale) ||
            request.Priority is not null && !Wire.Priority(request.Priority) ||
            request.Channels?.Any(channel => channel is null || !transports.Contains(channel)) == true ||
            request.DedupeKey is { Length: > 128 } || request.CorrelationId is { Length: > 128 })
            throw ApiProblem.Invalid("invalid_notification");
        if (request.CallbackUrl is not null) config.AllowedUrl(request.CallbackUrl, "CallbackOrigins", system);
        ValidateActions(request.Actions ?? []);
        await ValidateFilesAsync(system, request.Attachments ?? [], ct);

        var registered = await db.Events.FindAsync([system, request.Event], ct) ?? throw ApiProblem.Invalid("unknown_event");
        var definition = Wire.Read<EventDefinition>(registered.Definition);
        var settings = await db.Settings.FindAsync([userId], ct);
        var preferences = settings is null ? Preferences.Default : Wire.Read<Preferences>(settings.Value);
        var locale = request.Locale ?? preferences.Locale ?? "az";
        var content = request.Content;
        if (content is null)
        {
            var template = request.Template!;
            if (string.IsNullOrWhiteSpace(template.Key)) throw ApiProblem.Invalid("unknown_template");
            var version = await db.Templates.Where(row => row.System == system && row.Key == template.Key &&
                (row.Locale == locale || row.Locale == "az")).OrderByDescending(row => row.Locale == locale)
                .ThenByDescending(row => row.Version).FirstOrDefaultAsync(ct) ?? throw ApiProblem.Invalid("unknown_template");
            var selected = Wire.Read<TemplateDefinition>(version.Definition);
            var parameters = template.Params ?? [];
            if (parameters.Count != (selected.Params?.Length ?? 0) ||
                parameters.Any(pair => selected.Params?.Contains(pair.Key, StringComparer.Ordinal) != true ||
                    pair.Value.ValueKind is not (JsonValueKind.String or JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False)))
                throw ApiProblem.Invalid("invalid_template_parameters");
            content = Wire.Render(selected, parameters);
        }
        if (content.Title is not { Length: <= 200 } || content.Body is not { Length: <= 3000 } ||
            content.Html is { Length: > 12000 } || content.Markdown is { Length: > 3000 } ||
            content.Url is not null && !Identity.WebLink(content.Url))
            throw ApiProblem.Invalid("invalid_content");

        var contentJson = Wire.Write(content);
        var safeContent = Wire.Redact(contentJson);
        var actions = Wire.Write(request.Actions ?? []);
        var safeActions = Wire.Redact(actions);
        var safeRequest = request with
        {
            Template = null, Content = null, Actions = Wire.Read<ActionDefinition[]>(safeActions)
        };
        if (contentJson != safeContent || safeActions != actions)
            NotifyLog.Redacted(logger, system);
        var mode = DeliveryPolicy.ResolveMode(request, definition, preferences, system);
        var notice = new Notice
        {
            Id = ids.Create("ntf"), System = system, UserId = userId, TenantId = request.Recipient.TenantId, Event = request.Event,
            CorrelationId = request.CorrelationId, DedupeKey = request.DedupeKey, Locale = locale, DeliveryMode = mode,
            CreatedAt = clock.GetUtcNow(), ExpiresAt = request.ExpiresAt?.ToUniversalTime(),
            Priority = request.Priority ?? definition.Priority, Content = safeContent, Request = documents.Store(safeRequest)
        };
        return (notice, definition, preferences);
    }

    private static void ValidateActions(ActionDefinition[] actions)
    {
        if (actions.Length > 6 || actions.Any(action => action?.Id is null || !Wire.Command().IsMatch(action.Id) ||
            action.Label?.GetValueOrDefault("az") is not { Length: > 0 and <= 100 } ||
            action.Label.Any(label => !Wire.Locale(label.Key) || label.Value is not { Length: > 0 and <= 100 }) ||
            action.Style is not (null or "default" or "primary" or "danger") ||
            action.Url is not null && !Identity.WebLink(action.Url) ||
            action.Payload is { } payload && (payload.ValueKind != JsonValueKind.Object ||
                Encoding.UTF8.GetByteCount(payload.GetRawText()) > 512)) ||
            actions.Select(action => action.Id).Distinct(StringComparer.Ordinal).Count() != actions.Length)
            throw ApiProblem.Invalid("invalid_actions");
    }

    private async Task ValidateFilesAsync(string system, AttachmentRef[] attachments, CancellationToken ct)
    {
        if (attachments.Length > AttachmentService.MaxFiles) throw ApiProblem.Invalid("attachment_count");
        foreach (var file in attachments)
        {
            if (file is null || (file.Id is null) == (file.Url is null) || file.Name is { Length: > 120 })
                throw ApiProblem.Invalid("invalid_attachment");
            if (file.Url is { } url) config.AllowedUrl(url, "AttachmentOrigins", system);
            else if (!await db.Files.AnyAsync(row => row.Id == file.Id && row.System == system && row.ExpiresAt > clock.GetUtcNow(), ct))
                throw ApiProblem.Invalid("attachment_not_found");
        }
    }
}
