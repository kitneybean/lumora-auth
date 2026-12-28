using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using Npgsql;

namespace Lumora.Auth.Web.Mcp;

public interface IMcpTestRunLockCoordinator
{
    Task<IAsyncDisposable?> TryAcquireAsync(Guid serverId, CancellationToken ct = default);
}

/// <summary>Prevents two web replicas from running startup checks against the same isolated server.</summary>
public sealed class McpTestRunLockCoordinator(string connectionString) : IMcpTestRunLockCoordinator
{
    public async Task<IAsyncDisposable?> TryAcquireAsync(Guid serverId, CancellationToken ct = default)
    {
        var connection = new NpgsqlConnection(connectionString);
        try
        {
            await connection.OpenAsync(ct);
            await using var command = connection.CreateCommand();
            command.CommandText = "SELECT pg_try_advisory_lock(@lock_key)";
            command.Parameters.AddWithValue("lock_key", LockKey(serverId));
            var acquired = (bool)(await command.ExecuteScalarAsync(ct)
                ?? throw new InvalidOperationException("PostgreSQL returned no MCP test lock result."));
            if (!acquired)
            {
                await connection.DisposeAsync();
                return null;
            }

            return new LockLease(serverId, connection);
        }
        catch
        {
            await connection.DisposeAsync();
            throw;
        }
    }

    private static long LockKey(Guid serverId)
    {
        var lockName = "lumora:mcp-test-run:" + serverId.ToString("N");
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(lockName));
        return BinaryPrimitives.ReadInt64BigEndian(hash);
    }

    private sealed class LockLease(Guid serverId, NpgsqlConnection connection) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            try
            {
                await using var command = connection.CreateCommand();
                command.CommandText = "SELECT pg_advisory_unlock(@lock_key)";
                command.Parameters.AddWithValue("lock_key", LockKey(serverId));
                await command.ExecuteScalarAsync();
            }
            catch
            {
                // Do not return a possibly still-locked session to the connection pool.
                NpgsqlConnection.ClearPool(connection);
                throw;
            }
            finally
            {
                await connection.DisposeAsync();
            }
        }
    }
}
