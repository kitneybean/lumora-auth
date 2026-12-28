using System.Security.Cryptography;

namespace Lumora.Auth.Web.Builds;

/// <summary>Content-addressed storage of build files (mods, configs) by SHA-1.</summary>
public sealed class BuildFileStore(LumoraPaths paths)
{
    public static bool IsSha1(string? value) =>
        value is { Length: 40 } && value.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');

    public string PathOf(string sha1) => paths.BuildFile(sha1);

    public bool Exists(string sha1)
    {
        if (!IsSha1(sha1))
            return false;
        try
        {
            var attributes = File.GetAttributes(PathOf(sha1));
            return (attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) == 0;
        }
        catch (FileNotFoundException) { return false; }
        catch (DirectoryNotFoundException) { return false; }
    }

    /// <summary>Copies the stream into the store and returns its SHA-1 and size.</summary>
    public async Task<(string Sha1, long Size)> SaveAsync(
        Stream source, CancellationToken ct = default, long maxBytes = long.MaxValue, IProgress<long>? progress = null,
        long? expectedBytes = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(maxBytes);
        if (expectedBytes is < 0 || expectedBytes > maxBytes)
            throw new ArgumentOutOfRangeException(nameof(expectedBytes));
        Directory.CreateDirectory(paths.Temp);
        var tmp = Path.Combine(paths.Temp, Guid.NewGuid().ToString("N"));
        string sha1;
        long size;
        try
        {
            using (var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA1))
            await using (var target = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                bufferSize: 81920, FileOptions.Asynchronous | FileOptions.SequentialScan))
            {
                var buffer = new byte[81920];
                int read;
                size = 0;
                while ((read = await source.ReadAsync(buffer, ct)) > 0)
                {
                    if (read > maxBytes - size)
                        throw new InvalidDataException($"File exceeds the configured limit of {maxBytes} bytes.");
                    hash.AppendData(buffer, 0, read);
                    await target.WriteAsync(buffer.AsMemory(0, read), ct);
                    size += read;
                    progress?.Report(size);
                }
                if (expectedBytes is { } expected && size != expected)
                    throw new InvalidDataException($"File ended at {size} bytes; expected {expected} bytes.");
                sha1 = Convert.ToHexStringLower(hash.GetHashAndReset());
            }

            var final = PathOf(sha1);
            if (await ExistingBlobMatchesAsync(final, sha1, size, ct))
                return (sha1, size);
            Directory.CreateDirectory(Path.GetDirectoryName(final)!);
            // Replace an invalid/stale blob atomically. Concurrent writers for the same
            // SHA-1 contain identical bytes, so the last replacement is still valid.
            File.Move(tmp, final, overwrite: true);
            return (sha1, size);
        }
        finally
        {
            if (File.Exists(tmp))
                File.Delete(tmp);
        }
    }

    private static async Task<bool> ExistingBlobMatchesAsync(string path, string expectedSha1, long expectedSize, CancellationToken ct)
    {
        FileAttributes attributes;
        try { attributes = File.GetAttributes(path); }
        catch (FileNotFoundException) { return false; }
        catch (DirectoryNotFoundException) { return false; }
        if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
            return false;

        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 81920,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        if (stream.Length != expectedSize)
            return false;
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA1);
        var buffer = new byte[81920];
        int read;
        while ((read = await stream.ReadAsync(buffer, ct)) > 0)
            hash.AppendData(buffer, 0, read);
        var actualSha1 = Convert.ToHexStringLower(hash.GetHashAndReset());
        return string.Equals(actualSha1, expectedSha1, StringComparison.Ordinal);
    }
}
