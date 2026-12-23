using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Notifications.Core;
using Notifications.Host.Persistence;
using Notifications.Host.Transports;

namespace Notifications.Host.Features.Admin;

internal sealed record CreateAccountRequest(string? Id, string? OwnerSystem, string Channel, string Name,
    string? Username, string? Address, bool Polling, string? Session,
    Dictionary<string, string>? Credentials, bool Enabled = true);

internal sealed record UpdateAccountRequest(string? OwnerSystem, string? Name, string? Username, string? Address,
    bool? Polling, string? Session, Dictionary<string, string>? Credentials, bool? Enabled);

internal sealed record AccountView(string Id, string? OwnerSystem, string Channel, string Name, bool Enabled,
    string? Username, string? Address, bool Polling, string? Session, string[] ConfiguredKeys, bool HasCredentials,
    DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt);

internal sealed partial class AccountAdminService(NotificationsDb db, AccountCipher cipher, ServiceConfiguration config,
    TransportRegistry transports, DatabaseLocks locks, IPrefixedIdGenerator ids, TimeProvider clock)
{
    [GeneratedRegex("^[a-z][a-z0-9_-]{1,63}$")]
    private static partial Regex AccountIdPattern();

    public async Task<AccountView[]> ListAsync(CancellationToken ct)
    {
        EnsureEncryptionKey();
        var rows = await db.ChannelAccounts.AsNoTracking().OrderBy(row => row.Id).ToListAsync(ct);
        return rows.Select(row => ToView(row, cipher.Decrypt(row.ConfigEncrypted))).ToArray();
    }

    public async Task<AccountView> GetAsync(string id, CancellationToken ct)
    {
        EnsureEncryptionKey();
        var row = await db.ChannelAccounts.AsNoTracking().SingleOrDefaultAsync(item => item.Id == id, ct)
            ?? throw ApiProblem.Missing();
        return ToView(row, cipher.Decrypt(row.ConfigEncrypted));
    }

    public async Task<AccountView> CreateAsync(CreateAccountRequest input, CancellationToken ct)
    {
        EnsureEncryptionKey();
        var id = string.IsNullOrWhiteSpace(input.Id) ? ids.Create("acc") : input.Id.Trim();
        if (!AccountIdPattern().IsMatch(id)) throw ApiProblem.Invalid("invalid_account_id");
        ValidateFields(input.OwnerSystem, input.Channel, input.Name, input.Username, input.Address, input.Session, input.Credentials);

        await using var lease = await locks.AcquireAsync("channel-accounts", ct);
        if (await db.ChannelAccounts.AnyAsync(item => item.Id == id, ct))
            throw new ApiProblem(409, "account_exists");

        var now = clock.GetUtcNow();
        var stored = new StoredAccountConfig(TrimOrNull(input.Username), TrimOrNull(input.Address), input.Polling,
            TrimOrNull(input.Session), SanitizeCredentials(input.Credentials));
        var row = new ChannelAccountRecord
        {
            Id = id,
            OwnerSystem = TrimOrNull(input.OwnerSystem),
            Channel = input.Channel,
            Name = input.Name.Trim(),
            ConfigEncrypted = cipher.Encrypt(stored),
            Enabled = input.Enabled,
            CreatedAt = now,
            UpdatedAt = now
        };
        db.ChannelAccounts.Add(row);
        await db.SaveChangesAsync(ct);
        await RefreshCacheAsync(ct);
        return ToView(row, stored);
    }

    public async Task<AccountView> UpdateAsync(string id, UpdateAccountRequest input, CancellationToken ct)
    {
        EnsureEncryptionKey();
        await using var lease = await locks.AcquireAsync("channel-accounts", ct);
        var row = await db.ChannelAccounts.FindAsync([id], ct) ?? throw ApiProblem.Missing();
        var current = cipher.Decrypt(row.ConfigEncrypted);

        var owner = input.OwnerSystem is not null ? (input.OwnerSystem.Length == 0 ? null : input.OwnerSystem) : row.OwnerSystem;
        var name = input.Name ?? row.Name;
        var username = input.Username is not null ? TrimOrNull(input.Username) : current.Username;
        var address = input.Address is not null ? TrimOrNull(input.Address) : current.Address;
        var polling = input.Polling ?? current.Polling;
        var session = input.Session is not null ? TrimOrNull(input.Session) : current.Session;
        var credentials = input.Credentials is not null ? SanitizeCredentials(input.Credentials) : current.Credentials;
        ValidateFields(owner, row.Channel, name, username, address, session, credentials);

        var updated = new StoredAccountConfig(username, address, polling, session, credentials);
        row.OwnerSystem = TrimOrNull(owner);
        row.Name = name.Trim();
        row.ConfigEncrypted = cipher.Encrypt(updated);
        if (input.Enabled is { } enabled) row.Enabled = enabled;
        row.UpdatedAt = clock.GetUtcNow();
        await db.SaveChangesAsync(ct);
        await RefreshCacheAsync(ct);
        return ToView(row, updated);
    }

    public async Task DeleteAsync(string id, CancellationToken ct)
    {
        EnsureEncryptionKey();
        await using var lease = await locks.AcquireAsync("channel-accounts", ct);
        var row = await db.ChannelAccounts.FindAsync([id], ct) ?? throw ApiProblem.Missing();
        db.ChannelAccounts.Remove(row);
        await db.SaveChangesAsync(ct);
        await RefreshCacheAsync(ct);
    }

    public async Task RefreshCacheAsync(CancellationToken ct)
    {
        var rows = await db.ChannelAccounts.AsNoTracking().Where(row => row.Enabled).OrderBy(row => row.Id).ToListAsync(ct);
        if (rows.Count == 0)
        {
            config.ReloadAccounts([]);
            return;
        }
        EnsureEncryptionKey();
        var loaded = rows.Select(row =>
        {
            var stored = cipher.Decrypt(row.ConfigEncrypted);
            var account = new ChannelAccount(row.Id, row.Channel, row.OwnerSystem, stored.Username, stored.Address,
                stored.Polling, stored.Session);
            return (account, stored.Credentials);
        }).ToArray();
        config.ReloadAccounts(loaded);
    }

    public static async Task SyncCacheAsync(IServiceProvider services, CancellationToken ct)
    {
        await using var scope = services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<AccountAdminService>().RefreshCacheAsync(ct);
    }

    private void EnsureEncryptionKey()
    {
        if (!cipher.IsConfigured)
            throw new ApiProblem(503, "encryption_key_missing");
    }

    private void ValidateFields(string? ownerSystem, string channel, string name, string? username, string? address,
        string? session, Dictionary<string, string>? credentials)
    {
        if (ownerSystem is { Length: > 0 } && !Identity.SystemCode().IsMatch(ownerSystem))
            throw ApiProblem.Invalid("invalid_owner_system");
        if (string.IsNullOrWhiteSpace(channel) || !transports.Contains(channel))
            throw ApiProblem.Invalid("invalid_channel");
        if (string.IsNullOrWhiteSpace(name) || name.Trim().Length > 120)
            throw ApiProblem.Invalid("invalid_name");
        if (username is { Length: > 128 } || address is { Length: > 256 } || session is { Length: > 128 })
            throw ApiProblem.Invalid("invalid_account_config");
        if (credentials is not null && (credentials.Count > 32 ||
            credentials.Any(pair => string.IsNullOrWhiteSpace(pair.Key) || pair.Key.Length > 64 ||
                pair.Value is null || pair.Value.Length > 4096)))
            throw ApiProblem.Invalid("invalid_credentials");
    }

    private static Dictionary<string, string> SanitizeCredentials(Dictionary<string, string>? credentials) =>
        credentials is null
            ? new(StringComparer.OrdinalIgnoreCase)
            : credentials.ToDictionary(pair => pair.Key.Trim(), pair => pair.Value, StringComparer.OrdinalIgnoreCase);

    private static string? TrimOrNull(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static AccountView ToView(ChannelAccountRecord row, StoredAccountConfig config) => new(
        row.Id, row.OwnerSystem, row.Channel, row.Name, row.Enabled,
        config.Username, config.Address, config.Polling, config.Session,
        config.Credentials.Keys.OrderBy(key => key, StringComparer.OrdinalIgnoreCase).ToArray(),
        config.Credentials.Count > 0, row.CreatedAt, row.UpdatedAt);
}
