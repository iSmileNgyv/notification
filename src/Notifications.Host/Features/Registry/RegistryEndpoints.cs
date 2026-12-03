using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Notifications.Core;
using Notifications.Host.Persistence;
using Notifications.Host.Transports;

namespace Notifications.Host.Features.Registry;

internal sealed record SystemRegistration(string CallbackUrl, string? StatusWebhookUrl, string CallbackSecret);
internal sealed record CallbackSecrets(string Current, string? Previous);

internal static class RegistryEndpoints
{
    internal static readonly string[] Reserved = ["start", "unlink", "help", "channels", "mute", "settings", "tenant"];

    public static void MapRegistry(this RouteGroupBuilder api)
    {
        api.MapPut("/systems/{system}", RegisterAsync).RequireAuthorization("admin");
        api.MapPut("/systems/{system}/events", PutEventsAsync).RequireAuthorization("admin");
        api.MapPut("/systems/{system}/commands", PutCommandsAsync).RequireAuthorization("admin");
        api.MapPut("/templates/{system}/{key}/{locale}", PutTemplateAsync).RequireAuthorization("admin");
        api.MapGet("/templates/{system}/{key}/{locale}", async (string system, string key, string locale,
            HttpContext context, NotificationsDb db, CancellationToken ct) =>
        {
            Identity.System(context, system);
            var row = await Latest(db, system, key, locale).FirstOrDefaultAsync(ct) ?? throw ApiProblem.Missing();
            return Results.Ok(Wire.Read<TemplateDefinition>(row.Definition));
        }).RequireAuthorization("read");
        api.MapGet("/channel-accounts", (HttpContext context, ServiceConfiguration cfg, TransportRegistry registry) =>
            Results.Ok(cfg.Accounts.Where(account => account.Serves(Identity.System(context)))
                .Select(account => new { account.Id, account.Channel, account.OwnerSystem, account.Username,
                    capabilities = registry.Get(account.Channel).Capabilities }))).RequireAuthorization("read");
    }

    private static async Task<IResult> RegisterAsync(string system, SystemRegistration input, HttpContext context,
        ServiceConfiguration config, NotificationsDb db, DatabaseLocks locks, IDataProtectionProvider protection, CancellationToken ct)
    {
        Identity.System(context, system);
        if (input.CallbackUrl is null || input.CallbackSecret is not { Length: >= 32 and <= 512 })
            throw ApiProblem.Invalid("invalid_registration");
        config.AllowedUrl(input.CallbackUrl, "CallbackOrigins", system);
        if (input.StatusWebhookUrl is not null) config.AllowedUrl(input.StatusWebhookUrl, "CallbackOrigins", system);
        await using var lease = await locks.AcquireAsync($"registration:{system}", ct);
        var protector = protection.CreateProtector("notifications.callback-secret", system);
        var row = await db.Systems.FindAsync([system], ct);
        CallbackSecrets? previous = null;
        if (row is null)
        {
            row = new Registration { System = system };
            db.Systems.Add(row);
        }
        else
            previous = Wire.Read<CallbackSecrets>(protector.Unprotect(row.Secret));
        var retiring = previous?.Current == input.CallbackSecret ? previous.Previous : previous?.Current;
        row.Secret = protector.Protect(Wire.Write(new CallbackSecrets(input.CallbackSecret, retiring)));
        row.CallbackUrl = input.CallbackUrl;
        row.StatusWebhookUrl = input.StatusWebhookUrl;
        await db.SaveChangesAsync(ct);
        return Results.NoContent();
    }

    private static async Task<IResult> PutEventsAsync(string system, EventDefinition[] events, HttpContext context,
        NotificationsDb db, TransportRegistry transports, DatabaseLocks locks, CancellationToken ct)
    {
        Identity.System(context, system);
        if (events.Length > 100 || events.Any(item => item?.Key is null || !Wire.Key().IsMatch(item.Key) ||
            !Wire.Priority(item.Priority) || item.DefaultChannels is null ||
            item.DefaultChannels.Any(channel => channel is null || !transports.Contains(channel))) ||
            events.Select(item => item.Key).Distinct(StringComparer.Ordinal).Count() != events.Length)
            throw ApiProblem.Invalid("invalid_events");
        await using var lease = await locks.AcquireAsync($"events:{system}", ct);
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        await db.Events.Where(item => item.System == system).ExecuteDeleteAsync(ct);
        db.Events.AddRange(events.Select(item => new RegisteredEvent(system, item.Key, Wire.Write(item))));
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return Results.NoContent();
    }

    private static async Task<IResult> PutCommandsAsync(string system, CommandDefinition[] commands, HttpContext context,
        NotificationsDb db, DatabaseLocks locks, CancellationToken ct)
    {
        Identity.System(context, system);
        if (commands.Length > 100 || commands.Any(item => item?.Name is null || !Wire.Command().IsMatch(item.Name) ||
            item.Description?.GetValueOrDefault("az") is not { Length: > 0 and <= 256 }) ||
            commands.Select(item => item.Name).Distinct(StringComparer.Ordinal).Count() != commands.Length)
            throw ApiProblem.Invalid("invalid_commands");
        await using var lease = await locks.AcquireAsync("commands", ct);
        var names = commands.Select(item => item.Name).ToArray();
        if (names.Any(Reserved.Contains) || await db.Commands.AnyAsync(item => names.Contains(item.Name) && item.System != system, ct))
            throw new ApiProblem(409, "command_conflict");
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        await db.Commands.Where(item => item.System == system).ExecuteDeleteAsync(ct);
        db.Commands.AddRange(commands.Select(item => new RegisteredCommand(item.Name, system, Wire.Write(item))));
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return Results.NoContent();
    }

    private static async Task<IResult> PutTemplateAsync(string system, string key, string locale, TemplateDefinition input,
        HttpContext context, NotificationsDb db, DatabaseLocks locks, CancellationToken ct)
    {
        Identity.System(context, system);
        if (!Wire.Key().IsMatch(key) || !Wire.Locale(locale) || input.Body is not { Length: <= 3000 } ||
            input.Subject is { Length: > 200 } || input.HtmlBody is { Length: > 12000 } || !Wire.TemplateValid(input) ||
            input.Params?.Distinct(StringComparer.Ordinal).Count() != input.Params?.Length)
            throw ApiProblem.Invalid("invalid_template");
        await using var lease = await locks.AcquireAsync($"template:{system}:{key}:{locale}", ct);
        var previous = await Latest(db, system, key, locale).FirstOrDefaultAsync(ct);
        var template = input with { Version = (previous?.Version ?? 0) + 1 };
        db.Templates.Add(new(system, key, locale, template.Version, Wire.Write(template)));
        await db.SaveChangesAsync(ct);
        return Results.Ok(template);
    }

    private static IOrderedQueryable<TemplateVersion> Latest(NotificationsDb db, string system, string key, string locale) =>
        db.Templates.Where(row => row.System == system && row.Key == key && row.Locale == locale)
            .OrderByDescending(row => row.Version);
}
