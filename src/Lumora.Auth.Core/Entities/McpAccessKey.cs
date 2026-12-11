namespace Lumora.Auth.Core.Entities;

/// <summary>Revocable credential limited to the read/diagnose/test tools on the MCP endpoint.</summary>
public sealed class McpAccessKey
{
    public Guid Id { get; set; } = Guid.NewGuid();

    public required string Name { get; set; }

    /// <summary>SHA-256 of the one-time displayed secret; the secret itself is never stored.</summary>
    public required string TokenHash { get; set; }

    public required string CreatedBy { get; set; }

    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;

    public DateTimeOffset ExpiresAt { get; set; }

    public DateTimeOffset? LastUsedAt { get; set; }

    public DateTimeOffset? RevokedAt { get; set; }
}
