using System.Globalization;
using System.Net;
using System.Text.Json;
using Notifications.Core;

namespace Notifications.Host.Transports;

internal sealed class TransportRegistry(IEnumerable<IChannelTransport> transports)
{
    private readonly Dictionary<string, IChannelTransport> entries = transports.ToDictionary(transport => transport.Channel);
    public bool Contains(string channel) => entries.ContainsKey(channel);
    public IChannelTransport Get(string channel) => entries[channel];
}

internal static class TransportHttp
{
    public static SendResult Error(HttpResponseMessage response, string? code = null, TimeSpan? delay = null) =>
        response.StatusCode switch
        {
            HttpStatusCode.Forbidden => new(Code: code ?? "blocked", Blocked: true),
            HttpStatusCode.TooManyRequests => new(Code: "rate_limited", Retryable: true,
                RetryAfter: delay ?? response.Headers.RetryAfter?.Delta ??
                (response.Headers.RetryAfter?.Date is { } date ? date - DateTimeOffset.UtcNow : null)),
            _ => new(Code: code ?? $"provider_{(int)response.StatusCode}",
                Retryable: (int)response.StatusCode >= 500 || response.StatusCode is HttpStatusCode.RequestTimeout)
        };

    public static JsonElement Prop(this JsonElement value, string name) =>
        value.ValueKind == JsonValueKind.Object && value.TryGetProperty(name, out var part) ? part : default;

    public static string? Str(this JsonElement value, string name)
    {
        var part = value.Prop(name);
        return part.ValueKind switch
        {
            JsonValueKind.String => part.GetString(),
            JsonValueKind.Number => part.GetRawText(),
            _ => null
        };
    }

    public static string Format(int value) => value.ToString(CultureInfo.InvariantCulture);
}
