using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Notifications.Core;
using Wolverine.EntityFrameworkCore;

namespace Notifications.Host.Persistence;

public sealed class NotificationsDb(DbContextOptions<NotificationsDb> options) : DbContext(options)
{
    internal DbSet<Registration> Systems => Set<Registration>();
    internal DbSet<RegisteredEvent> Events => Set<RegisteredEvent>();
    internal DbSet<RegisteredCommand> Commands => Set<RegisteredCommand>();
    internal DbSet<TemplateVersion> Templates => Set<TemplateVersion>();
    internal DbSet<UserSettings> Settings => Set<UserSettings>();
    internal DbSet<Binding> Bindings => Set<Binding>();
    internal DbSet<Notice> Notices => Set<Notice>();
    internal DbSet<Acceptance> Acceptances => Set<Acceptance>();
    internal DbSet<Delivery> Deliveries => Set<Delivery>();
    internal DbSet<Job> Jobs => Set<Job>();
    internal DbSet<InboundReceipt> InboundReceipts => Set<InboundReceipt>();
    internal DbSet<CallbackReceipt> CallbackReceipts => Set<CallbackReceipt>();
    internal DbSet<StoredFile> Files => Set<StoredFile>();
    internal DbSet<ChannelAccountRecord> ChannelAccounts => Set<ChannelAccountRecord>();
    internal DbSet<Conversation> Conversations => Set<Conversation>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.HasDefaultSchema("notify");
        modelBuilder.Entity<Registration>().HasKey(row => row.System);
        modelBuilder.Entity<RegisteredEvent>().HasKey(row => new { row.System, row.Key });
        modelBuilder.Entity<RegisteredCommand>().HasKey(row => row.Name);
        modelBuilder.Entity<TemplateVersion>().HasKey(row => new { row.System, row.Key, row.Locale, row.Version });
        modelBuilder.Entity<UserSettings>().HasKey(row => row.UserId);
        modelBuilder.Entity<Binding>().Property(row => row.Metadata).HasColumnType("jsonb");
        modelBuilder.Entity<Binding>().HasIndex(row => new { row.AccountId, row.Address }).IsUnique()
            .HasFilter("\"Status\" = 'active'");
        modelBuilder.Entity<Binding>().HasIndex(row => row.UserId);
        modelBuilder.Entity<Notice>().HasIndex(row => new { row.System, row.UserId, row.DedupeKey, row.CreatedAt });
        modelBuilder.Entity<Notice>().HasIndex(row => new { row.System, row.Id });
        modelBuilder.Entity<Acceptance>().HasKey(row => new { row.System, row.Key });
        modelBuilder.Entity<Delivery>().HasIndex(row => row.NotificationId);
        modelBuilder.Entity<Delivery>().HasIndex(row => new { row.AccountId, row.ProviderId });
        modelBuilder.Entity<Delivery>().HasIndex(row => new { row.UserId, row.StatusAt });
        modelBuilder.Entity<Job>().HasIndex(row => new { row.State, row.DueAt });
        modelBuilder.Entity<InboundReceipt>().HasKey(row => new { row.AccountId, row.UpdateId });
        modelBuilder.Entity<CallbackReceipt>().HasKey(row => new { row.NotificationId, row.ActionId });
        modelBuilder.Entity<ChannelAccountRecord>().HasKey(row => row.Id);
        modelBuilder.Entity<ChannelAccountRecord>().HasIndex(row => new { row.Channel, row.Enabled });
        modelBuilder.Entity<ChannelAccountRecord>().HasIndex(row => row.OwnerSystem);
        modelBuilder.Entity<Conversation>().HasKey(row => new { row.AccountId, row.Address });
        modelBuilder.MapWolverineEnvelopeStorage("wolverine");
    }
}

internal sealed class Registration
{
    public string System { get; init; } = "";
    public string CallbackUrl { get; set; } = "";
    public string? StatusWebhookUrl { get; set; }
    public string Secret { get; set; } = "";
}

internal sealed record RegisteredEvent(string System, string Key, string Definition);
internal sealed record RegisteredCommand(string Name, string System, string Definition);
internal sealed record TemplateVersion(string System, string Key, string Locale, int Version, string Definition);

internal sealed class UserSettings
{
    public string UserId { get; init; } = "";
    public string Value { get; set; } = "";
}

internal sealed class Binding
{
    public string Id { get; init; } = "";
    public string UserId { get; init; } = "";
    public string AccountId { get; init; } = "";
    public string Channel { get; init; } = "";
    public string? Address { get; set; }
    public string? Issuer { get; set; }
    public string? Metadata { get; set; }
    public string Status { get; set; } = "pending";
    public string? CodeHash { get; set; }
    public string? LookupHash { get; set; }
    public int Failures { get; set; }
    public DateTimeOffset CreatedAt { get; init; }
    public DateTimeOffset ExpiresAt { get; init; }
}

