using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Migrations.Operations;

namespace Notifications.Host.Persistence;

internal static class DatabaseSchema
{
    public static async Task InitializeAsync(IServiceProvider services, CancellationToken ct)
    {
        await using var scope = services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<NotificationsDb>();
        await using var lease = await scope.ServiceProvider.GetRequiredService<DatabaseLocks>().AcquireAsync("schema", ct);
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        await db.Database.ExecuteSqlRawAsync("create schema if not exists notify", ct);
        await db.Database.ExecuteSqlRawAsync("create table if not exists notify.schema_version (version integer primary key)", ct);
        if (!await db.Database.SqlQueryRaw<int>("select version as \"Value\" from notify.schema_version where version = 1").AnyAsync(ct))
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
                create table notify.command_rate (
                    user_id text not null,
                    minute bigint not null,
                    count integer not null,
                    primary key (user_id, minute)
                )
                """, ct);
            await db.Database.ExecuteSqlRawAsync("insert into notify.schema_version values (1)", ct);
        }
        await transaction.CommitAsync(ct);
    }
}
