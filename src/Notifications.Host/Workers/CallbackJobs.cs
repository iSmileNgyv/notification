using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Notifications.Core;
using Notifications.Host.Attachments;
using Notifications.Host.Features.Inbound;
using Notifications.Host.Features.Registry;
using Notifications.Host.Features.Sending;
using Notifications.Host.Features.Users;
using Notifications.Host.Persistence;

namespace Notifications.Host.Workers;

internal sealed class CallbackJobs(NotificationsDb db, QueueWriter queue, ServiceConfiguration config,
    IDataProtectionProvider protection, IHttpClientFactory clients, TimeProvider clock, AttachmentService files)
{
    public async Task PostAsync(Job job, CallbackWork work, CancellationToken ct)
    {
        var callback = work.Callback;
        var registration = await db.Systems.FindAsync([callback.System], ct);
        if (registration is null) return;
        if (callback.Kind == "action" && await db.Notices.FindAsync([callback.NotificationId], ct) is { } notice &&
            (notice.Cancelled || notice.ExpiresAt <= clock.GetUtcNow()))
        {
            QueueReply(work, new(null, InboundService.Phrase(callback.Actor.Locale, "stale"), true, null));
            return;
        }

        if (work.FileIds.Length > 0)
        {
            var now = clock.GetUtcNow();
            var records = await db.Files.Where(file => file.System == callback.System && work.FileIds.Contains(file.Id) &&
                file.ExpiresAt > now).ToListAsync(ct);
            callback = callback with { Attachments = records.Select(record =>
                new OwnerFile(record.Id, record.Name, record.Mime, record.Size, files.SignedUrl(record))).ToArray() };
        }
        var url = config.AllowedUrl(work.Url ?? registration.CallbackUrl, "CallbackOrigins", callback.System);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(3));
        using var response = await SendAsync(registration, url, callback.CallbackId, work.DeliveryId ?? callback.CallbackId,
            Wire.Write(callback), timeout.Token);
        if ((int)response.StatusCode >= 500 || (int)response.StatusCode is 408 or 429)
            throw new HttpRequestException("Owner callback unavailable.");
        if ((int)response.StatusCode == 409)
        {
            QueueReply(work, new(null, InboundService.Phrase(callback.Actor.Locale, "stale"), true, null));
            return;
        }
        if (!response.IsSuccessStatusCode)
        {
            job.State = "dead";
            job.Error = $"callback_{(int)response.StatusCode}";
            QueueReply(work, new(InboundService.Phrase(callback.Actor.Locale, "failed"), null, false, null));
            return;
        }
        if ((int)response.StatusCode == 202) return;
        var bytes = await AttachmentService.ReadBytesAsync(await response.Content.ReadAsStreamAsync(timeout.Token), 8192, timeout.Token);
        if (bytes.Length == 0) return;
        PatchMessage reply;
        try { reply = Wire.Read<PatchMessage>(System.Text.Encoding.UTF8.GetString(bytes)); }
        catch (System.Text.Json.JsonException) { return; }
        QueueReply(work, reply);
        if (reply.AwaitingText is { TtlSeconds: > 0 and <= 3600 } awaiting &&
            awaiting.CorrelationId is not { Length: > 128 } && work.AccountId is { } id && work.Address is { } address)
        {
            var state = await db.Conversations.FindAsync([id, address], ct);
            if (state is null)
            {
                state = new Conversation { AccountId = id, Address = address };
                db.Conversations.Add(state);
            }
            state.System = callback.System;
            state.CorrelationId = awaiting.CorrelationId ?? callback.CorrelationId;
            state.ExpiresAt = clock.GetUtcNow().AddSeconds(awaiting.TtlSeconds);
        }
    }

    public async Task StatusAsync(Job job, StatusWork report, CancellationToken ct)
    {
        var registration = await db.Systems.FindAsync([report.System], ct);
        if (registration?.StatusWebhookUrl is not { } target) return;
        var uri = config.AllowedUrl(target, "CallbackOrigins", report.System);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(3));
        using var response = await SendAsync(registration, uri, report.Id, report.DeliveryId, Wire.Write(report), timeout.Token);
        if ((int)response.StatusCode >= 500 || (int)response.StatusCode is 408 or 429)
            throw new HttpRequestException("Status callback unavailable.");
        if (!response.IsSuccessStatusCode) { job.State = "dead"; job.Error = $"status_{(int)response.StatusCode}"; }
    }

    public Task AlertAsync(Job job, string plain, CancellationToken ct)
    {
        job.Error = "callback_dead";
        if (job.Kind == "callback")
        {
            var work = Wire.Read<CallbackWork>(plain);
            QueueReply(work, new(InboundService.Phrase(work.Callback.Actor.Locale, "failed"), null, false, null));
        }
        return Task.CompletedTask;
    }

    private void QueueReply(CallbackWork work, PatchMessage reply)
    {
        var message = reply.UpdateMessage is { Length: <= 1000 } text ? Wire.Redact(text) : null;
        var toast = reply.Toast is { Length: <= 200 } note ? Wire.Redact(note) : null;
        if (work.Callback.NotificationId is { } notice && (message is not null || reply.RemoveActions))
            queue.Add("patch", notice, reply with { UpdateMessage = message });
        if (work.AccountId is { } account && work.Address is { } address &&
            (toast ?? (work.Callback.NotificationId is null ? message : null)) is { Length: > 0 } response)
            queue.Add("direct", null, new DirectSend(account, address, "", response));
    }

    private async Task<HttpResponseMessage> SendAsync(Registration system, Uri uri, string callbackId, string deliveryId,
        string body, CancellationToken ct)
    {
        var protector = protection.CreateProtector("notifications.callback-secret", system.System);
        var secrets = Wire.Read<CallbackSecrets>(protector.Unprotect(system.Secret));
        using var client = clients.CreateClient("trusted");
        using var request = new HttpRequestMessage(HttpMethod.Post, uri)
        {
            Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json")
        };
        request.Headers.Add("X-Notify-Signature", Signatures.Sign(secrets.Current, clock.GetUtcNow(), body));
        request.Headers.Add("Idempotency-Key", callbackId);
        request.Headers.Add("X-Notify-Delivery-Id", deliveryId);
        return await client.SendAsync(request, ct);
    }
}
