#pragma warning disable CA1309 // EF translates string.Compare to SQL; ids are ASCII ULIDs
using Microsoft.EntityFrameworkCore;
using Notifications.Core;
using Notifications.Host.Persistence;

namespace Notifications.Host.Features.Sending;

internal static class SendingEndpoints
{
    public static void MapSending(this RouteGroupBuilder api)
    {
        api.MapPost("/notifications", (HttpContext context, AcceptanceService service, bool? dry_run, CancellationToken ct) =>
            service.AcceptAsync(context, false, dry_run == true, ct)).RequireAuthorization("send");
        api.MapPost("/notifications:batch", (HttpContext context, AcceptanceService service, CancellationToken ct) =>
            service.AcceptAsync(context, true, false, ct)).RequireAuthorization("send");
        api.MapGet("/notifications/search", SearchAsync).RequireAuthorization("read");
        api.MapGet("/notifications", SearchAsync).RequireAuthorization("read");
        api.MapGet("/notifications/{id}", async (string id, HttpContext context, NotificationsDb db, CancellationToken ct) =>
        {
            var row = await FindAsync(db, context, id, ct);
            return Results.Ok((await ViewsAsync(db, [row], ct)).Single());
        }).RequireAuthorization("read");
        api.MapDelete("/notifications/{id}", CancelAsync).RequireAuthorization("send");
        api.MapPatch("/notifications/{id}/message", async (string id, HttpContext context, PatchMessage patch,
            NotificationsDb db, QueueWriter writer, CancellationToken ct) =>
        {
            var row = await FindAsync(db, context, id, ct);
            if (patch.UpdateMessage is { Length: > 1000 } || patch.Toast is { Length: > 200 })
                throw ApiProblem.Invalid("invalid_message_patch");
            writer.Add("patch", row.Id, patch);
            await writer.CommitAsync(ct);
            return Results.Accepted();
        }).RequireAuthorization("send");
        api.MapGet("/dead-letters", async (HttpContext context, NotificationsDb db, string? cursor, int? limit, CancellationToken ct) =>
        {
            var system = Identity.System(context);
            var query = db.Deliveries.AsNoTracking().Where(row => row.System == system && row.Status == "dead");
            return Results.Ok(await DeliveryPageAsync(query, cursor, limit, 50, 200, ct));
        }).RequireAuthorization("read");
        api.MapPost("/deliveries/{id}:retry", RetryAsync).RequireAuthorization("admin");
    }

    private static async Task<IResult> SearchAsync(HttpContext context, NotificationsDb db, string? recipient,
        string? status, DateTimeOffset? since, string? cursor, int? limit, CancellationToken ct)
    {
        var system = Identity.System(context);
        var size = Math.Clamp(limit ?? 50, 1, 200);
        var rows = await db.Notices.AsNoTracking().Where(row => row.System == system &&
            (recipient == null || row.UserId == recipient) && (since == null || row.CreatedAt >= since.Value.ToUniversalTime()) &&
            (cursor == null || string.Compare(row.Id, cursor) < 0) &&
            (status == null || db.Deliveries.Any(d => d.NotificationId == row.Id && d.Status == status)))
            .OrderByDescending(row => row.Id).Take(size + 1).ToListAsync(ct);
        return Results.Ok(new { items = await ViewsAsync(db, [.. rows.Take(size)], ct),
            next_cursor = rows.Count > size ? rows[size - 1].Id : null });
    }

    private static async Task<IResult> CancelAsync(string id, HttpContext context, NotificationsDb db,
        DatabaseLocks locks, TimeProvider clock, CancellationToken ct)
    {
        await using var lease = await locks.AcquireAsync($"notice:{id}", ct);
        var row = await FindAsync(db, context, id, ct);
        var deliveries = await db.Deliveries.Where(delivery => delivery.NotificationId == id).ToListAsync(ct);
        if (deliveries.Any(delivery => delivery.Status is "sending" or "sent" or "delivered" or "read"))
            throw new ApiProblem(409, "already_sent");
        row.Cancelled = true;
        foreach (var delivery in deliveries.Where(delivery => delivery.Status == "queued"))
        {
            delivery.Status = "cancelled";
            delivery.NextAttemptAt = null;
            delivery.StatusAt = clock.GetUtcNow();
        }
        await db.SaveChangesAsync(ct);
        return Results.NoContent();
    }

    private static async Task<IResult> RetryAsync(string id, HttpContext context, NotificationsDb db,
        QueueWriter queue, TimeProvider clock, DatabaseLocks locks, CancellationToken ct)
    {
        var system = Identity.System(context);
        var notice = await db.Deliveries.AsNoTracking().Where(row => row.Id == id && row.System == system)
            .Select(row => row.NotificationId).SingleOrDefaultAsync(ct) ?? throw ApiProblem.Missing();
        await using var lease = await locks.AcquireAsync($"notice:{notice}", ct);
        var delivery = await db.Deliveries.FindAsync([id], ct) ?? throw ApiProblem.Missing();
        if (delivery.Status is not ("dead" or "failed")) throw new ApiProblem(409, "cannot_retry");
        delivery.Status = "queued";
        delivery.LastErrorCode = null;
        delivery.Attempts = 0;
        delivery.Generation++;
        delivery.StartedAt = null;
        delivery.NextAttemptAt = clock.GetUtcNow();
        delivery.StatusAt = delivery.NextAttemptAt.Value;
        queue.Add("deliver", notice, delivery.Id);
        await queue.CommitAsync(ct);
        return Results.Accepted();
    }

    internal static async Task<object> DeliveryPageAsync(IQueryable<Delivery> query, string? cursor, int? limit,
        int defaultSize, int maximum, CancellationToken ct)
    {
        var size = Math.Clamp(limit ?? defaultSize, 1, maximum);
        var rows = await query.Where(row => cursor == null || string.Compare(row.Id, cursor) < 0)
            .OrderByDescending(row => row.Id).Take(size + 1).ToListAsync(ct);
        return new { items = rows.Take(size).Select(View).ToArray(), next_cursor = rows.Count > size ? rows[size - 1].Id : null };
    }

    internal static object View(Delivery row) => new
    {
        delivery_id = row.Id, row.NotificationId, row.Channel, row.Status, row.Attempts,
        row.NextAttemptAt, row.LastErrorCode, row.StatusAt
    };

    private static async Task<Notice> FindAsync(NotificationsDb db, HttpContext context, string id, CancellationToken ct)
    {
        var system = Identity.System(context);
        return await db.Notices.SingleOrDefaultAsync(row => row.System == system && row.Id == id, ct) ?? throw ApiProblem.Missing();
    }

    private static async Task<object[]> ViewsAsync(NotificationsDb db, Notice[] rows, CancellationToken ct)
    {
        var ids = rows.Select(row => row.Id).ToArray();
        var deliveries = await db.Deliveries.AsNoTracking().Where(row => ids.Contains(row.NotificationId))
            .OrderBy(row => row.Order).ToListAsync(ct);
        var byId = deliveries.ToLookup(row => row.NotificationId);
        return rows.Select(row => (object)new
        {
            notification_id = row.Id, row.Event, recipient = new Recipient(row.UserId, row.TenantId),
            row.CreatedAt, row.CorrelationId, deliveries = byId[row.Id].Select(View).ToArray()
        }).ToArray();
    }
}
