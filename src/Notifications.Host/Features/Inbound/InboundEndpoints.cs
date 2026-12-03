using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Notifications.Core;
using Notifications.Host.Transports;

namespace Notifications.Host.Features.Inbound;

internal static class InboundEndpoints
{
    public static void MapInbound(this RouteGroupBuilder api)
    {
        api.MapPost("/integrations/telegram/webhook/{accountId}", TelegramAsync).AllowAnonymous();
        api.MapPost("/integrations/telegram/webhook", TelegramAsync).AllowAnonymous();
        api.MapPost("/integrations/whatsapp/webhook/{accountId}", WhatsAppAsync).AllowAnonymous();
        api.MapPost("/integrations/whatsapp/webhook", WhatsAppAsync).AllowAnonymous();
        api.MapPost("/integrations/email/webhook/{accountId}", EmailAsync).AllowAnonymous();
    }

    private static async Task<IResult> TelegramAsync(string? accountId, HttpContext context, ServiceConfiguration options,
        InboundService incoming, CancellationToken ct)
    {
        var account = Resolve(options, "telegram", accountId);
        var token = context.Request.Headers["X-Telegram-Bot-Api-Secret-Token"].ToString();
        if (account.Polling || !Signatures.EqualsFixed(options.Credentials(account)["WebhookSecret"], token))
            throw new ApiProblem(401, "invalid_webhook_signature");
        using var json = JsonDocument.Parse(await Identity.ReadBodyAsync(context.Request, 128 * 1024, ct));
        if (json.RootElement.Str("update_id") is null) throw ApiProblem.Invalid("invalid_update");
        if (TelegramTransport.ParseUpdate(json.RootElement) is { } update)
            await incoming.EnqueueAsync(account, update, ct);
        return Results.Ok();
    }

    private static async Task<IResult> WhatsAppAsync(string? accountId, HttpContext context, ServiceConfiguration options,
        InboundService incoming, CancellationToken ct)
    {
        var account = Resolve(options, "whatsapp", accountId);
        var token = context.Request.Headers.Authorization.ToString();
        var credentials = options.Credentials(account);
        if (!token.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) ||
            !Signatures.EqualsFixed(credentials["InboundToken"] ?? credentials["Token"], token[7..]))
            throw new ApiProblem(403, "invalid_webhook_signature");
        using var json = JsonDocument.Parse(await Identity.ReadBodyAsync(context.Request, 26 * 1024 * 1024, ct));
        var update = WhatsAppTransport.ParseUpdate(json.RootElement, account) ?? throw ApiProblem.Invalid("invalid_update");
        await incoming.EnqueueAsync(account, update, ct);
        return Results.Ok(new { received = true });
    }

    private static async Task<IResult> EmailAsync(string accountId, HttpContext context, ServiceConfiguration options,
        TimeProvider clock, InboundService incoming, CancellationToken ct)
    {
        var account = Resolve(options, "email", accountId);
        var raw = await Identity.ReadBodyAsync(context.Request, 128 * 1024, ct);
        var headers = context.Request.Headers;
        var id = headers["svix-id"].ToString();
        if (!VerifyEmail(options.Credentials(account)["WebhookSecret"], clock.GetUtcNow(), raw, id,
            headers["svix-timestamp"].ToString(), headers["svix-signature"].ToString()))
            throw new ApiProblem(403, "invalid_webhook_signature");
        using var json = JsonDocument.Parse(raw);
        var type = json.RootElement.Str("type");
        var data = json.RootElement.Prop("data");
        if (data.Str("email_id") is not { } emailId) throw ApiProblem.Invalid("invalid_update");
        if (type == "email.received" && data.Str("from") is { } sender)
        {
            var to = data.Prop("to");
            if (to.ValueKind != JsonValueKind.Array || !to.EnumerateArray().Any(address =>
                string.Equals(address.GetString(), account.Address, StringComparison.OrdinalIgnoreCase)))
                throw ApiProblem.Invalid("wrong_email_account");
            var files = data.Prop("attachments");
            InboundFile[] attachments = files.ValueKind == JsonValueKind.Array
                ? files.EnumerateArray().Take(Attachments.AttachmentService.MaxFiles).Select(file =>
                    new InboundFile(file.Str("filename") ?? "attachment", file.Str("content_type"), file.Str("id"), null)).ToArray()
                : [];
            await incoming.EnqueueAsync(account, new(emailId, sender, data.Str("subject") ?? "", attachments, ProviderId: emailId), ct);
        }
        else if (type is "email.delivered" or "email.bounced" or "email.failed")
            await incoming.EnqueueAsync(account, new(id, "", "", [], ProviderId: emailId,
                Status: type == "email.delivered" ? "delivered" : "failed"), ct);
        return Results.Ok();
    }

    internal static bool VerifyEmail(string? secret, DateTimeOffset now, string body, string id, string timestamp, string signature)
    {
        if (secret?.StartsWith("whsec_", StringComparison.Ordinal) != true || id.Length == 0 ||
            !long.TryParse(timestamp, NumberStyles.None, CultureInfo.InvariantCulture, out var stamp) ||
            stamp < now.ToUnixTimeSeconds() - 300 || stamp > now.ToUnixTimeSeconds() + 300)
            return false;
        try
        {
            var expected = Convert.ToBase64String(HMACSHA256.HashData(Convert.FromBase64String(secret[6..]),
                Encoding.UTF8.GetBytes($"{id}.{timestamp}.{body}")));
            return signature.Split(' ', StringSplitOptions.RemoveEmptyEntries)
                .Any(value => value.StartsWith("v1,", StringComparison.Ordinal) && Signatures.EqualsFixed(expected, value[3..]));
        }
        catch (FormatException) { return false; }
    }

    private static ChannelAccount Resolve(ServiceConfiguration config, string channel, string? id)
    {
        var accounts = config.Accounts.Where(account => account.Channel == channel && (id is null || account.Id == id)).ToArray();
        return accounts.Length == 1 ? accounts[0] : throw ApiProblem.Missing();
    }
}
