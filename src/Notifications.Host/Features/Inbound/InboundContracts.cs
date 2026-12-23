using System.Globalization;
using System.Text.Json;
using Notifications.Core;
using Notifications.Host.Persistence;

namespace Notifications.Host.Features.Inbound;

internal sealed record InboundWork(string AccountId, InboundUpdate Update);
internal sealed record OwnerActor(string UserId, string? TenantId, string Locale, string? Issuer = null);
internal sealed record OwnerAction(string Id, JsonElement? Payload, bool Confirmed);
internal sealed record OwnerCommand(string Name, string Args);
internal sealed record OwnerLink(string BindingId, string Status);
internal sealed record OwnerFile(string Id, string Name, string Mime, int Size, string DownloadUrl);
internal sealed record OwnerCallback(int SchemaVersion, string CallbackId, string Kind, string System,
    DateTimeOffset OccurredAt, string Channel, OwnerActor Actor, string? NotificationId = null,
    string? CorrelationId = null, OwnerAction? Action = null, OwnerCommand? Command = null, string? Text = null,
    OwnerFile[]? Attachments = null, OwnerLink? Link = null);
internal sealed record CallbackWork(OwnerCallback Callback, string? Url, string? AccountId, string? Address,
    string? ProviderId, string[] FileIds, string? DeliveryId = null);
internal sealed record StatusWork(string System, string Id, string NotificationId, string DeliveryId, string Channel,
    string Status, int Attempts, string? LastErrorCode, DateTimeOffset OccurredAt);

internal static class ActionTokens
{
    public static string Create(string key, Notice notice, string account, int index, bool confirmed)
    {
        var prefix = FormattableString.Invariant($"{notice.Id[4..]}.{index}.{(confirmed ? 1 : 0)}");
        var signature = Signatures.Digest(key, FormattableString.Invariant(
            $"action:{prefix}:{notice.UserId}:{account}:{notice.ExpiresAt?.ToUnixTimeSeconds()}"));
        return $"{prefix}.{signature[..32]}";
    }

    public static (string Id, int Index, bool Confirmed)? Parse(string value)
    {
        var parts = value.Split('.');
        if (parts.Length != 4 || parts[0].Length != 26 || parts[3].Length != 32 ||
            !int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var index) ||
            index is < 0 or > 5 || parts[2] is not ("0" or "1"))
            return null;
        return ($"ntf_{parts[0]}", index, parts[2] == "1");
    }

    public static string CreateWeb(string key, Notice notice, Delivery delivery, Binding binding, string actionId,
        int index, bool confirmed)
    {
        var prefix = FormattableString.Invariant($"{notice.Id[4..]}.{delivery.Id[4..]}.{index}.{(confirmed ? 1 : 0)}");
        var signature = Signatures.Digest(key, FormattableString.Invariant(
            $"web-action:{prefix}:{actionId}:{notice.UserId}:{binding.Issuer ?? ""}:{delivery.AccountId}:{notice.ExpiresAt?.ToUnixTimeSeconds()}"));
        return $"{prefix}.{signature}";
    }

    public static (string NoticeId, string DeliveryId, int Index, bool Confirmed)? ParseWeb(string value)
    {
        var parts = value.Split('.');
        if (parts.Length != 5 || parts[0].Length != 26 || parts[1].Length != 26 || parts[4].Length != 64 ||
            !int.TryParse(parts[2], NumberStyles.None, CultureInfo.InvariantCulture, out var index) ||
            index is < 0 or > 5 || parts[3] is not ("0" or "1"))
            return null;
        return ($"ntf_{parts[0]}", $"dlv_{parts[1]}", index, parts[3] == "1");
    }
}
