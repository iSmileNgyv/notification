using System.Globalization;
using System.Net.Mail;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Notifications.Core;
using Notifications.Host.Features.Inbound;
using Notifications.Host.Persistence;
using Notifications.Host.Transports;

namespace Notifications.Host.Features.Users;

internal sealed record StartLink(string Channel, string? Address, string? AccountId);
internal sealed record VerifyLink(string Code);
internal sealed record DirectSend(string AccountId, string Address, string Title, string Text, string? BindingId = null);

internal sealed partial class LinkService(NotificationsDb db, QueueWriter queue, DatabaseLocks locks,
    ServiceConfiguration configuration, IConfiguration rawConfig, IPrefixedIdGenerator ids, TimeProvider clock, NtfyTransport ntfy)
{
    [GeneratedRegex("^\\+[1-9][0-9]{6,14}$")]
    private static partial Regex Phone();

    [GeneratedRegex("^iso_[0-9a-f]{32}$")]
    private static partial Regex NtfyTopic();

    public async Task<IResult> StartAsync(string user, string issuer, StartLink request, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(issuer) || issuer.Length > 512 || issuer.Any(char.IsWhiteSpace))
            throw new ApiProblem(403, "missing_issuer");
        var account = configuration.Accounts.FirstOrDefault(item => item.Channel == request.Channel &&
            (request.AccountId is null || request.AccountId == item.Id)) ?? throw ApiProblem.Invalid("account_not_found");
        if (account.Channel == "ntfy")
            return await StartNtfyAsync(user, issuer, account, ct);

        var address = Normalize(account.Channel, request.Address);
        if (account.Channel != "telegram" && address is null) throw ApiProblem.Invalid("invalid_address");
        if (account.Channel == "telegram" && string.IsNullOrWhiteSpace(account.Username))
            throw ApiProblem.Invalid("bot_username_missing");

        await using var lease = await locks.AcquireAsync("bindings", ct);
        var now = clock.GetUtcNow();
        if (address is not null &&
            await db.Bindings.CountAsync(binding => binding.AccountId == account.Id && binding.Address == address &&
                binding.CreatedAt > now.AddMinutes(-10) && binding.Status != "active", ct) >= 5)
            throw new ApiProblem(429, "link_rate_limited");
        var id = ids.Create("bind");
        var code = account.Channel switch
        {
            "telegram" => $"{id[5..]}_{Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(12))}",
            "email" => Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16)),
            _ => RandomNumberGenerator.GetInt32(0, 1_000_000).ToString("D6", CultureInfo.InvariantCulture)
        };
        var binding = new Binding
        {
            Id = id, AccountId = account.Id, Channel = account.Channel, Address = address, Issuer = issuer, UserId = user,
            CodeHash = Hash(id, code), CreatedAt = now, ExpiresAt = now.AddMinutes(10)
        };
        db.Bindings.Add(binding);
        if (address is not null)
        {
            var locale = await LocaleAsync(user, ct);
            var (title, text) = locale switch
            {
                "en" => ("Link your account", $"Verification code: {code}. It expires in 10 minutes."),
                "ru" => ("Привязка аккаунта", $"Код подтверждения: {code}. Он действует 10 минут."),
                _ => ("Hesabı bağla", $"Təsdiq kodu: {code}. Kod 10 dəqiqə etibarlıdır.")
            };
            if (account.Channel == "email")
            {
                var url = $"{configuration.PublicUrl}/v1/integrations/email/verify/{id}?code={code}";
                text = locale switch
                {
                    "en" => $"Confirm your email within 10 minutes:\n{url}",
                    "ru" => $"Подтвердите адрес в течение 10 минут:\n{url}",
                    _ => $"E-poçt ünvanını 10 dəqiqə ərzində təsdiqlə:\n{url}"
                };
            }
            // The verification secret is sealed at rest and cleared after dispatch.
            queue.Add("verify_link", id, new DirectSend(account.Id, address, title, text, id));
            await queue.CommitAsync(ct);
        }
        else await db.SaveChangesAsync(ct);
        var deepLink = account.Channel == "telegram" ? $"https://t.me/{account.Username}?start={code}" : null;
        return Results.Json(new { binding_id = id, code = account.Channel == "telegram" ? code : null,
            deep_link = deepLink, binding.ExpiresAt }, statusCode: 201);
    }

    public async Task<Binding> ConfirmAsync(string? user, string id, string code, ChannelAccount? account,
        string? inboundAddress, CancellationToken ct)
    {
        await using var lease = await locks.AcquireAsync("bindings", ct);
        var row = await db.Bindings.FindAsync([id], ct);
        if (row is null || user is not null && (row.UserId != user || row.Channel == "telegram") ||
            account is not null && row.AccountId != account.Id)
            throw ApiProblem.Missing();
        if (row.Status == "active" && user is not null) return row;
        if (row.Status != "pending" || row.ExpiresAt <= clock.GetUtcNow() || row.Failures >= 5)
            throw ApiProblem.Invalid("link_expired");
        if (code is not { Length: <= 64 } || !Signatures.EqualsFixed(row.CodeHash, Hash(id, code)))
        {
            row.Failures++;
            if (row.Failures >= 5)
            {
                row.Status = "disabled";
                row.CodeHash = null;
            }
            await db.SaveChangesAsync(ct);
            throw ApiProblem.Invalid("invalid_code");
        }
        var address = inboundAddress ?? row.Address ?? throw ApiProblem.Invalid("invalid_address");
        if (await db.Bindings.AnyAsync(b => b.AccountId == row.AccountId && b.Address == address && b.Status == "active", ct))
            throw new ApiProblem(409, "address_already_linked");
        row.Address = address;
        row.Status = "active";
        row.CodeHash = null;
        if (row.Channel == "email")
        {
            var token = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
            row.LookupHash = Signatures.Digest(configuration.SigningKey, $"email-reply:{row.Id}:{token}");
            var locale = await LocaleAsync(row.UserId, ct);
            var message = locale switch
            {
                "en" => "To send files to this account by email, keep the following prefix in the subject. Keep it private.",
                "ru" => "Для отправки файлов на этот адрес сохраните префикс в теме. Не передавайте его другим.",
                _ => "Bu hesaba e-poçtla fayl göndərmək üçün mövzuda aşağıdakı prefiksi saxlayın. Onu paylaşmayın."
            };
            queue.Add("direct", null, new DirectSend(row.AccountId, address, $"[notify:{token}]", message, row.Id));
        }
        await EmitAsync(row, "active", ct);
        return row;
    }

    public async Task UnlinkAsync(string user, string id, CancellationToken ct)
    {
        await using var lease = await locks.AcquireAsync("bindings", ct);
        var row = await db.Bindings.FindAsync([id], ct);
        if (row is null || row.UserId != user) throw ApiProblem.Missing();
        var active = row.Status is "active" or "blocked_by_user";
        string? subscriberUser = null;
        if (row.Channel == "ntfy" && row.Metadata is not null)
        {
            try
            {
                using var doc = JsonDocument.Parse(row.Metadata);
                subscriberUser = doc.RootElement.Str("subscriber_user");
            }
            catch (JsonException) { }
        }
        row.Status = "disabled";
        row.Address = null;
        row.CodeHash = null;
        row.LookupHash = null;
        row.Metadata = null;
        if (active) await EmitAsync(row, "disabled", ct);
        else await db.SaveChangesAsync(ct);
        if (subscriberUser is not null && configuration.Account(row.AccountId) is { } account)
            await ntfy.RevokeSubscriberAsync(account, subscriberUser, ct);
    }

    private async Task<IResult> StartNtfyAsync(string user, string issuer, ChannelAccount account, CancellationToken ct)
    {
        var credentials = configuration.Credentials(account);
        var serverUrl = credentials["PublicBaseUrl"] ?? credentials["PublicUrl"] ?? rawConfig["Ntfy:PublicBaseUrl"] ?? credentials["Url"] ?? account.Address;
        if (!Identity.WebLink(serverUrl) || !Uri.TryCreate(serverUrl, UriKind.Absolute, out var uri))
            throw ApiProblem.Invalid("ntfy_unconfigured");

        var topic = $"iso_{Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16))}";
        var subscriber = await ntfy.ProvisionSubscriberAsync(account, topic, ct);

        await using var lease = await locks.AcquireAsync("bindings", ct);
        var now = clock.GetUtcNow();
        var id = ids.Create("bind");
        var host = uri.IsDefaultPort ? uri.IdnHost : FormattableString.Invariant($"{uri.IdnHost}:{uri.Port}");
        var basePath = uri.AbsolutePath.TrimEnd('/');
        var deepLink = $"ntfy://{host}{basePath}/{topic}";
        var binding = new Binding
        {
            Id = id, AccountId = account.Id, Channel = account.Channel, Address = topic, Issuer = issuer, UserId = user,
            Status = "active", Metadata = Wire.Write(new { topic, subscribe_url = deepLink, subscriber_user = subscriber.Username }),
            CreatedAt = now, ExpiresAt = now
        };
        db.Bindings.Add(binding);
        await EmitAsync(binding, "active", ct);
        return Results.Json(new
        {
            binding_id = id, topic, deep_link = deepLink, read_token = subscriber.ReadToken,
            subscriber_user = subscriber.Username, status = "active"
        }, statusCode: 201);
    }

    private async Task EmitAsync(Binding row, string status, CancellationToken ct)
    {
        var account = configuration.Account(row.AccountId);
        var owner = account?.OwnerSystem;
        var systems = account is null ? [] : await db.Systems.Where(system => owner == null || system.System == owner)
            .Select(system => system.System).ToListAsync(ct);
        var locale = await LocaleAsync(row.UserId, ct);
        foreach (var system in systems)
        {
            var callback = new OwnerCallback(1, ids.Create("cb"), "link_changed", system, clock.GetUtcNow(), row.Channel,
                new(row.UserId, null, locale, row.Issuer), Link: new(row.Id, status));
            queue.Add("callback", null, new CallbackWork(callback, null, null, null, null, []));
        }
        await queue.CommitAsync(ct);
    }

    public async Task<string> LocaleAsync(string user, CancellationToken ct) =>
        (await db.Settings.FindAsync([user], ct)) is { } settings ? Wire.Read<Preferences>(settings.Value).Locale ?? "az" : "az";

    public static string? Normalize(string channel, string? address)
    {
        if (string.IsNullOrWhiteSpace(address) || address.Length > 254) return null;
        return channel switch
        {
            "whatsapp" => Phone().IsMatch(address) ? address : null,
            "email" => MailAddress.TryCreate(address, out var mail) ? mail.Address.ToLowerInvariant() : null,
            "telegram" => long.TryParse(address, NumberStyles.None, CultureInfo.InvariantCulture, out var id) && id > 0 ? address : null,
            "ntfy" => NtfyTopic().IsMatch(address) ? address : null,
            _ => null
        };
    }

    public static object View(Binding row) => new
    {
        row.Id, row.Channel, row.AccountId, row.Status, row.CreatedAt, row.Issuer,
        display = row.Address is { } address ? $"••••{address[^Math.Min(4, address.Length)..]}" : null
    };

    private string Hash(string id, string code) => Signatures.Digest(configuration.SigningKey, $"link:{id}:{code}");
}
