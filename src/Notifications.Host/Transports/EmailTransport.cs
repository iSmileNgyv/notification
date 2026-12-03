using System.Net;
using System.Net.Http.Headers;
using System.Net.Mail;
using System.Net.Mime;
using System.Text.Json;
using Notifications.Core;

namespace Notifications.Host.Transports;

internal sealed class EmailTransport(IHttpClientFactory clients, ServiceConfiguration configuration) : IChannelTransport
{
    public string Channel => "email";
    public ChannelCapabilities Capabilities { get; } = new(true, false, true, true, false, 15 * 1024 * 1024, 18 * 1024 * 1024);

    public async Task<SendResult> SendAsync(ChannelAccount account, string address, string deliveryId,
        TransportMessage message, CancellationToken ct)
    {
        var credentials = configuration.Credentials(account);
        if (account.Address is not { } from) return new(Code: "sender_unconfigured");
        if (credentials["Mode"] == "smtp")
            return await SendSmtpAsync(credentials, from, address, deliveryId, message, ct);

        if (credentials["Token"] is not { } token) return new(Code: "resend_unconfigured");
        using var client = clients.CreateClient("provider");
        using var request = new HttpRequestMessage(HttpMethod.Post, "https://api.resend.com/emails");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        request.Headers.Add("Idempotency-Key", deliveryId);
        request.Content = JsonContent.Create(new
        {
            from, to = new[] { address }, subject = message.Title.Length == 0 ? "Notification" : message.Title,
            text = message.Text, html = message.Html,
            attachments = message.Attachments.Select(file => new { filename = file.Name, content = Convert.ToBase64String(file.Bytes),
                content_type = file.Mime })
        }, options: Wire.Json);
        using var response = await client.SendAsync(request, ct);
        if (!response.IsSuccessStatusCode) return TransportHttp.Error(response);
        var result = await response.Content.ReadFromJsonAsync<JsonElement>(ct);
        return new(ProviderId: result.Str("id"));
    }

    private static async Task<SendResult> SendSmtpAsync(IConfiguration credentials, string from, string address,
        string deliveryId, TransportMessage message, CancellationToken ct)
    {
        if (credentials["Host"] is not { } host) return new(Code: "smtp_unconfigured");
        using var smtp = new SmtpClient(host, credentials.GetValue("Port", 587))
        {
            EnableSsl = true,
            Credentials = credentials["Username"] is { } username
                ? new NetworkCredential(username, credentials["Password"]) : null
        };
        using var mail = new MailMessage(from, address, message.Title, message.Text);
        mail.Headers.Add("Message-ID", $"<{deliveryId}@{mail.From!.Host}>");
        if (message.Html is { } html)
        {
            mail.AlternateViews.Add(AlternateView.CreateAlternateViewFromString(message.Text, null, MediaTypeNames.Text.Plain));
            mail.AlternateViews.Add(AlternateView.CreateAlternateViewFromString(html, null, MediaTypeNames.Text.Html));
        }
        foreach (var file in message.Attachments)
            mail.Attachments.Add(new Attachment(new MemoryStream(file.Bytes, writable: false), file.Name, file.Mime));
        try { await smtp.SendMailAsync(mail, ct); }
        catch (SmtpException exception)
        {
            return new(Code: $"smtp_{(int)exception.StatusCode}",
                Retryable: (int)exception.StatusCode < 500);
        }
        return new(ProviderId: deliveryId);
    }

    public async Task<JsonElement> ReceiveAsync(ChannelAccount account, string emailId, string? attachment, CancellationToken ct)
    {
        using var client = clients.CreateClient("provider");
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", configuration.Credentials(account)["Token"]);
        var url = $"https://api.resend.com/emails/receiving/{Uri.EscapeDataString(emailId)}";
        if (attachment is not null) url += $"/attachments/{Uri.EscapeDataString(attachment)}";
        using var response = await client.GetAsync(url, ct);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<JsonElement>(ct);
    }
}
