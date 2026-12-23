using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Migrations.Operations;

namespace Notifications.Host.Persistence;

internal static class DatabaseSchema
{
    internal const int CurrentVersion = 3;

    internal static readonly IReadOnlyList<(int Version, string[] Statements)> Migrations =
    [
        (2,
        [
            """alter table notify."Bindings" add column if not exists "Issuer" text""",
            """alter table notify."Bindings" add column if not exists "Metadata" jsonb""",
            """alter table notify."Notices" add column if not exists "DeliveryMode" text not null default 'fallback'""",
            """alter table notify."Deliveries" add column if not exists "DeliveryMode" text not null default 'fallback'"""
        ]),
        (3,
        [
            """
            create table if not exists notify."ChannelAccounts" (
                "Id" text primary key,
                "OwnerSystem" text,
                "Channel" text not null,
                "Name" text not null,
                "ConfigEncrypted" text not null,
                "Enabled" boolean not null default true,
                "CreatedAt" timestamptz not null,
                "UpdatedAt" timestamptz not null
            )
            """,
            """create index if not exists "IX_ChannelAccounts_Channel_Enabled" on notify."ChannelAccounts" ("Channel", "Enabled")""",
            """create index if not exists "IX_ChannelAccounts_OwnerSystem" on notify."ChannelAccounts" ("OwnerSystem")"""
        ])
    ];

    public static async Task InitializeAsync(IServiceProvider services, CancellationToken ct)
    {
        await using var scope = services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<NotificationsDb>();
        await using var lease = await scope.ServiceProvider.GetRequiredService<DatabaseLocks>().AcquireAsync("schema", ct);
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        await db.Database.ExecuteSqlRawAsync("create schema if not exists notify", ct);
        await db.Database.ExecuteSqlRawAsync("create table if not exists notify.schema_version (version integer primary key)", ct);
        var applied = (await db.Database.SqlQueryRaw<int>("select version as \"Value\" from notify.schema_version").ToListAsync(ct)).ToHashSet();
        if (!applied.Contains(1))
        {
            // Wolverine owns its own schema. EF only creates domain tables here.
            var model = db.GetService<IDesignTimeModel>().Model;
            var operations = db.GetService<IMigrationsModelDiffer>()
                .GetDifferences(null, model.GetRelationalModel())
                .Where(operation => operation is ITableMigrationOperation { Schema: "notify" }).ToArray();
            foreach (var command in db.GetService<IMigrationsSqlGenerator>().Generate(operations, model))
            {
#pragma warning disable EF1002 // Generated solely from EF model metadata.
                await db.Database.ExecuteSqlRawAsync(command.CommandText, ct);
#pragma warning restore EF1002
            }
            await db.Database.ExecuteSqlRawAsync("""
                create table if not exists notify.command_rate (
                    user_id text not null,
                    minute bigint not null,
                    count integer not null,
                    primary key (user_id, minute)
                )
                """, ct);
            await db.Database.ExecuteSqlRawAsync("insert into notify.schema_version (version) values (1) on conflict do nothing", ct);
            applied.Add(1);
        }

        foreach (var (version, statements) in Migrations.OrderBy(item => item.Version))
        {
            if (applied.Contains(version)) continue;
            foreach (var statement in statements)
            {
#pragma warning disable EF1002 // Static DDL statements defined in DatabaseSchema.Migrations.
                await db.Database.ExecuteSqlRawAsync(statement, ct);
#pragma warning restore EF1002
            }
            await db.Database.ExecuteSqlInterpolatedAsync(
                $"insert into notify.schema_version (version) values ({version}) on conflict do nothing", ct);
            applied.Add(version);
        }
        await transaction.CommitAsync(ct);
    }
}
