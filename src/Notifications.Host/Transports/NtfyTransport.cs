using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Notifications.Core;

namespace Notifications.Host.Transports;

internal sealed record NtfySubscriber(string Username, string ReadToken);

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

    public async Task<NtfySubscriber> ProvisionSubscriberAsync(ChannelAccount account, string topic, CancellationToken ct)
    {
        var credentials = configuration.Credentials(account);
        var url = credentials["Url"] ?? account.Address;
        var adminToken = credentials["AdminToken"] ?? credentials["Token"];
        if (string.IsNullOrWhiteSpace(url) || string.IsNullOrWhiteSpace(adminToken))
            throw ApiProblem.Invalid("ntfy_unconfigured");

        using var client = clients.CreateClient("provider");
        return await ProvisionSubscriberAsync(client, url, adminToken, topic, ct);
    }

    public async Task RevokeSubscriberAsync(ChannelAccount account, string username, CancellationToken ct)
    {
        var credentials = configuration.Credentials(account);
        var url = credentials["Url"] ?? account.Address;
        var adminToken = credentials["AdminToken"] ?? credentials["Token"];
        if (string.IsNullOrWhiteSpace(url) || string.IsNullOrWhiteSpace(adminToken) || string.IsNullOrWhiteSpace(username))
            return;

        try
        {
            using var client = clients.CreateClient("provider");
            using var request = new HttpRequestMessage(HttpMethod.Delete, $"{url.TrimEnd('/')}/v1/users");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", adminToken);
            request.Content = JsonContent.Create(new { username }, options: Wire.Json);
            using var response = await client.SendAsync(request, ct);
        }
        catch (Exception error) when (!ct.IsCancellationRequested && error is HttpRequestException or IOException or OperationCanceledException)
        {
            // Best-effort cleanup; user unlink should still succeed.
        }
    }

    internal static async Task<NtfySubscriber> ProvisionSubscriberAsync(HttpClient client, string url, string adminToken,
        string topic, CancellationToken ct)
    {
        var baseUrl = url.TrimEnd('/');
        var username = $"sub_{topic[4..20]}";
        var password = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));

        using (var create = new HttpRequestMessage(HttpMethod.Put, $"{baseUrl}/v1/users"))
        {
            create.Headers.Authorization = new AuthenticationHeaderValue("Bearer", adminToken);
            create.Content = JsonContent.Create(new { username, password }, options: Wire.Json);
            using var reply = await client.SendAsync(create, ct);
            if (!reply.IsSuccessStatusCode) throw new ApiProblem(502, "ntfy_provision_failed");
        }

        using (var access = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/v1/users/access"))
        {
            access.Headers.Authorization = new AuthenticationHeaderValue("Bearer", adminToken);
            access.Content = JsonContent.Create(new { username, topic, permission = "ro" }, options: Wire.Json);
            using var reply = await client.SendAsync(access, ct);
            if (!reply.IsSuccessStatusCode) throw new ApiProblem(502, "ntfy_provision_failed");
        }

        using var tokenReq = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/v1/account/token");
        var basic = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{username}:{password}"));
        tokenReq.Headers.Authorization = new AuthenticationHeaderValue("Basic", basic);
        tokenReq.Content = JsonContent.Create(new { label = "iso-notify-read" }, options: Wire.Json);
        using var tokenReply = await client.SendAsync(tokenReq, ct);
        if (!tokenReply.IsSuccessStatusCode) throw new ApiProblem(502, "ntfy_provision_failed");

        var body = await tokenReply.Content.ReadFromJsonAsync<JsonElement>(ct);
        var readToken = body.Str("token");
        if (string.IsNullOrWhiteSpace(readToken)) throw new ApiProblem(502, "ntfy_provision_failed");
        return new(username, readToken);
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
