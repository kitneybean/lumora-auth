using System.Security.Cryptography;
using System.Text.Json;

namespace Lumora.Shared.Sync;

/// <summary>
/// Remembers SHA-1 of instance files by size and modification time, so a launch does not
/// re-hash hundreds of mods every time.
/// </summary>
public sealed class FileHashIndex
{
    private const int MaxIndexBytes = 8 * 1024 * 1024;
    private const int MaxIndexEntries = 100_000;
    private const int MaxIndexedPathCharacters = 4096;
    private sealed record Entry(long Size, long ModifiedTicks, long CreatedTicks, string Sha1);
    private sealed class IndexTooLargeException : IOException { }

    private sealed class BoundedWriteStream(Stream inner, long limit) : Stream
    {
        private long _written;

        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => _written;
        public override long Position { get => _written; set => throw new NotSupportedException(); }

        private void Reserve(int count)
        {
            if (count < 0 || count > limit - _written)
                throw new IndexTooLargeException();
            _written += count;
        }

        public override void Flush() => inner.Flush();
        public override Task FlushAsync(CancellationToken cancellationToken) => inner.FlushAsync(cancellationToken);
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count)
        {
            Reserve(count);
            try { inner.Write(buffer, offset, count); }
            catch { _written -= count; throw; }
        }

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            Reserve(buffer.Length);
            try { inner.Write(buffer); }
            catch { _written -= buffer.Length; throw; }
        }

        public override void WriteByte(byte value)
        {
            Reserve(1);
            try { inner.WriteByte(value); }
            catch { _written--; throw; }
        }

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            Reserve(buffer.Length);
            try { await inner.WriteAsync(buffer, cancellationToken); }
            catch { _written -= buffer.Length; throw; }
        }

        public override async Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            Reserve(count);
            try { await inner.WriteAsync(buffer, offset, count, cancellationToken); }
            catch { _written -= count; throw; }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
                inner.Flush();
            base.Dispose(disposing);
        }
    }

    private readonly string _root;
    private readonly string _indexPath;
    private readonly Dictionary<string, Entry> _entries;

    public FileHashIndex(string instanceRoot, string indexPath)
    {
        _root = instanceRoot;
        _indexPath = indexPath;
        try
        {
            _entries = ReadEntries(indexPath);
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            _entries = [];
        }
    }

    private static Dictionary<string, Entry> ReadEntries(string path)
    {
        if (!File.Exists(path))
            return [];
        var attributes = File.GetAttributes(path);
        if ((attributes & FileAttributes.ReparsePoint) != 0)
            return [];

        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: false);
        if (stream.Length is < 0 or > MaxIndexBytes)
            return [];
        var bytes = new byte[(int)stream.Length];
        stream.ReadExactly(bytes);
        if (stream.ReadByte() != -1)
            return [];

        var entries = JsonSerializer.Deserialize<Dictionary<string, Entry>>(bytes);
        if (entries is null || entries.Count > MaxIndexEntries)
            return [];

        foreach (var (pathKey, entry) in entries.ToArray())
        {
            if (string.IsNullOrWhiteSpace(pathKey) || pathKey.Length > MaxIndexedPathCharacters
                || entry is null || entry.Size < 0 || !IsSha1(entry.Sha1))
                entries.Remove(pathKey);
        }
        return entries;
    }

    private static bool IsSha1(string? value) =>
        value is { Length: 40 } && value.All(Uri.IsHexDigit);

    /// <summary>SHA-1 of the file at a relative path, or null if it does not exist.</summary>
    public string? Sha1Of(string relativePath)
    {
        var full = Path.Combine(_root, relativePath);
        var info = new FileInfo(full);
        if (!info.Exists)
            return null;
        if (_entries.TryGetValue(relativePath, out var e)
            && e.Size == info.Length
            && e.ModifiedTicks == info.LastWriteTimeUtc.Ticks
            && e.CreatedTicks == info.CreationTimeUtc.Ticks)
            return e.Sha1;

        string sha1;
        using (var stream = info.OpenRead())
            sha1 = Convert.ToHexStringLower(SHA1.HashData(stream));
        RememberEntry(relativePath, new Entry(info.Length, info.LastWriteTimeUtc.Ticks, info.CreationTimeUtc.Ticks, sha1));
        return sha1;
    }

    public void Forget(string relativePath) => _entries.Remove(relativePath);

    /// <summary>Stores a hash already verified by the caller, avoiding a redundant full-file hash next sync.</summary>
    public void Remember(string relativePath, string sha1)
    {
        var full = Path.Combine(_root, relativePath);
        var info = new FileInfo(full);
        if (!info.Exists)
            return;
        RememberEntry(relativePath, new Entry(info.Length, info.LastWriteTimeUtc.Ticks, info.CreationTimeUtc.Ticks, sha1));
    }

    private void RememberEntry(string relativePath, Entry entry)
    {
        if (relativePath.Length > MaxIndexedPathCharacters
            || (!_entries.ContainsKey(relativePath) && _entries.Count >= MaxIndexEntries))
            return;
        _entries[relativePath] = entry;
    }

    public void Save()
    {
        var directory = Path.GetDirectoryName(_indexPath)!;
        Directory.CreateDirectory(directory);
        var temporary = Path.Combine(directory, Path.GetFileName(_indexPath) + ".tmp-" + Guid.NewGuid().ToString("N"));
        try
        {
            using (var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            using (var bounded = new BoundedWriteStream(file, MaxIndexBytes))
            {
                try { JsonSerializer.Serialize(bounded, _entries); }
                catch (IndexTooLargeException)
                {
                    File.Delete(_indexPath);
                    return;
                }
            }
            File.Move(temporary, _indexPath, overwrite: true);
        }
        finally
        {
            try { File.Delete(temporary); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    public static string FileSha1(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexStringLower(SHA1.HashData(stream));
    }
}
