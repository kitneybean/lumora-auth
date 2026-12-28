using System.Text.Json;
using System.Text.RegularExpressions;
using System.Net;
using System.Net.Sockets;

namespace Lumora.Auth.Web.Mcp;

internal static partial class McpTestFileSanitizer
{
    private const int MaxOutputCharacters = 12 * 1024;
    private const int MaxInputCharacters = 1024 * 1024;
    private const int MaxWhitelistJsonCharacters = 256 * 1024;
    private const int MaxLogLines = 120;
    private const int MaxWhitelistEntries = 4096;
    private const int MaxWhitelistNames = 2048;
    private const int MaxWhitelistNameLength = 64;
    private const string TruncatedMarker = "\n[output truncated]";

    private static readonly HashSet<string> SafeServerProperties = new(StringComparer.OrdinalIgnoreCase)
    {
        "allow-flight", "allow-nether", "difficulty", "enable-command-block", "force-gamemode",
        "gamemode", "hardcore", "max-players", "max-tick-time", "max-world-size", "pvp",
        "simulation-distance", "spawn-protection", "sync-chunk-writes", "view-distance",
    };
    private static readonly HashSet<string> BooleanProperties = new(StringComparer.OrdinalIgnoreCase)
    {
        "allow-flight", "allow-nether", "enable-command-block", "force-gamemode", "hardcore", "pvp", "sync-chunk-writes",
    };
    private static readonly HashSet<string> NumericProperties = new(StringComparer.OrdinalIgnoreCase)
    {
        "max-players", "max-tick-time", "max-world-size", "simulation-distance", "spawn-protection", "view-distance",
    };

    public static bool TryNormalizePath(string? value, out string path, out string kind)
    {
        path = (value ?? string.Empty).Replace('\\', '/').Trim('/');
        kind = string.Empty;
        if (path.Equals("server.properties", StringComparison.OrdinalIgnoreCase))
        {
            kind = "properties";
            path = "server.properties";
            return true;
        }
        if (path.Equals("eula.txt", StringComparison.OrdinalIgnoreCase))
        {
            kind = "eula";
            path = "eula.txt";
            return true;
        }
        if (path.Equals("logs/latest.log", StringComparison.OrdinalIgnoreCase))
        {
            kind = "log";
            path = "logs/latest.log";
            return true;
        }
        if (path.StartsWith("crash-reports/", StringComparison.OrdinalIgnoreCase)
            && path.EndsWith(".txt", StringComparison.OrdinalIgnoreCase)
            && path.Length <= 180
            && path["crash-reports/".Length..].IndexOfAny(['/', '\\']) < 0
            && CrashReportNameRegex().IsMatch(path["crash-reports/".Length..]))
        {
            kind = "crash";
            path = "crash-reports/" + path["crash-reports/".Length..];
            return true;
        }
        return false;
    }

    public static string Sanitize(string kind, string content, string? whitelistJson, string? hostname)
    {
        var inputWasTruncated = content.Length > MaxInputCharacters;
        if (inputWasTruncated)
            content = content[..MaxInputCharacters];
        var result = kind switch
        {
            "properties" => SanitizeProperties(content),
            "eula" => SanitizeEula(content),
            "log" => SanitizeLog(content, whitelistJson, hostname),
            "crash" => SanitizeCrash(content, whitelistJson, hostname),
            _ => string.Empty,
        };
        if (inputWasTruncated)
            result += "\n[input truncated before sanitization]";
        if (result.Length <= MaxOutputCharacters)
            return result;
        var contentLimit = MaxOutputCharacters - TruncatedMarker.Length;
        return result[^contentLimit..] + TruncatedMarker;
    }

    private static string SanitizeProperties(string content)
    {
        var safe = new List<string>();
        foreach (var line in content.Split('\n'))
        {
            var separator = line.IndexOf('=');
            if (separator <= 0)
                continue;
            var key = line[..separator].Trim();
            var value = line[(separator + 1)..].Trim();
            if (!SafeServerProperties.Contains(key))
                continue;
            if (BooleanProperties.Contains(key) && bool.TryParse(value, out var boolean))
                safe.Add($"{key}={boolean.ToString().ToLowerInvariant()}");
            else if (NumericProperties.Contains(key) && long.TryParse(value, out var number))
                safe.Add($"{key}={number}");
            else if (key.Equals("gamemode", StringComparison.OrdinalIgnoreCase)
                && new[] { "survival", "creative", "adventure", "spectator", "0", "1", "2", "3" }.Contains(value, StringComparer.OrdinalIgnoreCase))
                safe.Add($"{key}={value}");
            else if (key.Equals("difficulty", StringComparison.OrdinalIgnoreCase)
                && new[] { "peaceful", "easy", "normal", "hard", "0", "1", "2", "3" }.Contains(value, StringComparer.OrdinalIgnoreCase))
                safe.Add($"{key}={value}");
        }
        return string.Join('\n', safe);
    }

