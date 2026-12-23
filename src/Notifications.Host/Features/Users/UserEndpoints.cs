using Microsoft.EntityFrameworkCore;
using Notifications.Core;
using Notifications.Host.Features.Sending;
using Notifications.Host.Persistence;
using Notifications.Host.Transports;

namespace Notifications.Host.Features.Users;

internal sealed record TestRequest(string Channel, string? AccountId);

internal static class UserEndpoints
{
    public static void MapUsers(this RouteGroupBuilder api)
    {
        api.MapGet("/integrations/email/verify/{id}", ShowEmailConfirmation).AllowAnonymous();
        api.MapPost("/integrations/email/verify/{id}", ConfirmEmailAsync).AllowAnonymous();

        var me = api.MapGroup("/me").RequireAuthorization("user");
        me.MapGet("/channels", async (HttpContext context, NotificationsDb db, CancellationToken ct) =>
        {
            var user = Identity.User(context);
            var rows = await db.Bindings.AsNoTracking().Where(row => row.UserId == user && row.Status != "disabled")
                .OrderByDescending(row => row.CreatedAt).ToListAsync(ct);
            return Results.Ok(rows.Select(LinkService.View));
        });
        me.MapPost("/channels", (StartLink input, HttpContext context, LinkService links, CancellationToken ct) =>
            links.StartAsync(Identity.User(context), Identity.Issuer(context), input, ct)).RequireRateLimiting("user-link");
        me.MapPost("/channels/{id}", async (string id, VerifyLink input, HttpContext context, LinkService links, CancellationToken ct) =>
            Results.Ok(LinkService.View(await links.ConfirmAsync(Identity.User(context), id, input.Code, null, null, ct))));
        me.MapDelete("/channels/{id}", async (string id, HttpContext context, LinkService links, CancellationToken ct) =>
        {
            await links.UnlinkAsync(Identity.User(context), id, ct);
            return Results.NoContent();
        });
        me.MapGet("/preferences", async (HttpContext context, NotificationsDb db, CancellationToken ct) =>
        {
            var row = await db.Settings.FindAsync([Identity.User(context)], ct);
            return Results.Ok(row is null ? Preferences.Default : Wire.Read<Preferences>(row.Value));
        });
        me.MapPut("/preferences", PutAsync);
        me.MapGet("/deliveries", async (HttpContext context, NotificationsDb db, TimeProvider clock,
            string? cursor, int? limit, CancellationToken ct) =>
        {
            var user = Identity.User(context);
            var since = clock.GetUtcNow().AddDays(-30);
            return Results.Ok(await SendingEndpoints.DeliveryPageAsync(db.Deliveries.AsNoTracking()
                .Where(row => row.UserId == user && row.StatusAt >= since), cursor, limit, 30, 100, ct));
        });
        me.MapGet("/channel-accounts", (ServiceConfiguration config, TransportRegistry transports) =>
            Results.Ok(config.Accounts.Select(account => new { account.Id, account.Channel, account.OwnerSystem,
                account.Username, capabilities = transports.Get(account.Channel).Capabilities })));
        me.MapPost("/test", async (TestRequest input, HttpContext context, NotificationsDb db, QueueWriter queue,
            LinkService links, CancellationToken ct) =>
        {
            var user = Identity.User(context);
            var binding = await db.Bindings.AsNoTracking().Where(row => row.UserId == user && row.Status == "active" &&
                row.Channel == input.Channel && (input.AccountId == null || row.AccountId == input.AccountId))
                .OrderByDescending(row => row.CreatedAt).FirstOrDefaultAsync(ct);
            if (binding?.Address is null) throw ApiProblem.Invalid("channel_not_linked");
            var locale = await links.LocaleAsync(user, ct);
            var text = locale switch { "en" => "Test notification", "ru" => "Проверочное уведомление", _ => "Test bildirişi" };
            queue.Add("direct", null, new DirectSend(binding.AccountId, binding.Address, "", text, binding.Id));
            await queue.CommitAsync(ct);
            return Results.Accepted();
        }).RequireRateLimiting("user-test");
    }

