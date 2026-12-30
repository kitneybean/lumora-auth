using System.Text.Json;
using Lumora.Auth.Core.Entities;

namespace Lumora.Auth.Web.Security;

/// <summary>Small, bounded, private write-through spool for audit events awaiting database persistence.</summary>
public sealed class AuditSpool
{
    public const int MaximumPendingEvents = 10_000;
    public const long MaximumPendingBytes = 256L * 1024 * 1024;

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private readonly object _gate = new();
    private readonly string _directory;
    private readonly int _maximumPendingEvents;
    private readonly long _maximumPendingBytes;
    private int _pendingEvents;
    private long _pendingBytes;

    public AuditSpool(LumoraPaths paths) : this(paths.AuditSpool) { }

    public AuditSpool(string directory, int maximumPendingEvents = MaximumPendingEvents,
        long maximumPendingBytes = MaximumPendingBytes)
    {
        if (maximumPendingEvents < 1 || maximumPendingBytes < 1)
            throw new ArgumentOutOfRangeException(nameof(maximumPendingEvents));
        _maximumPendingEvents = maximumPendingEvents;
        _maximumPendingBytes = maximumPendingBytes;
        _directory = Path.GetFullPath(directory);
        Directory.CreateDirectory(_directory);
        var attributes = File.GetAttributes(_directory);
        if ((attributes & FileAttributes.ReparsePoint) != 0)
            throw new InvalidOperationException("Audit spool directory must not be a symbolic link or reparse point.");
        if (OperatingSystem.IsLinux())
            File.SetUnixFileMode(_directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

        foreach (var temporary in Directory.EnumerateFiles(_directory, ".*.tmp", SearchOption.TopDirectoryOnly))
        {
            var temporaryAttributes = File.GetAttributes(temporary);
            if ((temporaryAttributes & FileAttributes.ReparsePoint) != 0 || (temporaryAttributes & FileAttributes.Directory) != 0)
                throw new InvalidOperationException("Audit spool contains an unsafe temporary entry.");
            File.Delete(temporary);
        }

        var files = Directory.EnumerateFiles(_directory, "*.json", SearchOption.TopDirectoryOnly).ToArray();
        foreach (var file in files)
        {
            var fileAttributes = File.GetAttributes(file);
            if ((fileAttributes & FileAttributes.ReparsePoint) != 0 || (fileAttributes & FileAttributes.Directory) != 0)
                throw new InvalidOperationException("Audit spool contains an unsafe entry.");
            if (OperatingSystem.IsLinux())
                File.SetUnixFileMode(file, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
        _pendingEvents = files.Length;
        _pendingBytes = files.Sum(file => new FileInfo(file).Length);
    }

    public int Capacity => _maximumPendingEvents;

    public int PendingCount
    {
        get { lock (_gate) return _pendingEvents; }
    }

    public bool TryAppend(AuditEvent auditEvent)
    {
        lock (_gate)
        {
            if (_pendingEvents >= _maximumPendingEvents)
                return false;

            var spoolId = Guid.NewGuid();
            var record = new SpoolRecord(1, spoolId, auditEvent.At, auditEvent.Action, auditEvent.Success,
                auditEvent.UserId, auditEvent.UserName, auditEvent.Ip, auditEvent.Details);
            var payload = JsonSerializer.SerializeToUtf8Bytes(record, JsonOptions);
            if (_pendingBytes + payload.Length > _maximumPendingBytes)
                return false;

            var stem = $"{auditEvent.At.UtcTicks:D19}-{spoolId:N}";
            var temporary = Path.Combine(_directory, $".{stem}.tmp");
            var destination = Path.Combine(_directory, $"{stem}.json");
            try
            {
                var options = new FileStreamOptions
                {
                    Mode = FileMode.CreateNew,
                    Access = FileAccess.Write,
                    Share = FileShare.None,
                    Options = FileOptions.WriteThrough,
                };
                if (OperatingSystem.IsLinux())
                    options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
                using (var stream = new FileStream(temporary, options))
                {
                    stream.Write(payload);
                    stream.Flush(flushToDisk: true);
                }
                File.Move(temporary, destination);
                _pendingEvents++;
                _pendingBytes += payload.Length;
                auditEvent.SpoolId = spoolId;
                return true;
            }
            catch (IOException)
            {
                TryDelete(temporary);
                return false;
            }
            catch (UnauthorizedAccessException)
            {
                TryDelete(temporary);
                return false;
            }
        }
    }

    public IReadOnlyList<PendingAuditEvent> ReadBatch(int maximum)
    {
        lock (_gate)
        {
            return Directory.EnumerateFiles(_directory, "*.json", SearchOption.TopDirectoryOnly)
                .Order(StringComparer.Ordinal)
                .Take(maximum)
                .Select(path =>
                {
                    var attributes = File.GetAttributes(path);
                    if ((attributes & FileAttributes.ReparsePoint) != 0 || (attributes & FileAttributes.Directory) != 0)
                        throw new InvalidDataException("Audit spool contains an unsafe entry.");
                    var record = JsonSerializer.Deserialize<SpoolRecord>(File.ReadAllBytes(path), JsonOptions)
                        ?? throw new InvalidDataException("Audit spool entry is empty.");
                    if (record.Version != 1 || record.Id == Guid.Empty || string.IsNullOrWhiteSpace(record.Action) || record.Action.Length > 64
                        || record.UserId?.Length > 64 || record.UserName?.Length > 256 || record.Ip?.Length > 64
                        || record.Details?.Length > 2000)
                        throw new InvalidDataException("Audit spool entry is invalid.");
                    return new PendingAuditEvent(path, new AuditEvent
                    {
                        SpoolId = record.Id,
                        At = record.At,
                        Action = record.Action,
                        Success = record.Success,
                        UserId = record.UserId,
                        UserName = record.UserName,
                        Ip = record.Ip,
                        Details = record.Details,
                    });
                })
                .ToArray();
        }
    }

    public void Remove(PendingAuditEvent pending)
    {
        lock (_gate)
        {
            if (!File.Exists(pending.Path))
                return;
            var length = new FileInfo(pending.Path).Length;
            File.Delete(pending.Path);
            _pendingEvents = Math.Max(0, _pendingEvents - 1);
            _pendingBytes = Math.Max(0, _pendingBytes - length);
        }
    }

    private static void TryDelete(string path)
    {
        try { File.Delete(path); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private sealed record SpoolRecord(int Version, Guid Id, DateTimeOffset At, string Action, bool Success,
        string? UserId, string? UserName, string? Ip, string? Details);

    public sealed record PendingAuditEvent(string Path, AuditEvent Event);
}
