using System.Net.Http.Headers;
using System.Text.Json;
using Notifications.Core;
using Notifications.Host.Attachments;

namespace Notifications.Host.Transports;

internal sealed class TelegramTransport(IHttpClientFactory clients, ServiceConfiguration config) : IChannelTransport
{
    private static readonly string[] PolledUpdates = ["message", "callback_query"];

    public string Channel => "telegram";
    public ChannelCapabilities Capabilities { get; } = new(true, true, false, true, true, 20 * 1024 * 1024, 20 * 1024 * 1024);

    private string Token(ChannelAccount account) => config.Credentials(account)["Token"]
        ?? throw new InvalidOperationException("Telegram account token is missing.");

    public Task<SendResult> SendAsync(ChannelAccount account, string address, string deliveryId,
        TransportMessage message, CancellationToken ct) =>
        SendTrackedAsync(account, address, message, null, _ => Task.CompletedTask, ct);

    internal async Task<SendResult> SendTrackedAsync(ChannelAccount account, string address, TransportMessage message,
        string? progress, Func<string, Task> checkpoint, CancellationToken ct)
    {
        var ids = progress?.Split(',').ToList() ?? [];
        var hasText = message.Title.Length > 0 || message.Text.Length > 0 || message.Markdown?.Length > 0 || message.Buttons.Count > 0;
        var body = string.Join("\n\n", new[] { message.Title, message.Markdown ?? message.Text }.Where(x => x.Length > 0));
        var markup = Markup(message.Buttons);
        if (hasText && ids.Count == 0)
        {
            var result = await CallAsync(account, "sendMessage", new
            {
                chat_id = address, text = body.Length == 0 ? "…" : body,
                parse_mode = message.Markdown is null ? null : "MarkdownV2", reply_markup = markup
            }, ct);
            if (!result.Result.Successful) return result.Result;
            ids.Add(result.Result.ProviderId ?? "");
            await checkpoint(string.Join(',', ids));
        }

        foreach (var file in message.Attachments.Skip(Math.Max(0, ids.Count - (hasText ? 1 : 0))))
        {
            using var form = new MultipartFormDataContent();
            form.Add(new StringContent(address), "chat_id");
            var photo = file.Mime is "image/jpeg" or "image/png" && file.Bytes.Length <= 10 * 1024 * 1024;
            var part = new ByteArrayContent(file.Bytes);
            part.Headers.ContentType = MediaTypeHeaderValue.Parse(file.Mime);
            form.Add(part, photo ? "photo" : "document", file.Name);
            using var client = clients.CreateClient("provider");
            using var response = await client.PostAsync(Endpoint(account, photo ? "sendPhoto" : "sendDocument"), form, ct);
            var result = await ParseAsync(response, ct);
            if (!result.Result.Successful) return result.Result;
            ids.Add(result.Result.ProviderId ?? "");
            await checkpoint(string.Join(',', ids));
        }

        return new(ProviderId: string.Join(',', ids));
    }

    private static object Markup(IReadOnlyList<Button> buttons) => new
    {
        inline_keyboard = buttons.Select(button => new[]
        {
            new { text = button.Label, url = button.Url, callback_data = button.Data }
        }).ToArray()
    };

    public Task AnswerAsync(ChannelAccount account, string queryId, string text, CancellationToken ct) =>
        CallAsync(account, "answerCallbackQuery", new { callback_query_id = queryId, text }, ct);

    public Task SetConfirmationAsync(ChannelAccount account, string address, string message, Button button, CancellationToken ct) =>
        CallAsync(account, "editMessageReplyMarkup", new { chat_id = address, message_id = message, reply_markup = Markup([button]) }, ct);

    public async Task EditAsync(ChannelAccount account, string address, string providerId, string? text, bool remove, CancellationToken ct)
    {
        var id = providerId.Split(',')[0];
        if (string.IsNullOrEmpty(id)) return;
        var result = text is not null
            ? await CallAsync(account, "editMessageText", new
            {
                chat_id = address, message_id = id, text,
                reply_markup = remove ? Markup([]) : null
            }, ct)
            : remove ? await CallAsync(account, "editMessageReplyMarkup", new { chat_id = address, message_id = id, reply_markup = Markup([]) }, ct)
            : default;
        if (result.Result?.Retryable == true) throw new HttpRequestException("Telegram edit failed.");
    }