    private static string SanitizeEula(string content)
    {
        var accepted = content.Split('\n').Select(line => line.Trim())
            .FirstOrDefault(line => line.Equals("eula=true", StringComparison.OrdinalIgnoreCase)
                || line.Equals("eula=false", StringComparison.OrdinalIgnoreCase));
        return accepted is null ? "eula setting not found" : accepted.ToLowerInvariant();
    }

    private static string SanitizeLog(string content, string? whitelistJson, string? hostname)
    {
        var diagnosticLines = content.Split('\n')
            .Where(IsDiagnosticLine)
            .Where(line => !ContainsPlayerActivity(line))
            .TakeLast(MaxLogLines);
        return SanitizeLines(diagnosticLines, whitelistJson, hostname);
    }

    private static string SanitizeCrash(string content, string? whitelistJson, string? hostname)
    {
        var lines = content.Split('\n')
            .Where(line => !ContainsPlayerActivity(line))
            .Where(line => !IsCrashPlayerDetail(line))
            .TakeLast(MaxLogLines);
        return SanitizeLines(lines, whitelistJson, hostname);
    }

    private static bool IsCrashPlayerDetail(string line) =>
        line.Contains("Entity Name:", StringComparison.OrdinalIgnoreCase)
        || line.Contains("Entity's Display Name:", StringComparison.OrdinalIgnoreCase)
        || line.Contains("Player Name:", StringComparison.OrdinalIgnoreCase)
        || line.Contains("Player UUID:", StringComparison.OrdinalIgnoreCase);

    private static string SanitizeLines(IEnumerable<string> lines, string? whitelistJson, string? hostname)
    {
        if (string.IsNullOrWhiteSpace(hostname))
            return "Diagnostic output omitted because the test agent hostname is unavailable for safe redaction.";
        var playerNames = ReadWhitelistNames(whitelistJson);
        if (playerNames is null)
            return "Diagnostic output omitted because the test whitelist cannot be safely redacted.";
        Regex? playerNameRegex = null;
        if (playerNames.Count > 0)
        {
            var alternatives = string.Join("|", playerNames.Select(Regex.Escape));
            playerNameRegex = new Regex(@"\b(?:" + alternatives + @")\b",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking,
                TimeSpan.FromMilliseconds(250));
        }
        return string.Join('\n', lines.Select(line => Redact(line, playerNameRegex, hostname)));
    }

    private static bool IsDiagnosticLine(string line) =>
        line.Contains("WARN", StringComparison.OrdinalIgnoreCase)
        || line.Contains("ERROR", StringComparison.OrdinalIgnoreCase)
        || line.Contains("Exception", StringComparison.OrdinalIgnoreCase)
        || line.Contains("Caused by:", StringComparison.OrdinalIgnoreCase)
        || Regex.IsMatch(line, @"^\s+at\s+", RegexOptions.CultureInvariant);

    private static bool ContainsPlayerActivity(string line) =>
        line.Contains(" joined the game", StringComparison.OrdinalIgnoreCase)
        || line.Contains(" left the game", StringComparison.OrdinalIgnoreCase)
        || line.Contains("logged in with entity id", StringComparison.OrdinalIgnoreCase)
        || line.Contains("UUID of player", StringComparison.OrdinalIgnoreCase)
        || line.Contains("failed to verify username", StringComparison.OrdinalIgnoreCase)
        || line.Contains("disconnecting player", StringComparison.OrdinalIgnoreCase)
        || line.Contains("lost connection:", StringComparison.OrdinalIgnoreCase)
        || line.Contains("GameProfile", StringComparison.OrdinalIgnoreCase)
        || Regex.IsMatch(line, @"\]\s*<[^>]{1,32}>\s", RegexOptions.CultureInvariant);

