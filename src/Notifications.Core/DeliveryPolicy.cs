using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Net;

namespace Notifications.Core;

public static class DeliveryPolicy
{
    private static readonly int[] DeliveryDelays = [10, 30, 120, 600, 1800, 7200, 21600];
    private static readonly int[] CallbackDelays = [60, 300, 1800, 7200, 43200];

    public static DateTimeOffset? RetryAt(DateTimeOffset now, DateTimeOffset start, DateTimeOffset? expires,
        int attempts, TimeSpan? retryAfter, bool callback = false, double jitter = 1)
    {
        var delays = callback ? CallbackDelays : DeliveryDelays;
        if (attempts < 1 || attempts > delays.Length)
            return null;
        var next = now + (retryAfter ?? TimeSpan.FromSeconds(delays[attempts - 1] * jitter));
        return next < start.AddDays(1) && (expires is null || next < expires) ? next : null;
    }

    public static bool Valid(QuietHours hours) =>
        !hours.Enabled || (Parse(hours.From, out _) && Parse(hours.To, out _) && Zone(hours.Timezone) is not null);

    public static DateTimeOffset? QuietUntil(DateTimeOffset now, QuietHours hours, string priority)
    {
        if (priority == "urgent" || !hours.Enabled || !Parse(hours.From, out var from) ||
            !Parse(hours.To, out var to) || Zone(hours.Timezone) is not { } zone || from == to)
            return null;

        var local = TimeZoneInfo.ConvertTime(now, zone);
        var time = TimeOnly.FromDateTime(local.DateTime);
        var overnight = from > to;
        if (overnight ? time < from && time >= to : time < from || time >= to)
            return null;

        var end = DateOnly.FromDateTime(local.DateTime).AddDays(overnight && time >= from ? 1 : 0).ToDateTime(to);
        while (zone.IsInvalidTime(end))
            end = end.AddMinutes(1);
        if (zone.IsAmbiguousTime(end))
            return new DateTimeOffset(end, zone.GetAmbiguousTimeOffsets(end).Min()).ToUniversalTime();
        return TimeZoneInfo.ConvertTimeToUtc(end, zone);
    }

    private static bool Parse(string? value, out TimeOnly time) =>
        TimeOnly.TryParseExact(value, "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out time);

    private static TimeZoneInfo? Zone(string? value)
    {
        if (value is null) return null;
        try { return TimeZoneInfo.FindSystemTimeZoneById(value); }
        catch (TimeZoneNotFoundException) { return null; }
        catch (InvalidTimeZoneException) { return null; }
    }

    public static string ResolveMode(NotificationRequest request, EventDefinition definition, Preferences preferences, string system)
    {
        if (definition.UserConfigurable)
        {
            if (preferences.EventDeliveryModes is not null &&
                preferences.EventDeliveryModes.TryGetValue(system, out var events) &&
                events.TryGetValue(request.Event, out var eventMode) &&
                Wire.DeliveryMode(eventMode))
                return eventMode;
            if (preferences.SystemDeliveryModes is not null &&
                preferences.SystemDeliveryModes.TryGetValue(system, out var systemMode) &&
                Wire.DeliveryMode(systemMode))
                return systemMode;
            if (Wire.DeliveryMode(preferences.DeliveryMode))
                return preferences.DeliveryMode!;
        }
        return Wire.DeliveryModeFallback;
    }

    public static string[] Channels(NotificationRequest request, EventDefinition definition, Preferences preferences, string system)
    {
        var eligible = (request.Channels ?? definition.DefaultChannels).Distinct(StringComparer.Ordinal)
            .Where(channel => definition.DefaultChannels.Contains(channel, StringComparer.Ordinal) &&
                (!definition.UserConfigurable ||
                 !preferences.Events.TryGetValue(system, out var events) ||
                 !events.TryGetValue(request.Event, out var channels) ||
                 !channels.TryGetValue(channel, out var enabled) || enabled))
            .ToArray();

        if (request.Channels is not null || !definition.UserConfigurable || preferences.ChannelOrder is not { Length: > 0 } order)
            return eligible;

        var ordered = new List<string>(eligible.Length);
        foreach (var preferred in order)
        {
            if (eligible.Contains(preferred, StringComparer.Ordinal) && !ordered.Contains(preferred, StringComparer.Ordinal))
                ordered.Add(preferred);
        }
        foreach (var remaining in eligible)
        {
            if (!ordered.Contains(remaining, StringComparer.Ordinal))
                ordered.Add(remaining);
        }
        return [.. ordered];
    }

    public static TransportMessage Render(Content content, ChannelCapabilities capabilities,
        IReadOnlyList<Button> buttons, IReadOnlyList<Media> files, string priority = "normal")
    {
        var text = content.Body.Length > 0 ? content.Body :
            content.Html is { } html ? Wire.PlainHtml(html) : content.Markdown ?? "";
        if (content.Url is { } url) text = $"{text}\n\n{url}";
        if (!capabilities.InlineButtons)
            text = string.Join('\n', new[] { text }.Concat(buttons.Where(b => b.Url is not null)
                .Select(b => $"{b.Label}: {b.Url}")));
        var rich = capabilities.Html ? content.Html : null;
        if (rich is not null)
        {
            if (content.Url is { } link) rich += $"<p><a href=\"{WebUtility.HtmlEncode(link)}\">Open</a></p>";
            foreach (var button in buttons.Where(b => b.Url is not null))
                rich += $"<p><a href=\"{WebUtility.HtmlEncode(button.Url)}\">{WebUtility.HtmlEncode(button.Label)}</a></p>";
        }
        return new(content.Title, text, rich, capabilities.Markdown ? content.Markdown : null,
            capabilities.InlineButtons ? buttons : [], capabilities.Attachments ? files : [],
            priority, content.Url);
    }
}

public static class Signatures
{
    public static string Digest(string secret, string payload) =>
        Convert.ToHexStringLower(HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), Encoding.UTF8.GetBytes(payload)));

    public static bool EqualsFixed(string? expected, string? supplied) =>
        !string.IsNullOrEmpty(expected) && supplied is not null &&
        CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(expected), Encoding.UTF8.GetBytes(supplied));

    public static string Sign(string secret, DateTimeOffset now, string body)
    {
        var timestamp = now.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);
        return $"t={timestamp},v1={Digest(secret, $"{timestamp}.{body}")}";
    }

    public static bool Verify(IEnumerable<string> secrets, DateTimeOffset now, string body, string? header)
    {
        var parts = header?.Split(',');
        if (parts is not { Length: 2 } || !parts[0].StartsWith("t=", StringComparison.Ordinal) ||
            !parts[1].StartsWith("v1=", StringComparison.Ordinal) ||
            !long.TryParse(parts[0].AsSpan(2), NumberStyles.None, CultureInfo.InvariantCulture, out var stamp))
            return false;
        var current = now.ToUnixTimeSeconds();
        return stamp >= current - 300 && stamp <= current + 300 &&
            secrets.Any(secret => EqualsFixed(Sign(secret, DateTimeOffset.FromUnixTimeSeconds(stamp), body), header));
    }
}