    public async Task<JsonElement> PollAsync(ChannelAccount account, long? offset, CancellationToken ct)
    {
        var result = await CallAsync(account, "getUpdates", new { offset, timeout = 30,
            allowed_updates = PolledUpdates }, ct);
        if (!result.Result.Successful) throw new HttpRequestException("Telegram polling request failed.");
        return result.Body;
    }

    public async Task<Media> DownloadAsync(ChannelAccount account, InboundFile file, AttachmentService attachments,
        CancellationToken ct)
    {
        var resolved = await CallAsync(account, "getFile", new { file_id = file.Reference }, ct);
        if (!resolved.Result.Successful || resolved.Body.Str("file_path") is not { } path)
        {
            if (resolved.Result.Retryable) throw new HttpRequestException("Telegram file lookup unavailable.");
            throw ApiProblem.Invalid("telegram_file_not_found");
        }
        var escaped = string.Join('/', path.Split('/').Select(Uri.EscapeDataString));
        using var client = clients.CreateClient("provider");
        using var response = await client.GetAsync($"https://api.telegram.org/file/bot{Token(account)}/{escaped}",
            HttpCompletionOption.ResponseHeadersRead, ct);
        response.EnsureSuccessStatusCode();
        var bytes = await AttachmentService.ReadBytesAsync(await response.Content.ReadAsStreamAsync(ct), Capabilities.MaxFileBytes, ct);
        return await attachments.ValidateAsync(file.Name, file.Mime, bytes, Capabilities.MaxFileBytes, ct);
    }

    private string Endpoint(ChannelAccount account, string method) => $"https://api.telegram.org/bot{Token(account)}/{method}";

    private async Task<(SendResult Result, JsonElement Body)> CallAsync<T>(ChannelAccount account, string method, T payload,
        CancellationToken ct)
    {
        using var client = clients.CreateClient("provider");
        using var response = await client.PostAsJsonAsync(Endpoint(account, method), payload, Wire.Json, ct);
        return await ParseAsync(response, ct);
    }

    private static async Task<(SendResult Result, JsonElement Body)> ParseAsync(HttpResponseMessage response, CancellationToken ct)
    {
        JsonElement body;
        try { body = await response.Content.ReadFromJsonAsync<JsonElement>(ct); }
        catch (JsonException) when (!response.IsSuccessStatusCode) { return (TransportHttp.Error(response), default); }
        if (response.IsSuccessStatusCode && body.Prop("ok").ValueKind == JsonValueKind.True)
        {
            var data = body.Prop("result");
            return (new(ProviderId: data.Str("message_id")), data);
        }
        var delay = body.Prop("parameters").Prop("retry_after");
        return (response.IsSuccessStatusCode ? new(Code: "telegram_error", Retryable: true) :
            TransportHttp.Error(response, delay: delay.ValueKind == JsonValueKind.Number ? TimeSpan.FromSeconds(delay.GetInt32()) : null), default);
    }

    public static InboundUpdate? ParseUpdate(JsonElement update)
    {
        var id = update.Str("update_id");
        var callback = update.Prop("callback_query");
        var message = callback.ValueKind == JsonValueKind.Object ? callback.Prop("message") : update.Prop("message");
        var chat = message.Prop("chat");
        var chatId = chat.Str("id");
        if (id is null || chatId is null || chat.Str("type") != "private") return null;
        if (callback.ValueKind == JsonValueKind.Object)
            return callback.Prop("from").Str("id") == chatId && callback.Str("data") is { } data
                ? new(id, chatId, "", [], data, callback.Str("id"), message.Str("message_id")) : null;

        var files = new List<InboundFile>();
        var photos = message.Prop("photo");
        if (photos.ValueKind == JsonValueKind.Array && photos.GetArrayLength() > 0 &&
            photos[photos.GetArrayLength() - 1].Str("file_id") is { } photo)
            files.Add(new("photo.jpg", "image/jpeg", photo, null));
        var document = message.Prop("document");
        if (document.Str("file_id") is { } file)
            files.Add(new(document.Str("file_name") ?? "document", document.Str("mime_type"), file, null));
        return new(id, chatId, message.Str("text") ?? message.Str("caption") ?? "", [.. files]);
    }
}
