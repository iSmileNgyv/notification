using Microsoft.EntityFrameworkCore;
using Notifications.Core;
using Notifications.Host.Attachments;
using Notifications.Host.Features.Registry;
using Notifications.Host.Features.Sending;
using Notifications.Host.Features.Users;
using Notifications.Host.Persistence;
using Notifications.Host.Transports;
using Notifications.Host.Workers;

namespace Notifications.Host.Features.Inbound;

internal sealed class InboundService(NotificationsDb db, QueueWriter queue, DatabaseLocks locks,
    ServiceConfiguration configuration, TimeProvider clock, IPrefixedIdGenerator ids, LinkService links,
    TransportRegistry transports, TelegramTransport telegram, EmailTransport email, AttachmentService attachments,
    DeliveryJobs deliveries, NoticeDocuments documents)
{
    public async Task EnqueueAsync(ChannelAccount account, InboundUpdate update, CancellationToken ct)
    {
        if (update.UpdateId.Length is 0 or > 256) throw ApiProblem.Invalid("invalid_update_id");
        var address = LinkService.Normalize(account.Channel, update.Address);
        if (address is null && update.Status is null) return;
        await using var lease = await locks.AcquireAsync($"inbound:{account.Id}:{update.UpdateId}", ct);
        if (await db.InboundReceipts.FindAsync([account.Id, update.UpdateId], ct) is not null) return;
        db.InboundReceipts.Add(new(account.Id, update.UpdateId, clock.GetUtcNow()));
        queue.Add("inbound", null, new InboundWork(account.Id, update with { Address = address ?? "" }));
        await queue.CommitAsync(ct);
    }

    public async Task ProcessAsync(InboundWork work, CancellationToken ct)
    {
        var account = configuration.Account(work.AccountId);
        if (account is null) return;
        var update = work.Update;
        if (update.Status is not null)
        {
            await ApplyStatusAsync(account, update, ct);
            return;
        }

        var text = update.Text.Trim();
        var parts = text.Split(' ', 2, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var name = parts.Length > 0 && parts[0].StartsWith('/') ? parts[0][1..].Split('@')[0].ToLowerInvariant() : null;
        var args = parts.Length == 2 ? parts[1] : "";
        if (account.Channel == "telegram" && name == "start" && args.Length >= 27 && args[26] == '_')
        {
            try
            {
                var linked = await links.ConfirmAsync(null, $"bind_{args[..26]}", args, account, update.Address, ct);
                Reply(account, update.Address, Phrase(await links.LocaleAsync(linked.UserId, ct), "linked"));
            }
            catch (ApiProblem problem) when (problem.Status < 500)
            {
                Reply(account, update.Address, Phrase("az", "invalid_code"));
            }
            return;
        }

        var binding = await db.Bindings.AsNoTracking().SingleOrDefaultAsync(row => row.AccountId == account.Id &&
            row.Address == update.Address && row.Status == "active", ct);
        var locale = binding is null ? "az" : await links.LocaleAsync(binding.UserId, ct);
        if (binding is null)
        {
            if (update.QueryId is { } query) await telegram.AnswerAsync(account, query, Phrase(locale, "link"), ct);
            else if (account.Channel != "email") Reply(account, update.Address, Phrase(locale, "link"));
            return;
        }
        if (account.Channel == "email")
        {
            // From alone is untrusted. Require the per-binding reply secret issued after linking.
            if (binding.LookupHash is null || !EmailProof(binding, ref text)) return;
            name = null;
        }
        if (update.CallbackData is not null)
        {
            await ActionAsync(account, binding, update, locale, ct);
            return;
        }
        if (name is not null && RegistryEndpoints.Reserved.Contains(name))
        {
            await BuiltinAsync(account, binding, name, locale, ct);
            return;
        }
        await RouteMessageAsync(account, binding, update, name, args, text, locale, ct);
    }

    private bool EmailProof(Binding binding, ref string text)
    {
        const string prefix = "[notify:";
        var end = text.IndexOf(']');
        if (!text.StartsWith(prefix, StringComparison.Ordinal) || end is < 9 or > 100)
            return false;
        var token = text[prefix.Length..end];
        if (!Signatures.EqualsFixed(binding.LookupHash,
            Signatures.Digest(configuration.SigningKey, $"email-reply:{binding.Id}:{token}"))) return false;
        text = text[(end + 1)..].Trim();
        return true;
    }

    private async Task RouteMessageAsync(ChannelAccount account, Binding binding, InboundUpdate update,
        string? name, string args, string text, string locale, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        var conversation = await db.Conversations.FindAsync([account.Id, binding.Address], ct);
        var awaiting = conversation?.ExpiresAt > now && account.Serves(conversation.System) ? conversation : null;
        string? system;
        OwnerCommand? command = null;
        if (name is not null)
        {
            var registered = await db.Commands.FindAsync([name], ct);
            if (registered is null || !account.Serves(registered.System))
            {
                Reply(account, update.Address, Phrase(locale, "unknown_command"));
                return;
            }
            system = registered.System;
            command = new(name, Wire.Redact(args[..Math.Min(2000, args.Length)]));
        }
        else
        {
            system = awaiting?.System ?? account.OwnerSystem;
            if (text.Length == 0 && update.Files.Length == 0) return;
        }
        if (system is null || await db.Systems.FindAsync([system], ct) is null) return;
        if (name is not null && !await LimitCommandAsync(binding.UserId, now, ct))
        {
            Reply(account, update.Address, Phrase(locale, "rate"));
            return;
        }
        if (account.Channel == "email" && update.ProviderId is { } emailId)
        {
            var message = await email.ReceiveAsync(account, emailId, null, ct);
            if (message.Str("text") is { Length: > 0 } body) text = body;
        }

        var fileIds = new List<string>();
        var transport = transports.Get(account.Channel);
        var remaining = transport.Capabilities.MaxTotalBytes;
        foreach (var file in update.Files.Take(AttachmentService.MaxFiles))
        {
            try
            {
                var media = await ReadFileAsync(account, update, file, Math.Min(remaining, transport.Capabilities.MaxFileBytes), ct);
                if (media.Bytes.Length > remaining) throw ApiProblem.Invalid("attachment_size");
                var saved = await attachments.StoreAsync(system, media, ct);
                db.Files.Add(saved);
                fileIds.Add(saved.Id);
                remaining -= saved.Size;
            }
            catch (ApiProblem problem) when (problem.Status < 500)
            {
                if (account.Channel != "email") Reply(account, update.Address, Phrase(locale, "invalid_file"));
            }
        }
        if (command is null && text.Length == 0 && fileIds.Count == 0) return;
        var payload = new OwnerCallback(1, ids.Create("cb"), command is null ? "text" : "command", system, now, account.Channel,
            new(binding.UserId, null, locale, binding.Issuer), CorrelationId: command is null ? awaiting?.CorrelationId : null,
            Command: command, Text: command is null ? Wire.Redact(text[..Math.Min(4000, text.Length)]) : null);
        queue.Add("callback", null, new CallbackWork(payload, null, account.Id, update.Address, update.ProviderId, [.. fileIds]));
        if (command is null && awaiting is not null) db.Conversations.Remove(awaiting);
    }

    private async Task<Media> ReadFileAsync(ChannelAccount account, InboundUpdate update, InboundFile file, int limit, CancellationToken ct)
    {
        if (limit <= 0) throw ApiProblem.Invalid("attachment_size");
        if (account.Channel == "telegram") return await telegram.DownloadAsync(account, file, attachments, ct);
        if (account.Channel == "email" && file.Reference is { } id && update.ProviderId is { } emailId)
        {
            var reply = await email.ReceiveAsync(account, emailId, id, ct);
            if (reply.Str("download_url") is not { } url) throw ApiProblem.Invalid("attachment_download_failed");
            return await attachments.DownloadAsync("resend", url, file.Name, limit, ct);
        }
        if (file.Base64 is not { } data || data.Length > (limit + 2) / 3 * 4) throw ApiProblem.Invalid("attachment_size");
        try { return await attachments.ValidateAsync(file.Name, file.Mime, Convert.FromBase64String(data), limit, ct); }
        catch (FormatException) { throw ApiProblem.Invalid("attachment_encoding"); }
    }

    private async Task ActionAsync(ChannelAccount account, Binding binding, InboundUpdate update, string locale, CancellationToken ct)
    {
        if (account.Channel != "telegram" || update.QueryId is not { } query ||
            update.ProviderId is not { } provider || ActionTokens.Parse(update.CallbackData!) is not { } token) return;

        await using var lease = await locks.AcquireAsync($"notice:{token.Id}", ct);
        var notice = await db.Notices.FindAsync([token.Id], ct);
        if (notice is null || notice.UserId != binding.UserId || !account.Serves(notice.System) ||
            !Signatures.EqualsFixed(ActionTokens.Create(configuration.SigningKey, notice, account.Id, token.Index, token.Confirmed),
                update.CallbackData))
        {
            await telegram.AnswerAsync(account, query, Phrase(locale, "invalid_action"), ct);
            return;
        }
        if (notice.ExpiresAt <= clock.GetUtcNow() || notice.Request is null || notice.Cancelled)
        {
            await telegram.AnswerAsync(account, query, Phrase(locale, "stale"), ct);
            await telegram.EditAsync(account, update.Address, provider, Phrase(locale, "stale"), true, ct);
            return;
        }
        var delivery = await db.Deliveries.SingleOrDefaultAsync(row => row.NotificationId == notice.Id && row.BindingId == binding.Id, ct);
        if (delivery?.ProviderId?.Split(',')[0] != provider) return;
        var request = documents.Read(notice);
        if (request.Actions is not { } actions || token.Index >= actions.Length) return;
        var action = actions[token.Index];
        if (action.Url is not null) return;
        if (await db.CallbackReceipts.FindAsync([notice.Id, action.Id], ct) is not null)
        {
            await telegram.AnswerAsync(account, query, Phrase(locale, "working"), ct);
            return;
        }
        if (action.RequiresConfirmation && !token.Confirmed)
        {
            await telegram.AnswerAsync(account, query, Phrase(locale, "confirm"), ct);
            await telegram.SetConfirmationAsync(account, update.Address, provider,
                new(Phrase(locale, "confirm"), ActionTokens.Create(configuration.SigningKey, notice, account.Id, token.Index, true)), ct);
            return;
        }
        await telegram.AnswerAsync(account, query, Phrase(locale, "working"), ct);
        var payload = new OwnerCallback(1, ids.Create("cb"), "action", notice.System, clock.GetUtcNow(), account.Channel,
            new(binding.UserId, notice.TenantId, locale, binding.Issuer), notice.Id, notice.CorrelationId, new(action.Id, action.Payload, token.Confirmed));
        db.CallbackReceipts.Add(new(notice.Id, action.Id, payload.CallbackId, payload.OccurredAt));
        queue.Add("callback", notice.Id, new CallbackWork(payload, request.CallbackUrl, account.Id, update.Address, provider, [], delivery.Id));
        await db.SaveChangesAsync(ct);
    }

    private async Task BuiltinAsync(ChannelAccount account, Binding binding, string name, string locale, CancellationToken ct)
    {
        var address = binding.Address!;
        switch (name)
        {
            case "unlink":
                await links.UnlinkAsync(binding.UserId, binding.Id, ct);
                Reply(account, address, Phrase(locale, "unlinked"));
                break;
            case "channels":
                var channels = await db.Bindings.AsNoTracking().Where(row => row.UserId == binding.UserId && row.Status == "active")
                    .Select(row => row.Channel).Distinct().ToListAsync(ct);
                Reply(account, address, string.Join(", ", channels));
                break;
            case "mute":
                await using (await locks.AcquireAsync($"settings:{binding.UserId}", ct))
                {
                    var row = await db.Settings.FindAsync([binding.UserId], ct);
                    var preferences = row is null ? Preferences.Default with { Events = [] } : Wire.Read<Preferences>(row.Value);
                    var events = await db.Events.AsNoTracking().Where(evt => account.OwnerSystem == null || evt.System == account.OwnerSystem)
                        .ToListAsync(ct);
                    foreach (var group in events.GroupBy(evt => evt.System))
                    {
                        if (!preferences.Events.TryGetValue(group.Key, out var system)) preferences.Events[group.Key] = system = [];
                        foreach (var evt in group.Where(evt => Wire.Read<EventDefinition>(evt.Definition).UserConfigurable))
                        {
                            if (!system.TryGetValue(evt.Key, out var settings)) system[evt.Key] = settings = [];
                            settings[account.Channel] = false;
                        }
                    }
                    await UserEndpoints.SaveAsync(db, binding.UserId, preferences, ct);
                }
                Reply(account, address, Phrase(locale, "muted"));
                break;
            case "settings":
            case "tenant":
                Reply(account, address, Phrase(locale, name));
                break;
            default:
                var commands = await db.Commands.AsNoTracking().Where(item => account.OwnerSystem == null ||
                    item.System == account.OwnerSystem).OrderBy(item => item.Name).ToListAsync(ct);
                var list = commands.Select(item => Wire.Read<CommandDefinition>(item.Definition))
                    .Select(item => $"/{item.Name} — {item.Description.GetValueOrDefault(locale) ?? item.Description["az"]}");
                var help = string.Join('\n', RegistryEndpoints.Reserved.Select(value => $"/{value}").Concat(list));
                Reply(account, address, help[..Math.Min(help.Length, 3000)]);
                break;
        }
    }

    private async Task ApplyStatusAsync(ChannelAccount account, InboundUpdate update, CancellationToken ct)
    {
        if (update.ProviderId is null || update.Status is not ("delivered" or "read" or "failed")) return;
        var item = await db.Deliveries.FirstOrDefaultAsync(row => row.AccountId == account.Id && row.ProviderId == update.ProviderId, ct);
        if (item is null) throw new HttpRequestException("Waiting for the delivery receipt.");
        if (item.Status is not ("sent" or "delivered") || item.Status == update.Status) return;
        var notice = await db.Notices.FindAsync([item.NotificationId], ct);
        if (notice is not null) deliveries.SetStatus(item, notice, update.Status, update.Status == "failed" ? "provider_failed" : null);
    }

    private async Task<bool> LimitCommandAsync(string user, DateTimeOffset now, CancellationToken ct)
    {
        var minute = now.ToUnixTimeSeconds() / 60;
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            insert into notify.command_rate (user_id, minute, count) values ({user}, {minute}, 1)
            on conflict (user_id, minute) do update set count = command_rate.count + 1
            """, ct);
        return await db.Database.SqlQuery<int>($"""
            select count as "Value" from notify.command_rate where user_id = {user} and minute = {minute}
            """).SingleAsync(ct) <= 20;
    }

    private void Reply(ChannelAccount account, string address, string text) =>
        queue.Add("direct", null, new DirectSend(account.Id, address, "", text));

    internal static string Phrase(string locale, string key) => (key, locale) switch
    {
        ("linked", "en") => "Account linked.", ("linked", "ru") => "Аккаунт привязан.", ("linked", _) => "Hesab bağlandı.",
        ("link", "en") => "Link your account in Notifications settings.", ("link", "ru") => "Привяжите аккаунт в настройках уведомлений.", ("link", _) => "Hesabı bildiriş ayarlarında bağlayın.",
        ("unlinked", "en") => "Account disconnected.", ("unlinked", "ru") => "Аккаунт отвязан.", ("unlinked", _) => "Hesab ayrıldı.",
        ("invalid_code", "en") => "Invalid or expired link code.", ("invalid_code", "ru") => "Код недействителен или истёк.", ("invalid_code", _) => "Kod səhvdir və ya vaxtı bitib.",
        ("invalid_file", "en") => "This file was rejected.", ("invalid_file", "ru") => "Файл отклонён.", ("invalid_file", _) => "Fayl qəbul edilmədi.",
        ("confirm", "en") => "Confirm", ("confirm", "ru") => "Подтверждаю", ("confirm", _) => "Təsdiq edirəm",
        ("working", "en") => "Processing…", ("working", "ru") => "Обработка…", ("working", _) => "Gözləyin…",
        ("stale", "en") => "This action is no longer available.", ("stale", "ru") => "Действие уже недоступно.", ("stale", _) => "Əməl artıq əlçatan deyil.",
        ("invalid_action", "en") => "This button is unavailable.", ("invalid_action", "ru") => "Кнопка недоступна.", ("invalid_action", _) => "Düymə əlçatan deyil.",
        ("muted", "en") => "Notifications muted for this channel.", ("muted", "ru") => "Уведомления для канала отключены.", ("muted", _) => "Bu kanalın bildirişləri səssizə alındı.",
        ("tenant", "en") => "Choose your tenant in the owning app.", ("tenant", "ru") => "Выберите пространство в приложении.", ("tenant", _) => "Məkanı sahib tətbiqdə seçin.",
        ("settings", "en") => "Open Notifications settings in your app.", ("settings", "ru") => "Откройте настройки уведомлений в приложении.", ("settings", _) => "Tətbiqdə bildiriş ayarlarını açın.",
        ("rate", "en") => "Try again in a minute.", ("rate", "ru") => "Повторите через минуту.", ("rate", _) => "Bir dəqiqə sonra yenidən cəhd edin.",
        ("failed", "en") => "The operation failed. Try again on the web.", ("failed", "ru") => "Ошибка. Повторите действие в веб-приложении.", ("failed", _) => "Xəta baş verdi. Veb tətbiqdə yenidən cəhd edin.",
        _ => locale switch { "en" => "Unknown command. Use /help.", "ru" => "Неизвестная команда. Используйте /help.", _ => "Əmr tanınmadı. /help istifadə edin." }
    };
}
