using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Notifications.Core;
using Notifications.Host.Attachments;

namespace Notifications.Host.Transports;

internal sealed class WhatsAppTransport(IHttpClientFactory clients, ServiceConfiguration configuration) : IChannelTransport
{
    public string Channel => "whatsapp";
    public ChannelCapabilities Capabilities { get; } = new(true, true, false, true, false, 10 * 1024 * 1024, 18 * 1024 * 1024);

    public async Task<SendResult> SendAsync(ChannelAccount account, string address, string deliveryId,
        TransportMessage message, CancellationToken ct)
    {
        var credentials = configuration.Credentials(account);
        using var client = clients.CreateClient("provider");
        return await SendBridgeAsync(client, credentials["Url"], credentials["Token"], account.Session ?? account.Id,
            address, deliveryId, message, ct);
    }

    internal static async Task<SendResult> SendBridgeAsync(HttpClient client, string? url, string? token, string session,
        string address, string deliveryId, TransportMessage message, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(url) || string.IsNullOrEmpty(token)) return new(Code: "bridge_unconfigured");
        using var request = new HttpRequestMessage(HttpMethod.Post, $"{url.TrimEnd('/')}/sessions/{Uri.EscapeDataString(session)}/messages");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        request.Headers.Add("Idempotency-Key", deliveryId);
        request.Content = JsonContent.Create(new
        {
            to = address, text = string.Join("\n\n", new[] { message.Title, message.Markdown ?? message.Text }.Where(x => x.Length > 0)),
            files = message.Attachments.Select(file => new { name = file.Name, mime = file.Mime, data = Convert.ToBase64String(file.Bytes) })
        }, options: Wire.Json);
        using var response = await client.SendAsync(request, ct);
        JsonElement body;
        try { body = await response.Content.ReadFromJsonAsync<JsonElement>(ct); }
        catch (JsonException) when (!response.IsSuccessStatusCode) { return TransportHttp.Error(response); }
        if (response.IsSuccessStatusCode)
        {
            var count = body.Prop("files_sent");
            if (count.ValueKind == JsonValueKind.Undefined) count = body.Prop("files");
            if (message.Attachments.Count > 0 && (count.ValueKind != JsonValueKind.Number || count.GetInt32() != message.Attachments.Count))
                return new(ProviderId: body.Str("id"), Code: "bridge_incomplete_attachments");
            return new(ProviderId: body.Str("id"));
        }
        return body.Str("message") switch
        {
            "session_not_connected" => new(Code: "session_not_connected", Retryable: true),
            "not_on_whatsapp" => new(Code: "not_on_whatsapp"),
            "invalid_phone" => new(Code: "invalid_phone"),
            "opt_out" => new(Code: "opt_out", Blocked: true),
            _ => TransportHttp.Error(response)
        };
    }

    public static InboundUpdate? ParseUpdate(JsonElement update, ChannelAccount account)
    {
        if (update.Str("session") != (account.Session ?? account.Id) || update.Str("id") is not { } id) return null;
        if (update.Str("status") is { } status && update.Str("provider_id") is { } provider)
            return new(id, "", "", [], ProviderId: provider, Status: status);
        if (update.Str("from") is not { } from) return null;
        var files = new List<InboundFile>();
        var values = update.Prop("files");
        if (values.ValueKind == JsonValueKind.Array)
            foreach (var file in values.EnumerateArray().Take(AttachmentService.MaxFiles))
                if (file.Str("data") is { } data) files.Add(new(file.Str("name") ?? "attachment", file.Str("mime"), null, data));
        var image = update.Prop("image");
        if (files.Count == 0 && image.Str("data") is { } imageData)
            files.Add(new("photo", image.Str("mime"), null, imageData));
        return new(id, $"+{from.TrimStart('+')}", update.Str("text") ?? "", [.. files]);
    }
}
