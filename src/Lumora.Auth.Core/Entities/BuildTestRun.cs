namespace Lumora.Auth.Core.Entities;

/// <summary>Durable result of starting one isolated test server against a specific draft revision.</summary>
public sealed class BuildTestRun
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid GameBuildId { get; set; }
    public Guid TestServerId { get; set; }
    public int DraftRevision { get; set; }
    public bool Passed { get; set; }
    public DateTimeOffset StartedAt { get; set; }
    public DateTimeOffset CompletedAt { get; set; }
    public string Details { get; set; } = "";
}