    private static string Redact(string line, Regex? playerNameRegex, string? hostname)
    {
        if (!string.IsNullOrWhiteSpace(hostname))
            line = line.Replace(hostname, "[host]", StringComparison.OrdinalIgnoreCase);
        if (playerNameRegex is not null)
            line = playerNameRegex.Replace(line, "[player]");
        line = EmailRegex().Replace(line, "[email]");
        line = Ipv4Regex().Replace(line, "[ip]");
        line = Ipv6Regex().Replace(line, match =>
            IPAddress.TryParse(match.Value, out var address) && address.AddressFamily == AddressFamily.InterNetworkV6
                ? "[ip]"
                : match.Value);
        line = UuidRegex().Replace(line, "[uuid]");
        line = BearerRegex().Replace(line, "Bearer [redacted]");
        line = SecretRegex().Replace(line, "$1$2\"[redacted]\"");
        line = JwtRegex().Replace(line, "[jwt-redacted]");
        line = LumoraKeyRegex().Replace(line, "[redacted-key]");
        line = WindowsUserPathRegex().Replace(line, @"C:\Users\[redacted]");
        line = LinuxHomePathRegex().Replace(line, "/home/[redacted]");
        return line.Length > 500 ? line[..500] : line;
    }

    private static IReadOnlyList<string>? ReadWhitelistNames(string? whitelistJson)
    {
        if (whitelistJson is null)
            return null;
        if (string.IsNullOrWhiteSpace(whitelistJson) || whitelistJson.Length > MaxWhitelistJsonCharacters)
            return null;
        try
        {
            using var document = JsonDocument.Parse(whitelistJson);
            if (document.RootElement.ValueKind != JsonValueKind.Array)
                return null;

            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var entries = 0;
            foreach (var item in document.RootElement.EnumerateArray())
            {
                if (++entries > MaxWhitelistEntries)
                    return null;
                if (item.ValueKind != JsonValueKind.Object || !item.TryGetProperty("name", out var value))
                    return null;
                if (value.ValueKind != JsonValueKind.String)
                    return null;
                var name = value.GetString();
                if (string.IsNullOrWhiteSpace(name) || name.Length > MaxWhitelistNameLength)
                    return null;
                names.Add(name);
                if (names.Count > MaxWhitelistNames)
                    return null;
            }
            return names.ToArray();
        }
        catch (JsonException)
        {
            return null;
        }
    }

    [GeneratedRegex(@"\b[A-Z0-9._%+-]+@[A-Z0-9.-]+\.[A-Z]{2,}\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex EmailRegex();

    [GeneratedRegex(@"\b(?:\d{1,3}\.){3}\d{1,3}\b", RegexOptions.CultureInvariant)]
    private static partial Regex Ipv4Regex();

    [GeneratedRegex(@"(?i)(?<![0-9a-f:])(?:[0-9a-f]{0,4}:){2,7}[0-9a-f]{0,4}(?![0-9a-f:])", RegexOptions.CultureInvariant)]
    private static partial Regex Ipv6Regex();

    [GeneratedRegex(@"\b[0-9a-f]{8}-(?:[0-9a-f]{4}-){3}[0-9a-f]{12}\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex UuidRegex();

    [GeneratedRegex("""(?i)\b(password|passwd|(?:access|refresh|id|session|auth)[_-]?token|token|(?:client|shared)[_-]?secret|secret|api[_-]?key|rcon\.password|authorization|credential)\b(["']?\s*[:=]\s*)(?:"(?:\\.|[^"\\])*"|'(?:\\.|[^'\\])*'|[^\s,;]+)""", RegexOptions.CultureInvariant)]
    private static partial Regex SecretRegex();

    [GeneratedRegex(@"\beyJ[A-Za-z0-9_-]{8,}\.[A-Za-z0-9_-]{8,}\.[A-Za-z0-9_-]{8,}\b", RegexOptions.CultureInvariant)]
    private static partial Regex JwtRegex();

    [GeneratedRegex(@"(?i)\bBearer\s+[^\s,;]+", RegexOptions.CultureInvariant)]
    private static partial Regex BearerRegex();

    [GeneratedRegex(@"\blmc_[A-Za-z0-9_-]{24,}\b", RegexOptions.CultureInvariant)]
    private static partial Regex LumoraKeyRegex();

    [GeneratedRegex(@"(?i)[A-Z]:\\Users\\[^\\\s]+", RegexOptions.CultureInvariant)]
    private static partial Regex WindowsUserPathRegex();

    [GeneratedRegex(@"/(?:home|Users)/[^/\s]+", RegexOptions.CultureInvariant)]
    private static partial Regex LinuxHomePathRegex();

    [GeneratedRegex(@"(?i)^crash-\d{4}-\d{2}-\d{2}_\d{2}\.\d{2}\.\d{2}-server\.txt$", RegexOptions.CultureInvariant)]
    private static partial Regex CrashReportNameRegex();
}