internal sealed class Notice
{
    public string Id { get; init; } = "";
    public string System { get; init; } = "";
    public string UserId { get; init; } = "";
    public string? TenantId { get; init; }
    public string Event { get; init; } = "";
    public string? CorrelationId { get; init; }
    public string? DedupeKey { get; init; }
    public string? Request { get; set; }
    public string? Content { get; set; }
    public string Locale { get; init; } = "az";
    public string Priority { get; init; } = "normal";
    public string DeliveryMode { get; set; } = Wire.DeliveryModeFallback;
    public DateTimeOffset CreatedAt { get; init; }
    public DateTimeOffset? ExpiresAt { get; init; }
    public bool Cancelled { get; set; }
}

internal sealed class Acceptance
{
    public string System { get; init; } = "";
    public string Key { get; init; } = "";
    public string Hash { get; set; } = "";
    public string Result { get; set; } = "";
    public DateTimeOffset ExpiresAt { get; set; }
}

internal sealed class Delivery
{
    public string Id { get; init; } = "";
    public string NotificationId { get; init; } = "";
    public string System { get; init; } = "";
    public string UserId { get; init; } = "";
    public string Channel { get; init; } = "";
    public string AccountId { get; init; } = "";
    public string BindingId { get; init; } = "";
    public int Order { get; init; }
    public string DeliveryMode { get; set; } = Wire.DeliveryModeFallback;
    public string Status { get; set; } = "queued";
    public int Attempts { get; set; }
    public int Generation { get; set; }
    public DateTimeOffset? StartedAt { get; set; }
    public DateTimeOffset? NextAttemptAt { get; set; }
    public string? LastErrorCode { get; set; }
    public string? ProviderId { get; set; }
    public DateTimeOffset StatusAt { get; set; }
}

internal sealed class Job
{
    public string Id { get; init; } = "";
    public string Kind { get; init; } = "";
    public string? Subject { get; init; }
    public string Payload { get; set; } = "";
    public string State { get; set; } = "queued";
    public int Attempts { get; set; }
    public DateTimeOffset CreatedAt { get; init; }
    public DateTimeOffset DueAt { get; set; }
    public string? Error { get; set; }
}

internal sealed record InboundReceipt(string AccountId, string UpdateId, DateTimeOffset CreatedAt);
internal sealed record CallbackReceipt(string NotificationId, string ActionId, string CallbackId, DateTimeOffset CreatedAt);
internal sealed record StoredFile(string Id, string System, string Name, string Mime, int Size, DateTimeOffset ExpiresAt);

internal sealed class ChannelAccountRecord
{
    public string Id { get; init; } = "";
    public string? OwnerSystem { get; set; }
    public string Channel { get; set; } = "";
    public string Name { get; set; } = "";
    public string ConfigEncrypted { get; set; } = "";
    public bool Enabled { get; set; } = true;
    public DateTimeOffset CreatedAt { get; init; }
    public DateTimeOffset UpdatedAt { get; set; }
}

internal sealed class Conversation
{
    public string AccountId { get; init; } = "";
    public string Address { get; init; } = "";
    public string System { get; set; } = "";
    public string? CorrelationId { get; set; }
    public DateTimeOffset ExpiresAt { get; set; }
}

public sealed record NotificationsQueued;

internal sealed class QueueWriter(NotificationsDb db, IDbContextOutbox<NotificationsDb> outbox,
    IPrefixedIdGenerator ids, TimeProvider clock, IDataProtectionProvider protection)
{
    public Job Add<T>(string kind, string? subject, T payload, DateTimeOffset? due = null)
    {
        var now = clock.GetUtcNow();
        var job = new Job { Id = ids.Create("job"), Kind = kind, Subject = subject, Payload = protection.CreateProtector("notifications.job", kind).Protect(Wire.Write(payload)),
            CreatedAt = now, DueAt = due ?? now };
        db.Jobs.Add(job);
        return job;
    }

    public async Task CommitAsync(CancellationToken ct)
    {
        await outbox.PublishAsync(new NotificationsQueued());
        await outbox.SaveChangesAndFlushMessagesAsync(ct);
    }
}

internal sealed class NoticeDocuments(IDataProtectionProvider protection)
{
    private readonly IDataProtector protector = protection.CreateProtector("notifications.notice.v1");
    public string Store(NotificationRequest request) => protector.Protect(Wire.Write(request));
    public NotificationRequest Read(Notice notice) => Wire.Read<NotificationRequest>(protector.Unprotect(notice.Request!));
}
