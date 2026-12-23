using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using System.Net;

namespace Notifications.Core;

public static partial class Wire
{
    public static JsonSerializerOptions Json { get; } = new(JsonSerializerDefaults.Web)
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };

    public static string Write<T>(T value) => JsonSerializer.Serialize(value, Json);
    public static T Read<T>(string value) => JsonSerializer.Deserialize<T>(value, Json)
        ?? throw new JsonException("Missing JSON value.");
    public const string DeliveryModeFallback = "fallback";
    public const string DeliveryModeAll = "all";

    public static bool Locale(string? value) => value is "az" or "en" or "ru";
    public static bool Priority(string? value) => value is "normal" or "urgent" or "low";
    public static bool DeliveryMode(string? value) => value is DeliveryModeFallback or DeliveryModeAll;

    [GeneratedRegex("^[a-z][a-z0-9_.]{1,63}$")]
    public static partial Regex Key();

    [GeneratedRegex("^[a-z][a-z0-9_]{0,31}$")]
    public static partial Regex Command();

    [GeneratedRegex(@"\b(?:eyJ[A-Za-z0-9_-]+\.[A-Za-z0-9_-]+\.[A-Za-z0-9_-]+|(?:sk|re)_[A-Za-z0-9_-]{16,}|sk-[A-Za-z0-9_-]{16,}|[a-fA-F0-9]{48,})\b")]
    private static partial Regex Secret();

    [GeneratedRegex(@"\{([a-zA-Z0-9_]+)\}")]
    private static partial Regex Placeholder();

    [GeneratedRegex("<[^>]*>")]
    private static partial Regex HtmlTag();

    public static string Redact(string value) => Secret().Replace(value, "[redacted]");
    public static bool TemplateValid(TemplateDefinition template) =>
        new[] { template.Subject, template.Body, template.HtmlBody }
            .OfType<string>().SelectMany(value => Placeholder().Matches(value).Cast<Match>())
            .All(match => template.Params?.Contains(match.Groups[1].Value, StringComparer.Ordinal) == true);

    public static Content Render(TemplateDefinition template, IReadOnlyDictionary<string, JsonElement> parameters)
    {
        string Substitute(string value, bool html) => Redact(Placeholder().Replace(value, match =>
        {
            var key = match.Groups[1].Value;
            var parameter = parameters[key].ToString();
            return html ? WebUtility.HtmlEncode(parameter) : parameter;
        }));
        return new(Substitute(template.Subject ?? "", false), Substitute(template.Body, false),
            Html: template.HtmlBody is null ? null : Substitute(template.HtmlBody, true));
    }

    public static string PlainHtml(string html) => WebUtility.HtmlDecode(HtmlTag().Replace(html, " ")).Trim();
}

public sealed record Recipient(string UserId, string? TenantId);
public sealed record Content(string Title, string Body, string? Url = null, string? Html = null, string? Markdown = null);
public sealed record TemplateRef(string Key, Dictionary<string, JsonElement>? Params);
public sealed record TemplateDefinition(string Body, string? Subject, string? HtmlBody, string[]? Params, int Version = 0);
public sealed record ActionDefinition(string Id, Dictionary<string, string> Label, string? Style,
    bool RequiresConfirmation, string? Url, JsonElement? Payload);
public sealed record AttachmentRef(string? Id, string? Url, string? Name);
public sealed record NotificationRequest(string Event, Recipient Recipient, TemplateRef? Template, Content? Content,
    string? Locale, string[]? Channels, string? Priority, string? DedupeKey, string? CorrelationId,
    DateTimeOffset? ExpiresAt, DateTimeOffset? ScheduledAt, ActionDefinition[]? Actions, string? CallbackUrl,
    bool StatusWebhook, AttachmentRef[]? Attachments);
public sealed record EventDefinition(string Key, string[] DefaultChannels, string Priority, bool UserConfigurable = true,
    Dictionary<string, string>? Description = null);
public sealed record CommandDefinition(string Name, Dictionary<string, string> Description, string? ArgsHint);
public sealed record QuietHours(bool Enabled, string? From, string? To, string? Timezone);
public sealed record Preferences(QuietHours QuietHours, Dictionary<string, Dictionary<string, Dictionary<string, bool>>> Events,
    string? Locale = null, string[]? ChannelOrder = null, string? DeliveryMode = null,
    Dictionary<string, string>? SystemDeliveryModes = null,
    Dictionary<string, Dictionary<string, string>>? EventDeliveryModes = null)
{
    public static Preferences Default { get; } = new(new(false, null, null, null), [], "az", null, Wire.DeliveryModeFallback, null, null);
}

public sealed record ChannelCapabilities(bool PlainText, bool Markdown, bool Html, bool Attachments, bool InlineButtons,
    int MaxFileBytes, int MaxTotalBytes);
public sealed record ChannelAccount(string Id, string Channel, string? OwnerSystem, string? Username, string? Address,
    bool Polling = false, string? Session = null)
{
    public bool Serves(string system) => OwnerSystem is null || OwnerSystem == system;
}

public sealed record Media(string Name, string Mime, byte[] Bytes);
public sealed record Button(string Label, string? Data = null, string? Url = null);
public sealed record TransportMessage(string Title, string Text, string? Html, string? Markdown,
    IReadOnlyList<Button> Buttons, IReadOnlyList<Media> Attachments,
    string Priority = "normal", string? ClickUrl = null);
public sealed record SendResult(string? ProviderId = null, string? Code = null, bool Retryable = false, bool Blocked = false,
    TimeSpan? RetryAfter = null)
{
    public bool Successful => Code is null;
}

public interface IChannelTransport
{
    string Channel { get; }
    ChannelCapabilities Capabilities { get; }
    Task<SendResult> SendAsync(ChannelAccount account, string address, string deliveryId, TransportMessage message,
        CancellationToken cancellationToken);
}

public sealed record InboundFile(string Name, string? Mime, string? Reference, string? Base64);
public sealed record InboundUpdate(string UpdateId, string Address, string Text, InboundFile[] Files,
    string? CallbackData = null, string? QueryId = null, string? ProviderId = null, string? Status = null);
