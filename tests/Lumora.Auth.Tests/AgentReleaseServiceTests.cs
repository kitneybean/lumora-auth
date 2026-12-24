using Lumora.Auth.Web.Agents;

namespace Lumora.Auth.Tests;

public sealed class AgentReleaseServiceTests
{
    [Theory]
    [InlineData("Linux x64", "lumora-agent-linux-x64.tar.gz")]
    [InlineData("Linux x86_64", "lumora-agent-linux-x64.tar.gz")]
    [InlineData("Linux arm64", "lumora-agent-linux-arm64.tar.gz")]
    public void Linux_asset_requires_an_offline_provenance_bundle(string os, string expected)
    {
        var release = Release(expected, expected + ".attestation.jsonl");

        Assert.Equal(expected, AgentReleaseService.CompatibleAsset(os, release));
        Assert.Null(AgentReleaseService.CompatibleAsset(os, Release(expected)));
    }

    [Theory]
    [InlineData("Ubuntu 24.04.3 LTS x64", "lumora-agent-linux-x64.tar.gz")]
    [InlineData("Debian GNU/Linux 12 x64", "lumora-agent-linux-x64.tar.gz")]
    [InlineData("Amazon Linux 2023 arm64", "lumora-agent-linux-arm64.tar.gz")]
    public void Linux_distribution_descriptions_select_verified_release_asset(string os, string expected)
    {
        var release = Release(expected, expected + ".attestation.jsonl");

        Assert.True(AgentReleaseService.IsLinux(os));
        Assert.Equal(expected, AgentReleaseService.CompatibleAsset(os, release));
    }

    [Theory]
    [InlineData("Windows x64", "lumora-agent-win-x64.zip")]
    public void Windows_asset_requires_an_offline_provenance_bundle(string os, string expected)
    {
        var release = Release(expected, expected + ".attestation.jsonl");

        Assert.Equal(expected, AgentReleaseService.CompatibleAsset(os, release));
        Assert.Null(AgentReleaseService.CompatibleAsset(os, Release(expected)));
    }

    [Theory]
    [InlineData("Linux arm", null)]
    [InlineData("Windows arm64", null)]
    [InlineData("FreeBSD x64", null)]
    [InlineData(null, null)]
    public void Unknown_or_unsupported_platforms_have_no_compatible_asset(string? os, string? expected) =>
        Assert.Equal(expected, AgentReleaseService.CompatibleAsset(os, Release(
            "lumora-agent-linux-x64.tar.gz", "lumora-agent-linux-x64.tar.gz.attestation.jsonl",
            "lumora-agent-linux-arm64.tar.gz", "lumora-agent-linux-arm64.tar.gz.attestation.jsonl",
            "lumora-agent-win-x64.zip", "lumora-agent-win-x64.zip.attestation.jsonl")));

    [Fact]
    public void Version_comparison_only_marks_a_newer_release()
    {
        var release = Release("lumora-agent-linux-x64.tar.gz") with { Version = new Version(0, 3, 0) };

        Assert.True(AgentReleaseService.IsNewer("0.2.9", release));
        Assert.False(AgentReleaseService.IsNewer("0.3.0", release));
        Assert.False(AgentReleaseService.IsNewer("0.4.0", release));
        Assert.False(AgentReleaseService.IsNewer("unknown", release));
    }

    [Theory]
    [InlineData("lumora-agent.service", true)]
    [InlineData("lumora-agent-test.service", true)]
    [InlineData("minecraft.service", false)]
    [InlineData("lumora-agent;touch /tmp/pwned.service", false)]
    [InlineData("../lumora-agent.service", false)]
    [InlineData(null, false)]
    public void Bootstrap_accepts_only_validated_lumora_service_names(string? service, bool expected) =>
        Assert.Equal(expected, AgentReleaseService.IsValidServiceName(service));

    private static AgentReleaseInfo Release(params string[] assets) =>
        new(new Version(0, 3, 0), "v0.3.0", null, "https://example.invalid/releases/v0.3.0", false,
            assets.ToHashSet(StringComparer.Ordinal));
}
