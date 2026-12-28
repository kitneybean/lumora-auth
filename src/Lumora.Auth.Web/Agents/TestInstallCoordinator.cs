using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using Npgsql;

namespace Lumora.Auth.Web.Agents;

/// <summary>
/// Serializes test-server installs across every web replica that shares the PostgreSQL database.
/// PostgreSQL session advisory locks are held for the full agent operation and released on dispose.
/// </summary>
public sealed class TestInstallCoordinator(string connectionString) : IAsyncDisposable
{
    private readonly ConcurrentDictionary<string, LockLease> _active = new(StringComparer.OrdinalIgnoreCase);

    public async Task<bool> TryAcquireAsync(string hostname, Guid operationId, CancellationToken ct = default)
    {
        var host = Normalize(hostname);
        if (host is null)
            return false;

        var connection = new NpgsqlConnection(connectionString);
        try
        {
            await connection.OpenAsync(ct);
            await using var command = connection.CreateCommand();
            command.CommandText = "SELECT pg_try_advisory_lock(@lock_key)";
            command.Parameters.AddWithValue("lock_key", LockKey(host));
            var acquired = (bool)(await command.ExecuteScalarAsync(ct)
                ?? throw new InvalidOperationException("PostgreSQL returned no advisory lock result."));
            if (!acquired)
            {
                await connection.DisposeAsync();
                return false;
            }

            var lease = new LockLease(host, operationId, connection);
            if (_active.TryAdd(host, lease))
                return true;

            await lease.DisposeAsync();
            return false;
        }
        catch
        {
            await connection.DisposeAsync();
            throw;
        }
    }

    public bool IsActive(string hostname) =>
        Normalize(hostname) is { } host && _active.ContainsKey(host);

    public async ValueTask ReleaseAsync(string hostname, Guid operationId)
    {
        if (Normalize(hostname) is not { } host
            || !_active.TryGetValue(host, out var lease)
            || lease.OperationId != operationId
            || !((ICollection<KeyValuePair<string, LockLease>>)_active)
                .Remove(new KeyValuePair<string, LockLease>(host, lease)))
            return;

        await lease.DisposeAsync();
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var pair in _active.ToArray())
        {
            if (((ICollection<KeyValuePair<string, LockLease>>)_active).Remove(pair))
                await pair.Value.DisposeAsync();
        }
    }

    private static long LockKey(string normalizedHostname)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes("lumora:test-install:" + normalizedHostname));
        return BinaryPrimitives.ReadInt64BigEndian(hash);
    }

    private static string? Normalize(string hostname) =>
        string.IsNullOrWhiteSpace(hostname) ? null : hostname.Trim().ToLowerInvariant();

    private sealed class LockLease(string hostname, Guid operationId, NpgsqlConnection connection) : IAsyncDisposable
    {
        public string Hostname { get; } = hostname;
        public Guid OperationId { get; } = operationId;

        public async ValueTask DisposeAsync()
        {
            try
            {
                await using var command = connection.CreateCommand();
                command.CommandText = "SELECT pg_advisory_unlock(@lock_key)";
                command.Parameters.AddWithValue("lock_key", LockKey(Hostname));
                await command.ExecuteScalarAsync();
            }
            finally
            {
                await connection.DisposeAsync();
            }
        }
    }
}
