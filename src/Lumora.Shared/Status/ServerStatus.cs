namespace Lumora.Shared.Status;

/// <summary>Result of a Server List Ping.</summary>
public sealed record ServerStatus(bool IsOnline, int Players, int MaxPlayers, int PingMs, string? Motd)
{
    /// <summary>True when the ping could not establish whether the game server is online.</summary>
    public bool IsUnknown { get; init; }

    public static ServerStatus Offline { get; } = new(false, 0, 0, 0, null);
    public static ServerStatus Unknown { get; } = new(false, 0, 0, 0, null) { IsUnknown = true };
}

public interface IServerStatusService
{
    Task<ServerStatus> GetStatusAsync(string address, int port, CancellationToken ct = default);
}
