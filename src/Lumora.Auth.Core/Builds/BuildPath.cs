using Lumora.Contracts;

namespace Lumora.Auth.Core.Builds;

/// <summary>Rules for file paths inside a build (relative to the game folder).</summary>
public static class BuildPath
{
    /// <summary>Folders/files the launcher manages itself and builds must not ship.</summary>
    private static readonly string[] Reserved = ["saves", "screenshots", "logs", "crash-reports", "servers.dat", "launcher_profiles.json", ".lumora"];

    /// <summary>
    /// Normalizes to forward slashes without leading "./" or "/". Returns null when the path is unsafe
    /// (absolute, contains "..", empty segments, platform-invalid names or invalid characters) or reserved.
    /// </summary>
    public static string? Normalize(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return null;
        var p = path.Trim().Replace('\\', '/');
        while (p.StartsWith("./", StringComparison.Ordinal))
            p = p[2..];
        p = p.TrimStart('/');
        if (p.Length == 0 || p.Length > 400 || p.Contains(':'))
            return null;

        var segments = p.Split('/');
        foreach (var s in segments)
        {
            if (s.Length == 0 || s == "." || s == ".." || s.Trim() != s || s[^1] == '.')
                return null;
            if (s.IndexOfAny(['<', '>', '"', '|', '?', '*']) >= 0 || s.Any(char.IsControl))
                return null;
            if (IsWindowsDeviceName(s))
                return null;
        }
        if (Reserved.Contains(segments[0], StringComparer.OrdinalIgnoreCase))
            return null;
        return string.Join('/', segments);
    }

    private static bool IsWindowsDeviceName(string segment)
    {
        var name = segment.Split('.', 2)[0];
        if (name.Equals("CON", StringComparison.OrdinalIgnoreCase)
            || name.Equals("PRN", StringComparison.OrdinalIgnoreCase)
            || name.Equals("AUX", StringComparison.OrdinalIgnoreCase)
            || name.Equals("NUL", StringComparison.OrdinalIgnoreCase)
            || name.Equals("CONIN$", StringComparison.OrdinalIgnoreCase)
            || name.Equals("CONOUT$", StringComparison.OrdinalIgnoreCase))
            return true;

        return name.Length == 4
            && (name.StartsWith("COM", StringComparison.OrdinalIgnoreCase)
                || name.StartsWith("LPT", StringComparison.OrdinalIgnoreCase))
            && name[3] is >= '1' and <= '9' or '\u00B9' or '\u00B2' or '\u00B3';
    }

    /// <summary>Joins a folder and a file name and normalizes the result.</summary>
    public static string? Combine(string? folder, string fileName)
    {
        var name = System.IO.Path.GetFileName(fileName.Replace('\\', '/'));
        return Normalize(string.IsNullOrWhiteSpace(folder) ? name : folder.Trim().TrimEnd('/', '\\') + "/" + name);
    }

    /// <summary>Rejects duplicate paths and file/directory prefix collisions for one install target.</summary>
    public static void ValidateUniqueFileTree(IEnumerable<string?> paths)
    {
        var normalizedPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var path in paths)
        {
            var normalized = Normalize(path);
            if (normalized is null || !string.Equals(normalized, path, StringComparison.Ordinal))
                throw new InvalidDataException($"Build file path is invalid or not normalized: '{path}'.");
            if (!normalizedPaths.Add(normalized))
                throw new InvalidDataException($"Build contains a duplicate file path: '{normalized}'.");
        }

        foreach (var path in normalizedPaths)
        {
            for (var separator = path.IndexOf('/'); separator >= 0; separator = path.IndexOf('/', separator + 1))
            {
                if (normalizedPaths.Contains(path[..separator]))
                    throw new InvalidDataException($"Build file path conflicts with a nested path: '{path}'.");
            }
        }
    }

    /// <summary>Default install mode and side for a newly added file.</summary>
    public static (FileSide Side, FileInstallMode Mode) Defaults(string path)
    {
        var lower = path.ToLowerInvariant();
        if (lower.StartsWith("shaderpacks/") || lower.StartsWith("resourcepacks/"))
            return (FileSide.Client, FileInstallMode.OptionalOn);
        return (FileSide.Both, FileInstallMode.Required);
    }
}
