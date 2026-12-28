using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using System.Text.Json;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;

namespace Lumora.Auth.Web.Agents;

public sealed class AgentReleaseService(
    IHttpClientFactory clients,
    IOptions<LumoraOptions> options,
    IMemoryCache cache,
    ILogger<AgentReleaseService> logger)
{
    private static readonly TimeSpan CacheDuration = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(15);
    private const int MaxReleaseMetadataBytes = 4 * 1024 * 1024;
    private static readonly Regex RepositoryPattern = new("^[A-Za-z0-9_.-]+/[A-Za-z0-9_.-]+$", RegexOptions.Compiled);
    private static readonly Regex TagPattern = new("^v?(\\d+)\\.(\\d+)\\.(\\d+)$", RegexOptions.Compiled);
    private static readonly Regex AgentServiceNamePattern = new("^lumora-agent(?:-[a-z0-9-]+)?\\.service$", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    public static bool IsValidServiceName(string? name) =>
        !string.IsNullOrWhiteSpace(name) && AgentServiceNamePattern.IsMatch(name);

    public async Task<AgentReleaseInfo?> LatestAsync(CancellationToken ct = default)
    {
        var repository = options.Value.AgentRepository.Trim();
        if (!RepositoryPattern.IsMatch(repository))
            return null;
        var cacheKey = "agent-latest-release:" + repository.ToLowerInvariant();
        if (cache.TryGetValue(cacheKey, out AgentReleaseInfo? cached))
            return cached;

        try
        {
            var client = clients.CreateClient(nameof(AgentReleaseService));
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(RequestTimeout);
            using var response = await client.GetAsync($"https://api.github.com/repos/{repository}/releases/latest",
                HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            if (!response.IsSuccessStatusCode)
                return null;
            var metadata = await ReadBoundedAsync(response.Content, timeout.Token);
            var release = JsonSerializer.Deserialize<GitHubRelease>(metadata);
            if (release is null || release.Prerelease || !TryVersion(release.TagName, out var version))
                return null;
            var result = new AgentReleaseInfo(version, release.TagName, release.Name, ReleaseUrl(repository, release.TagName), release.Prerelease,
                release.Assets.Select(asset => asset.Name).Where(name => !string.IsNullOrWhiteSpace(name)).ToHashSet(StringComparer.Ordinal));
            cache.Set(cacheKey, result, CacheDuration);
            return result;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            logger.LogInformation("Timed out while checking the latest Lumora Agent release");
            return null;
        }
        catch (Exception e) when (e is HttpRequestException or JsonException or InvalidDataException)
        {
            logger.LogInformation(e, "Could not check the latest Lumora Agent release");
            return null;
        }
    }

    private static async Task<byte[]> ReadBoundedAsync(HttpContent content, CancellationToken ct)
    {
        if (content.Headers.ContentLength is { } length && length > MaxReleaseMetadataBytes)
            throw new InvalidDataException("GitHub release metadata exceeds the 4 MiB limit.");

        await using var input = await content.ReadAsStreamAsync(ct);
        using var output = new MemoryStream();
        var buffer = new byte[32 * 1024];
        int read;
        while ((read = await input.ReadAsync(buffer, ct)) > 0)
        {
            if (read > MaxReleaseMetadataBytes - output.Length)
                throw new InvalidDataException("GitHub release metadata exceeds the 4 MiB limit.");
            await output.WriteAsync(buffer.AsMemory(0, read), ct);
        }
        return output.ToArray();
    }

    public static bool IsNewer(string? installed, AgentReleaseInfo latest) =>
        TryVersion(installed, out var current) && latest.Version > current;

    public static bool IsLinux(string? os)
    {
        if (string.IsNullOrWhiteSpace(os))
            return false;

        return os.Contains("linux", StringComparison.OrdinalIgnoreCase)
            || os.StartsWith("ubuntu", StringComparison.OrdinalIgnoreCase)
            || os.StartsWith("debian", StringComparison.OrdinalIgnoreCase)
            || os.StartsWith("raspbian", StringComparison.OrdinalIgnoreCase)
            || os.StartsWith("alpine", StringComparison.OrdinalIgnoreCase)
            || os.StartsWith("fedora", StringComparison.OrdinalIgnoreCase)
            || os.StartsWith("centos", StringComparison.OrdinalIgnoreCase)
            || os.StartsWith("red hat", StringComparison.OrdinalIgnoreCase)
            || os.StartsWith("rocky", StringComparison.OrdinalIgnoreCase)
            || os.StartsWith("alma", StringComparison.OrdinalIgnoreCase)
            || os.StartsWith("oracle linux", StringComparison.OrdinalIgnoreCase)
            || os.StartsWith("suse", StringComparison.OrdinalIgnoreCase)
            || os.StartsWith("opensuse", StringComparison.OrdinalIgnoreCase)
            || os.StartsWith("arch", StringComparison.OrdinalIgnoreCase)
            || os.StartsWith("manjaro", StringComparison.OrdinalIgnoreCase)
            || os.StartsWith("gentoo", StringComparison.OrdinalIgnoreCase)
            || os.StartsWith("amazon linux", StringComparison.OrdinalIgnoreCase);
    }

    public static string? CompatibleAsset(string? os, AgentReleaseInfo latest)
    {
        if (string.IsNullOrWhiteSpace(os))
            return null;
        var platform = os.Contains("windows", StringComparison.OrdinalIgnoreCase) ? "win"
            : IsLinux(os) ? "linux"
            : null;
        var architecture = os.Contains("arm64", StringComparison.OrdinalIgnoreCase) ? "arm64"
            : os.Contains("x64", StringComparison.OrdinalIgnoreCase) || os.Contains("x86_64", StringComparison.OrdinalIgnoreCase) ? "x64"
            : null;
        if (platform is null || architecture is null || platform == "win" && architecture != "x64")
            return null;
        var asset = $"lumora-agent-{platform}-{architecture}.{(platform == "win" ? "zip" : "tar.gz")}";
        return latest.Assets.Contains(asset) && latest.Assets.Contains(asset + ".attestation.jsonl") ? asset : null;
    }

    private static bool TryVersion(string? tag, out Version version)
    {
        version = new Version(0, 0, 0);
        var match = TagPattern.Match(tag ?? "");
        if (!match.Success
            || !int.TryParse(match.Groups[1].Value, out var major)
            || !int.TryParse(match.Groups[2].Value, out var minor)
            || !int.TryParse(match.Groups[3].Value, out var patch))
            return false;
        version = new Version(major, minor, patch);
        return true;
    }

    private static string ReleaseUrl(string repository, string tag) =>
        $"https://github.com/{repository}/releases/tag/{Uri.EscapeDataString(tag)}";

    private sealed class GitHubRelease
    {
        [JsonPropertyName("tag_name")] public string TagName { get; init; } = "";
        [JsonPropertyName("name")] public string? Name { get; init; }
        [JsonPropertyName("prerelease")] public bool Prerelease { get; init; }
        [JsonPropertyName("assets")] public List<GitHubReleaseAsset> Assets { get; init; } = [];
    }

    private sealed class GitHubReleaseAsset
    {
        [JsonPropertyName("name")] public string Name { get; init; } = "";
    }
}

public sealed record AgentReleaseInfo(Version Version, string Tag, string? Name, string Url, bool Prerelease, IReadOnlySet<string> Assets);
