using Microsoft.EntityFrameworkCore;
using Notifications.Core;
using Notifications.Host.Features.Users;
using Notifications.Host.Persistence;
using Notifications.Host.Transports;

namespace Notifications.Host.Features.Inbound;

internal enum WebActionStatus
{
    Ok,
    Invalid,
    Stale,
    AlreadyUsed
}

internal sealed record WebActionPreview(WebActionStatus Status, string? Title = null, string? ActionLabel = null,
    string Locale = "az");

internal sealed record WebActionResult(WebActionStatus Status, string Message);

internal sealed class ActionDispatchService(NotificationsDb db, QueueWriter queue, DatabaseLocks locks,
    ServiceConfiguration configuration, TimeProvider clock, IPrefixedIdGenerator ids, LinkService links,
    TelegramTransport telegram, NoticeDocuments documents)
{
    private static readonly TimeSpan DefaultWebActionTtl = TimeSpan.FromHours(24);

    public async Task DispatchInboundAsync(ChannelAccount account, Binding binding, InboundUpdate update,
        string locale, CancellationToken ct)
    {
        if (update.CallbackData is null || ActionTokens.Parse(update.CallbackData) is not { } token) return;

        await using var lease = await locks.AcquireAsync($"notice:{token.Id}", ct);
        var notice = await db.Notices.FindAsync([token.Id], ct);
        if (notice is null || notice.UserId != binding.UserId || !account.Serves(notice.System) ||
            !Signatures.EqualsFixed(ActionTokens.Create(configuration.SigningKey, notice, account.Id, token.Index, token.Confirmed),
                update.CallbackData))
        {
            if (account.Channel == "telegram" && update.QueryId is { } invalidQuery)
                await telegram.AnswerAsync(account, invalidQuery, InboundService.Phrase(locale, "invalid_action"), ct);
            return;
        }
        if (IsExpired(notice, clock.GetUtcNow()))
        {
            if (account.Channel == "telegram" && update.QueryId is { } staleQuery)
            {
                await telegram.AnswerAsync(account, staleQuery, InboundService.Phrase(locale, "stale"), ct);
                if (update.ProviderId is { } staleProvider)
                    await telegram.EditAsync(account, update.Address, staleProvider, InboundService.Phrase(locale, "stale"), true, ct);
            }
            return;
        }

        var delivery = await db.Deliveries.SingleOrDefaultAsync(
            row => row.NotificationId == notice.Id && row.BindingId == binding.Id, ct);
        if (delivery is null) return;
        if (account.Channel == "telegram" && (update.ProviderId is null || delivery.ProviderId?.Split(',')[0] != update.ProviderId))
            return;

        var request = documents.Read(notice);
        if (request.Actions is not { } actions || token.Index >= actions.Length) return;
        var action = actions[token.Index];
        if (action.Url is not null) return;

        if (await db.CallbackReceipts.FindAsync([notice.Id, action.Id], ct) is not null)
        {
            if (account.Channel == "telegram" && update.QueryId is { } dupQuery)
                await telegram.AnswerAsync(account, dupQuery, InboundService.Phrase(locale, "working"), ct);
            return;
        }

        if (action.RequiresConfirmation && !token.Confirmed && account.Channel == "telegram" &&
            update.QueryId is { } confirmQuery && update.ProviderId is { } confirmProvider)
        {
            await telegram.AnswerAsync(account, confirmQuery, InboundService.Phrase(locale, "confirm"), ct);
            await telegram.SetConfirmationAsync(account, update.Address, confirmProvider,
                new(InboundService.Phrase(locale, "confirm"),
                    ActionTokens.Create(configuration.SigningKey, notice, account.Id, token.Index, true)), ct);
            return;
        }

        if (account.Channel == "telegram" && update.QueryId is { } okQuery)
            await telegram.AnswerAsync(account, okQuery, InboundService.Phrase(locale, "working"), ct);

        EnqueueCallback(notice, delivery, binding, account, action, request.CallbackUrl, locale, token.Confirmed, update.ProviderId);
        await db.SaveChangesAsync(ct);
    }

    public async Task<WebActionPreview> PreviewWebAsync(string tokenValue, CancellationToken ct)
    {
        var resolved = await ResolveWebAsync(tokenValue, ct);
        if (resolved.Status != WebActionStatus.Ok)
            return new(resolved.Status, Locale: resolved.Locale);

        var content = Wire.Read<Content>(resolved.Notice!.Content!);
        var label = resolved.Action!.Label.GetValueOrDefault(resolved.Locale) ?? resolved.Action.Label["az"];
        return new(WebActionStatus.Ok, content.Title, label, resolved.Locale);
    }

    public async Task<WebActionResult> ExecuteWebAsync(string tokenValue, CancellationToken ct)
    {
        if (ActionTokens.ParseWeb(tokenValue) is not { } parsed)
            return new(WebActionStatus.Invalid, InboundService.Phrase("az", "invalid_action"));

        await using var lease = await locks.AcquireAsync($"notice:{parsed.NoticeId}", ct);
        var resolved = await ResolveWebAsync(tokenValue, ct);
        if (resolved.Status != WebActionStatus.Ok)
        {
            var phraseKey = resolved.Status switch
            {
                WebActionStatus.Stale => "stale",
                WebActionStatus.AlreadyUsed => "stale",
                _ => "invalid_action"
            };
            return new(resolved.Status, InboundService.Phrase(resolved.Locale, phraseKey));
        }

        EnqueueCallback(resolved.Notice!, resolved.Delivery!, resolved.Binding!, resolved.Account!,
            resolved.Action!, resolved.Request!.CallbackUrl, resolved.Locale, confirmed: true, providerId: resolved.Delivery!.ProviderId);
        await queue.CommitAsync(ct);
        return new(WebActionStatus.Ok, InboundService.Phrase(resolved.Locale, "working"));
    }

    private async Task<ResolvedWebAction> ResolveWebAsync(string tokenValue, CancellationToken ct)
    {
        if (ActionTokens.ParseWeb(tokenValue) is not { } parsed)
            return new(WebActionStatus.Invalid, "az");

        var notice = await db.Notices.AsNoTracking().SingleOrDefaultAsync(row => row.Id == parsed.NoticeId, ct);
        if (notice is null) return new(WebActionStatus.Invalid, "az");

        var delivery = await db.Deliveries.AsNoTracking()
            .SingleOrDefaultAsync(row => row.Id == parsed.DeliveryId && row.NotificationId == notice.Id, ct);
        if (delivery is null) return new(WebActionStatus.Invalid, notice.Locale);

        var binding = await db.Bindings.AsNoTracking().SingleOrDefaultAsync(row => row.Id == delivery.BindingId, ct);
        var account = configuration.Account(delivery.AccountId);
        if (binding is null || account is null || binding.UserId != notice.UserId ||
            binding.Status != "active" || !account.Serves(notice.System))
            return new(WebActionStatus.Invalid, notice.Locale);

        if (notice.Request is null || notice.Content is null)
            return new(WebActionStatus.Stale, notice.Locale);

        var request = documents.Read(notice);
        if (request.Actions is not { } actions || parsed.Index >= actions.Length)
            return new(WebActionStatus.Invalid, notice.Locale);

        var action = actions[parsed.Index];
        if (action.Url is not null)
            return new(WebActionStatus.Invalid, notice.Locale);

        var expected = ActionTokens.CreateWeb(configuration.SigningKey, notice, delivery, binding,
            action.Id, parsed.Index, parsed.Confirmed);
        if (!Signatures.EqualsFixed(expected, tokenValue))
            return new(WebActionStatus.Invalid, notice.Locale);

        var locale = await links.LocaleAsync(binding.UserId, ct);
        var now = clock.GetUtcNow();
        if (IsExpired(notice, now) || (notice.ExpiresAt is null && notice.CreatedAt + DefaultWebActionTtl <= now))
            return new(WebActionStatus.Stale, locale);

        if (await db.CallbackReceipts.AsNoTracking().AnyAsync(
                row => row.NotificationId == notice.Id && row.ActionId == action.Id, ct))
            return new(WebActionStatus.AlreadyUsed, locale);

        return new(WebActionStatus.Ok, locale, notice, delivery, binding, account, request, action);
    }

    private void EnqueueCallback(Notice notice, Delivery delivery, Binding binding, ChannelAccount account,
        ActionDefinition action, string? callbackUrl, string locale, bool confirmed, string? providerId)
    {
        var payload = new OwnerCallback(1, ids.Create("cb"), "action", notice.System, clock.GetUtcNow(), account.Channel,
            new(binding.UserId, notice.TenantId, locale, binding.Issuer), notice.Id, notice.CorrelationId,
            new(action.Id, action.Payload, confirmed));
        db.CallbackReceipts.Add(new(notice.Id, action.Id, payload.CallbackId, payload.OccurredAt));
        queue.Add("callback", notice.Id,
            new CallbackWork(payload, callbackUrl, account.Id, binding.Address, providerId, [], delivery.Id));
    }

    private static bool IsExpired(Notice notice, DateTimeOffset now) =>
        notice.Cancelled || notice.Request is null || (notice.ExpiresAt is { } expires && expires <= now);

    private sealed record ResolvedWebAction(WebActionStatus Status, string Locale, Notice? Notice = null,
        Delivery? Delivery = null, Binding? Binding = null, ChannelAccount? Account = null,
        NotificationRequest? Request = null, ActionDefinition? Action = null);
}
