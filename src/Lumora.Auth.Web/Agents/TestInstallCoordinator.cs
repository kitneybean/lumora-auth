using System.Collections.Concurrent;

namespace Lumora.Auth.Web.Agents;

/// <summary>Serializes test-server installation work across agents reporting the same host name.</summary>
public sealed class TestInstallCoordinator
{
    private readonly ConcurrentDictionary<string, Guid> _active = new(StringComparer.OrdinalIgnoreCase);

    public bool TryAcquire(string hostname, Guid operationId)
    {
        var host = Normalize(hostname);
        return host is not null && _active.TryAdd(host, operationId);
    }

    public bool IsActive(string hostname) =>
        Normalize(hostname) is { } host && _active.ContainsKey(host);

    public void Release(string hostname, Guid operationId)
    {
        if (Normalize(hostname) is { } host)
            ((ICollection<KeyValuePair<string, Guid>>)_active).Remove(new KeyValuePair<string, Guid>(host, operationId));
    }

    private static string? Normalize(string hostname) =>
        string.IsNullOrWhiteSpace(hostname) ? null : hostname.Trim().ToLowerInvariant();
}
