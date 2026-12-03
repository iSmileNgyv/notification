using Npgsql;

namespace Notifications.Host.Persistence;

internal sealed class DatabaseLocks(NpgsqlDataSource source)
{
    public async Task<Lease> AcquireAsync(string key, CancellationToken ct)
    {
        var connection = await source.OpenConnectionAsync(ct);
        try
        {
            await using var command = new NpgsqlCommand("select pg_advisory_lock(hashtextextended($1, 0))", connection);
            command.Parameters.AddWithValue(key);
            await command.ExecuteNonQueryAsync(ct);
            return new(connection, key);
        }
        catch
        {
            await connection.DisposeAsync();
            throw;
        }
    }

    internal sealed class Lease(NpgsqlConnection connection, string key) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            await using var owned = connection;
            await using var command = new NpgsqlCommand("select pg_advisory_unlock(hashtextextended($1, 0))", connection);
            command.Parameters.AddWithValue(key);
            await command.ExecuteNonQueryAsync();
        }
    }
}
