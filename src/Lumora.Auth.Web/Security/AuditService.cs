using System.Security.Claims;
using Lumora.Auth.Core.Entities;
using Lumora.Auth.Data;
using Microsoft.EntityFrameworkCore;

namespace Lumora.Auth.Web.Security;

/// <summary>
/// Security journal. Each event is durably spooled before Log returns, then persisted in the background;
/// events older than 90 days are removed daily.
/// </summary>
public sealed class AuditService(
    IDbContextFactory<LumoraDbContext> dbFactory,
    AuditSpool spool,
    ILogger<AuditService> logger) : BackgroundService
{
    public static readonly TimeSpan Retention = TimeSpan.FromDays(90);
    public const int QueueCapacity = AuditSpool.MaximumPendingEvents;

    private long _droppedEvents;
    private readonly SemaphoreSlim _wake = new(0, 1);

    public sealed record QueueStatus(int Capacity, int Pending, long DroppedEvents, long UnpersistedEvents);

    public QueueStatus Status => new(spool.Capacity, spool.PendingCount,
        Interlocked.Read(ref _droppedEvents), 0);

    public void Log(string action, bool success = true, string? userId = null, string? userName = null, string? ip = null, string? details = null)
    {
        var auditEvent = new AuditEvent
        {
            Action = Trim(action, 64) ?? string.Empty,
            Success = success,
            UserId = userId,
            UserName = Trim(userName, 256),
            Ip = Trim(ip, 64),
            Details = Trim(details, 2000),
        };
        if (!spool.TryAppend(auditEvent))
        {
            var dropped = Interlocked.Increment(ref _droppedEvents);
            if (dropped == 1 || dropped % 100 == 0)
                logger.LogCritical("Audit spool is full or unavailable; security events are being dropped. TotalDropped={TotalDropped}", dropped);
            return;
        }

        try { _wake.Release(); }
        catch (SemaphoreFullException) { }
    }

    /// <summary>Logs with the user and IP of the current request.</summary>
    public void Log(HttpContext? http, string action, bool success = true, string? details = null, string? userName = null)
    {
        var user = http?.User;
        Log(action, success,
            user?.FindFirstValue(ClaimTypes.NameIdentifier),
            userName ?? user?.Identity?.Name,
            http is null ? null : ClientIp.Of(http)?.ToString(),
            details);
    }

    /// <summary>Logs from Blazor components, where only the user principal is at hand.</summary>
    public void Log(ClaimsPrincipal? user, string action, bool success = true, string? details = null) =>
        Log(action, success, user?.FindFirstValue(ClaimTypes.NameIdentifier), user?.Identity?.Name, null, details);

    /// <summary>Waits until all durable spool entries are stored.</summary>
    public async Task FlushAsync()
    {
        for (var i = 0; i < 200 && spool.PendingCount > 0; i++)
            await Task.Delay(50);
        if (spool.PendingCount > 0)
            throw new TimeoutException($"Audit spool still has {spool.PendingCount} pending events after the flush timeout.");
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var nextCleanup = DateTimeOffset.UtcNow;
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    var batch = spool.ReadBatch(200);
                    if (batch.Count == 0)
                    {
                        await _wake.WaitAsync(stoppingToken);
                        continue;
                    }
                    await using var db = await dbFactory.CreateDbContextAsync(stoppingToken);
                    var spoolIds = batch.Select(item => item.Event.SpoolId!.Value).ToArray();
                    var alreadyPersisted = await db.AuditEvents.AsNoTracking()
                        .Where(a => a.SpoolId.HasValue && spoolIds.Contains(a.SpoolId.Value))
                        .Select(a => a.SpoolId!.Value)
                        .ToListAsync(stoppingToken);
                    var knownIds = alreadyPersisted.ToHashSet();
                    db.AuditEvents.AddRange(batch.Where(item => !knownIds.Contains(item.Event.SpoolId!.Value))
                        .Select(item => item.Event));
                    if (knownIds.Count < batch.Count)
                        await db.SaveChangesAsync(stoppingToken);

                    foreach (var item in batch)
                        spool.Remove(item);

                    if (DateTimeOffset.UtcNow >= nextCleanup)
                    {
                        var cutoff = DateTimeOffset.UtcNow - Retention;
                        await db.AuditEvents.Where(a => a.At < cutoff).ExecuteDeleteAsync(stoppingToken);
                        nextCleanup = DateTimeOffset.UtcNow.AddDays(1);
                    }
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception e)
                {
                    logger.LogError(e, "Failed to persist durable audit spool; events remain on disk for retry. Pending={Pending}", spool.PendingCount);
                    await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken);
                }
            }
        }
        finally
        {
            var pending = spool.PendingCount;
            if (pending > 0)
                logger.LogWarning("Audit worker stopped with durable events retained on disk. Pending={Pending}", pending);
        }
    }

    private static string? Trim(string? s, int max) => s is null || s.Length <= max ? s : s[..max];
}
