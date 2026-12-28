using System.Security.Claims;
using System.Threading.Channels;
using Lumora.Auth.Core.Entities;
using Lumora.Auth.Data;
using Microsoft.EntityFrameworkCore;

namespace Lumora.Auth.Web.Security;

/// <summary>
/// Security journal. Writes are queued and stored in the background so a request never waits for them;
/// events older than 90 days are removed daily.
/// </summary>
public sealed class AuditService(IDbContextFactory<LumoraDbContext> dbFactory, ILogger<AuditService> logger) : BackgroundService
{
    public static readonly TimeSpan Retention = TimeSpan.FromDays(90);
    public const int QueueCapacity = 10_000;

    private long _droppedEvents;
    private long _unpersistedEvents;
    private int _inFlightEvents;

    public sealed record QueueStatus(int Capacity, int Pending, long DroppedEvents, long UnpersistedEvents);

    public QueueStatus Status => new(QueueCapacity, _queue.Reader.Count + Volatile.Read(ref _inFlightEvents),
        Interlocked.Read(ref _droppedEvents), Interlocked.Read(ref _unpersistedEvents));

    private readonly Channel<AuditEvent> _queue = Channel.CreateBounded<AuditEvent>(
        new BoundedChannelOptions(QueueCapacity) { FullMode = BoundedChannelFullMode.Wait });

    public void Log(string action, bool success = true, string? userId = null, string? userName = null, string? ip = null, string? details = null)
    {
        var auditEvent = new AuditEvent
        {
            Action = action,
            Success = success,
            UserId = userId,
            UserName = Trim(userName, 256),
            Ip = ip,
            Details = Trim(details, 2000),
        };
        if (!_queue.Writer.TryWrite(auditEvent))
        {
            var dropped = Interlocked.Increment(ref _droppedEvents);
            if (dropped == 1 || dropped % 100 == 0)
                logger.LogCritical("Audit queue is full; security events are being dropped. TotalDropped={TotalDropped}", dropped);
        }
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

    /// <summary>Waits until queued events are stored (tests).</summary>
    public async Task FlushAsync()
    {
        for (var i = 0; i < 200 && Status.Pending > 0; i++)
            await Task.Delay(50);
        if (Status.Pending > 0)
            throw new TimeoutException($"Audit queue still has {Status.Pending} pending events after the flush timeout.");
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var nextCleanup = DateTimeOffset.UtcNow;
        var batch = new List<AuditEvent>();
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    if (batch.Count == 0)
                        await _queue.Reader.WaitToReadAsync(stoppingToken);
                    while (batch.Count < 200 && _queue.Reader.TryRead(out var e))
                        batch.Add(e);
                    if (batch.Count == 0)
                        continue;
                    Volatile.Write(ref _inFlightEvents, batch.Count);

                    await using var db = await dbFactory.CreateDbContextAsync(stoppingToken);
                    db.AuditEvents.AddRange(batch);
                    await db.SaveChangesAsync(stoppingToken);
                    batch.Clear();
                    Volatile.Write(ref _inFlightEvents, 0);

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
                    logger.LogError(e, "Failed to write audit events; retaining batch for retry. PendingBatch={PendingBatch}", batch.Count);
                    await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken);
                }
            }
        }
        finally
        {
            var unconfirmed = batch.Count;
            while (_queue.Reader.TryRead(out _))
                unconfirmed++;
            Volatile.Write(ref _inFlightEvents, 0);
            if (unconfirmed > 0)
            {
                var total = Interlocked.Add(ref _unpersistedEvents, unconfirmed);
                logger.LogError("Audit worker stopped with unpersisted events. UnpersistedAtStop={UnpersistedAtStop} TotalUnpersisted={TotalUnpersisted}",
                    unconfirmed, total);
            }
        }
    }

    private static string? Trim(string? s, int max) => s is null || s.Length <= max ? s : s[..max];
}