    private static IResult ShowEmailConfirmation(string id, string code, HttpContext http, ServiceConfiguration config)
    {
        if (id is not { Length: 31 } || code is not { Length: 32 } || !code.All(Uri.IsHexDigit))
            throw ApiProblem.Missing();
        http.Response.Headers.CacheControl = "no-store";
        http.Response.Headers.ContentSecurityPolicy = "default-src 'none'; form-action 'self'; frame-ancestors 'none'";
        http.Response.Headers["Referrer-Policy"] = "no-referrer";
        var safeAction = System.Net.WebUtility.HtmlEncode($"{config.PublicPath}/v1/integrations/email/verify/{id}");
        return Results.Content($"""
            <!doctype html><html lang="en"><meta charset="utf-8"><title>Confirm email</title>
            <form method="post" action="{safeAction}">
            <input type="hidden" name="code" value="{code}"><button>Confirm email</button>
            </form></html>
            """, "text/html");
    }

    private static async Task<IResult> ConfirmEmailAsync(string id, HttpContext http, NotificationsDb db,
        ServiceConfiguration config, LinkService links, CancellationToken ct)
    {
        if (!http.Request.HasFormContentType || http.Request.ContentLength > 1024) throw ApiProblem.Missing();
        var row = await db.Bindings.AsNoTracking().SingleOrDefaultAsync(binding => binding.Id == id && binding.Channel == "email", ct);
        if (row is null || config.Account(row.AccountId) is not { } account) throw ApiProblem.Missing();
        var form = await http.Request.ReadFormAsync(ct);
        await links.ConfirmAsync(null, id, form["code"].ToString(), account, null, ct);
        return Results.Content("Email confirmed.", "text/plain");
    }

    internal static async Task SaveAsync(NotificationsDb db, string user, Preferences value, CancellationToken ct)
    {
        var row = await db.Settings.FindAsync([user], ct);
        if (row is null)
        {
            row = new UserSettings { UserId = user };
            db.Settings.Add(row);
        }
        row.Value = Wire.Write(value);
        await db.SaveChangesAsync(ct);
    }

    private static async Task<IResult> PutAsync(Preferences input, HttpContext context, NotificationsDb db,
        DatabaseLocks locks, TransportRegistry registry, CancellationToken ct)
    {
        if (input.Locale is not null && !Wire.Locale(input.Locale) ||
            input.QuietHours is null || !DeliveryPolicy.Valid(input.QuietHours) || input.Events is null ||
            input.Events.Count > 100 || input.Events.Any(system => !Identity.SystemCode().IsMatch(system.Key) ||
                system.Value is null || system.Value.Count > 100 || system.Value.Any(evt => !Wire.Key().IsMatch(evt.Key) ||
                    evt.Value is null || evt.Value.Keys.Any(channel => !registry.Contains(channel)))) ||
            input.ChannelOrder is { Length: > 16 } ||
            input.ChannelOrder is not null && (input.ChannelOrder.Any(channel => channel is null || !registry.Contains(channel)) ||
                input.ChannelOrder.Distinct(StringComparer.Ordinal).Count() != input.ChannelOrder.Length) ||
            input.DeliveryMode is not null && !Wire.DeliveryMode(input.DeliveryMode) ||
            input.SystemDeliveryModes is { Count: > 100 } ||
            input.SystemDeliveryModes is not null && input.SystemDeliveryModes.Any(pair =>
                !Identity.SystemCode().IsMatch(pair.Key) || !Wire.DeliveryMode(pair.Value)) ||
            input.EventDeliveryModes is { Count: > 100 } ||
            input.EventDeliveryModes is not null && input.EventDeliveryModes.Any(system =>
                !Identity.SystemCode().IsMatch(system.Key) || system.Value is null || system.Value.Count > 100 ||
                system.Value.Any(evt => !Wire.Key().IsMatch(evt.Key) || !Wire.DeliveryMode(evt.Value))))
            throw ApiProblem.Invalid("invalid_preferences");
        var user = Identity.User(context);
        await using var lease = await locks.AcquireAsync($"settings:{user}", ct);
        await SaveAsync(db, user, input, ct);
        return Results.Ok(input);
    }
}
