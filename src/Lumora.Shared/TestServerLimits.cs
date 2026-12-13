namespace Lumora.Shared;

/// <summary>Shared resource guardrails for isolated test game servers.</summary>
public static class TestServerLimits
{
    /// <summary>Renewable lease for newly created test instances; expiry stops the process but never deletes files.</summary>
    public const int LeaseDays = 14;

    /// <summary>Stop a test server after it has had no online players for this long.</summary>
    public const int IdleStopMinutes = 60;

    /// <summary>Soft disk threshold checked periodically by the agent; this is not a filesystem quota.</summary>
    public const long DiskLimitMb = 10 * 1024;

    /// <summary>Keep this much free on the hosting volume for production services and safe recovery.</summary>
    public const long MinimumFreeDiskMb = 4 * 1024;
}
