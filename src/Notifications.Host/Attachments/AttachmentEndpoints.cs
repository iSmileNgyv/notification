using Notifications.Host.Persistence;

namespace Notifications.Host.Attachments;

internal static class AttachmentEndpoints
{
    public static void MapAttachments(this RouteGroupBuilder api)
    {
        api.MapPost("/attachments", async (HttpContext context, AttachmentService files, NotificationsDb db, CancellationToken ct) =>
        {
            var system = Identity.System(context);
            if (!context.Request.HasFormContentType) throw ApiProblem.Invalid("multipart_required");
            var form = await context.Request.ReadFormAsync(ct);
            if (form.Files.Count != 1) throw ApiProblem.Invalid("one_file_required");
            var file = form.Files[0];
            var bytes = await AttachmentService.ReadBytesAsync(file.OpenReadStream(), AttachmentService.MaxBytes, ct);
            var media = await files.ValidateAsync(file.FileName, file.ContentType, bytes, AttachmentService.MaxBytes, ct);
            var stored = await files.StoreAsync(system, media, ct);
            db.Files.Add(stored);
            await db.SaveChangesAsync(ct);
            return Results.Created($"/v1/attachments/{stored.Id}", new { attachment_id = stored.Id, stored.Name, stored.Mime, stored.Size });
        }).RequireAuthorization("send");

        api.MapGet("/attachments/{id}", async (string id, long expires, string signature, NotificationsDb db,
            AttachmentService files, TimeProvider clock, HttpContext context, CancellationToken ct) =>
        {
            if (!files.ValidSignature(id, expires, signature)) throw ApiProblem.Missing();
            var record = await db.Files.FindAsync([id], ct);
            if (record is null || record.ExpiresAt <= clock.GetUtcNow()) throw ApiProblem.Missing();
            var media = await files.ReadStoredAsync(record, ct);
            context.Response.Headers.CacheControl = "private, no-store";
            context.Response.Headers.XContentTypeOptions = "nosniff";
            return Results.File(media.Bytes, media.Mime, media.Name);
        }).AllowAnonymous();
    }
}
