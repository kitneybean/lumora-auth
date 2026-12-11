namespace Lumora.Auth.Core.Entities;

/// <summary>Immutable client/server manifests that were promoted to production for a build revision.</summary>
public sealed class PublishedBuildRevision
{
    public Guid GameBuildId { get; set; }
    public int Revision { get; set; }
    public required string ClientManifestJson { get; set; }
    public required string ServerManifestJson { get; set; }
    public DateTimeOffset PublishedAt { get; set; }
    public string? PublishedBy { get; set; }
    public bool IsRollback { get; set; }
    public int? RolledBackFromRevision { get; set; }
}
