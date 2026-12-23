using System.Net.Http.Headers;
using System.Text.Json;
using Notifications.Core;

namespace Notifications.Host.Transports;

internal sealed class NtfyTransport(IHttpClientFactory clients, ServiceConfiguration configuration) : IChannelTransport
{
    internal const int MaxActions = 3;

    public string Channel => "ntfy";
    public ChannelCapabilities Capabilities { get; } = new(true, true, false, false, true, 0, 0);

    public async Task<SendResult> SendAsync(ChannelAccount account, string address, string deliveryId,
        TransportMessage message, CancellationToken ct)
    {
        var credentials = configuration.Credentials(account);
        using var client = clients.CreateClient("provider");
        return await SendNtfyAsync(client, credentials["Url"] ?? account.Address, credentials["Token"],
            address, message, ct);
    }

    internal static async Task<SendResult> SendNtfyAsync(HttpClient client, string? url, string? token, string topic,
        TransportMessage message, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(url) || string.IsNullOrWhiteSpace(token) || string.IsNullOrWhiteSpace(topic))
            return new(Code: "ntfy_unconfigured");

        var actions = message.Buttons.Take(MaxActions)
            .Select(BuildAction)
            .Where(action => action is not null)
            .ToArray();

        var bodyText = message.Markdown ?? message.Text;
        var payload = new Dictionary<string, object?>
        {
            ["topic"] = topic,
            ["title"] = message.Title.Length == 0 ? null : message.Title,
            ["message"] = bodyText.Length == 0 ? "…" : bodyText,
            ["markdown"] = message.Markdown is not null ? true : null,
            ["priority"] = MapPriority(message.Priority),
            ["click"] = message.ClickUrl,
            ["actions"] = actions.Length > 0 ? actions : null
        };

        using var request = new HttpRequestMessage(HttpMethod.Post, url.TrimEnd('/'));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        request.Content = JsonContent.Create(payload, options: Wire.Json);

        using var response = await client.SendAsync(request, ct);
        if (!response.IsSuccessStatusCode)
            return TransportHttp.Error(response);

        JsonElement result;
        try { result = await response.Content.ReadFromJsonAsync<JsonElement>(ct); }
        catch (JsonException) { return new(ProviderId: null); }
        return new(ProviderId: result.Str("id"));
    }

    internal static int MapPriority(string priority) => priority switch
    {
        "urgent" => 5,
        "low" => 2,
        _ => 3
    };

    private static object? BuildAction(Button button)
    {
        if (button.Url is not null)
            return new { action = "view", label = button.Label, url = button.Url };
        if (button.Data is not null)
            return new { action = "http", label = button.Label, url = button.Data, method = "POST", clear = true };
        return null;
    }
}
