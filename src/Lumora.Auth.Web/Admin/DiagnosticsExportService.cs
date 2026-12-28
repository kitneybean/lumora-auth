using System.Diagnostics;
using System.Reflection;
using Lumora.Auth.Core.Entities;
using Lumora.Auth.Data;
using Lumora.Auth.Web.Agents;
using Lumora.Auth.Web.Security;
using Lumora.Contracts;
using Microsoft.EntityFrameworkCore;

namespace Lumora.Auth.Web.Admin;

/// <summary>Builds a shareable operational snapshot without account data, console output, or raw audit details.</summary>
public sealed class DiagnosticsExportService(
    IDbContextFactory<LumoraDbContext> dbFactory,
    AgentConnectionManager connections,
    AuditService audit,
    IHostEnvironment environment,
    TimeProvider time)
{
    private const int MaxAgents = 256;
    private const int MaxServers = 2048;
    private const int MaxPendingMigrations = 256;

    public sealed record AgentSnapshot(Guid Id, bool Online, string? Version, string? Os, int? CpuCount,
        long? MemoryTotalMb, long? DiskFreeMb, double? CpuPercent, long? MemoryUsedMb,
        int ServerCount, double? HeartbeatAgeSeconds);

    public sealed record ServerSnapshot(Guid Id, Guid? OperationId, bool IsTest, bool Enabled, bool AgentOnline,
        string? RuntimeState, string? Activity, int? ProgressPercent, Guid? BuildId,
        int? DraftRevision, int? PublishedRevision, int? InstalledRevision,
        bool HasLastError, string? ErrorCategory, double? CpuPercent, long? MemoryMb, long? DiskUsedMb,
        IReadOnlyList<OperationTraceSnapshot> RecentOperations);

    public sealed record OperationTraceSnapshot(DateTimeOffset At, Guid OperationId, string Operation, string Outcome);

    public sealed record TestSnapshot(Guid? OperationId, Guid BuildId, Guid TestServerId, int DraftRevision, bool Passed,
        DateTimeOffset StartedAt, DateTimeOffset CompletedAt, string? FailureCategory, string? FailureStage);

    public sealed record AuditSnapshot(DateTimeOffset At, string Action, bool Success, Guid? OperationId);

    public sealed record OperationEventSnapshot(DateTimeOffset At, string Action, bool Success, Guid OperationId);

    public sealed record Snapshot(DateTimeOffset GeneratedAt, string AppVersion, string? ImageRevision, string Environment,
        string Os, string Framework, double ProcessUptimeSeconds, long ProcessMemoryMb,
        bool DatabaseReachable, int? PendingMigrationCount, IReadOnlyList<string> PendingMigrations,
        IReadOnlyList<AgentSnapshot> Agents, IReadOnlyList<ServerSnapshot> Servers,
        IReadOnlyList<TestSnapshot> RecentTests, IReadOnlyList<AuditSnapshot> RecentFailedActions,
        IReadOnlyList<OperationEventSnapshot> RecentOperationEvents,
        AuditService.QueueStatus AuditQueue,
        IReadOnlyList<string> TruncatedSections,
        string ExcludedData);

    private sealed record AgentSource(Guid Id, string? Version, int CpuCount, long MemoryMb, int ServerCount);
    private sealed record ServerSource(Guid Id, Guid? AgentId, bool IsTestInstance, bool IsEnabled,
        Guid? GameBuildId, int? DraftRevision, int? PublishedRevision);

    public async Task<Snapshot> CreateAsync(CancellationToken ct = default)
    {
        var now = time.GetUtcNow();
        using var process = Process.GetCurrentProcess();
        var appVersion = Assembly.GetEntryAssembly()?.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
            ?? Assembly.GetEntryAssembly()?.GetName().Version?.ToString() ?? "unknown";

        var databaseReachable = false;
        int? pendingMigrationCount = null;
        IReadOnlyList<string> pendingMigrations = [];
        List<AgentSource> agents = [];
        List<ServerSource> servers = [];
        List<BuildTestRun> tests = [];
        List<AuditSource> failedActions = [];
        List<AuditSource> operationEvents = [];
        var truncatedSections = new List<string>();
        try
        {
            await using var db = await dbFactory.CreateDbContextAsync(ct);
            databaseReachable = await db.Database.CanConnectAsync(ct);
            if (databaseReachable)
            {
                var allPendingMigrations = (await db.Database.GetPendingMigrationsAsync(ct)).ToArray();
                pendingMigrationCount = allPendingMigrations.Length;
                pendingMigrations = allPendingMigrations.Take(MaxPendingMigrations).ToArray();
                if (allPendingMigrations.Length > MaxPendingMigrations)
                    truncatedSections.Add("pendingMigrations");

                var agentRows = await db.Agents.AsNoTracking().OrderByDescending(a => a.LastSeenAt != null)
                    .ThenByDescending(a => a.LastSeenAt).ThenBy(a => a.Id).Take(MaxAgents + 1)
                    .Select(a => new AgentSource(a.Id, a.Version, a.CpuCount, a.MemoryMb, a.Servers.Count))
                    .ToListAsync(ct);
                if (agentRows.Count > MaxAgents)
                {
                    agentRows.RemoveAt(agentRows.Count - 1);
                    truncatedSections.Add("agents");
                }
                agents = agentRows;

                var serverRows = await db.Servers.AsNoTracking().OrderByDescending(s => s.IsTestInstance)
                    .ThenByDescending(s => s.IsEnabled).ThenBy(s => s.Id).Take(MaxServers + 1)
                    .Select(s => new ServerSource(s.Id, s.AgentId, s.IsTestInstance, s.IsEnabled, s.GameBuildId,
                        s.GameBuild == null ? null : s.GameBuild.DraftRevision,
                        s.GameBuild == null ? null : s.GameBuild.Revision))
                    .ToListAsync(ct);
                if (serverRows.Count > MaxServers)
                {
                    serverRows.RemoveAt(serverRows.Count - 1);
                    truncatedSections.Add("servers");
                }
                servers = serverRows;
                tests = await db.BuildTestRuns.AsNoTracking().OrderByDescending(r => r.CompletedAt).Take(25).ToListAsync(ct);
                failedActions = await db.AuditEvents.AsNoTracking().Where(e => !e.Success)
                    .OrderByDescending(e => e.At).Take(50)
                    .Select(e => new AuditSource(e.At, e.Action, e.Success, e.Details)).ToListAsync(ct);
                operationEvents = await db.AuditEvents.AsNoTracking()
                    .Where(e => e.Details != null && e.Details.Contains("operation:"))
                    .OrderByDescending(e => e.At).Take(100)
                    .Select(e => new AuditSource(e.At, e.Action, e.Success, e.Details)).ToListAsync(ct);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            databaseReachable = false;
            pendingMigrationCount = null;
            pendingMigrations = [];
            agents.Clear();
            servers.Clear();
            tests.Clear();
            failedActions.Clear();
            operationEvents.Clear();
            truncatedSections.Clear();
        }

        var agentSnapshots = agents.Select(agent =>
        {
            var live = connections.Session(agent.Id);
            var online = live is not null;
            return new AgentSnapshot(agent.Id, online, online ? live!.Machine?.AgentVersion : agent.Version,
                online ? live!.Machine?.Os : null, online ? live!.Machine?.CpuCount : agent.CpuCount,
                online ? live!.Machine?.MemoryMb : agent.MemoryMb,
                online ? live!.Machine?.DiskFreeMb : null,
                online ? live!.CpuPercent : null, online ? live!.MemoryUsedMb : null,
                agent.ServerCount, online ? Math.Max(0, (now - live!.LastHeartbeat).TotalSeconds) : null);
        }).ToArray();

        var serverSnapshots = servers.Select(server =>
        {
            var live = server.AgentId is { } agentId ? connections.Session(agentId) : null;
            var status = connections.Status(server.Id, server.AgentId);
            var lastStatus = connections.LastStatus(server.Id);
            var error = status?.LastError;
            return new ServerSnapshot(server.Id, status?.OperationId, server.IsTestInstance, server.IsEnabled, live is not null,
                status?.State.ToString(), ActivityStage(status?.Activity), status?.ProgressPercent,
                server.GameBuildId, server.DraftRevision, server.PublishedRevision,
                status?.InstalledRevision, !string.IsNullOrWhiteSpace(error), ErrorCategory(error),
                status?.CpuPercent, status?.MemoryMb, status?.DiskUsedMb,
                (lastStatus?.RecentOperations ?? []).Where(item => item.OperationId.HasValue)
                    .Select(item => new OperationTraceSnapshot(item.At, item.OperationId!.Value,
                        SafeOperation(item.Operation), SafeOperationOutcome(item.Outcome))).ToArray());
        }).ToArray();

        return new Snapshot(now, appVersion, Environment.GetEnvironmentVariable("LUMORA_IMAGE_REVISION"), environment.EnvironmentName, System.Runtime.InteropServices.RuntimeInformation.OSDescription,
            System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription,
            Math.Max(0, (now - new DateTimeOffset(process.StartTime.ToUniversalTime(), TimeSpan.Zero)).TotalSeconds),
            Math.Max(0, process.WorkingSet64 / 1024 / 1024), databaseReachable, pendingMigrationCount, pendingMigrations,
            agentSnapshots, serverSnapshots,
            tests.OrderByDescending(run => run.CompletedAt).Select(run => new TestSnapshot(ExtractOperationId(run.Details), run.GameBuildId, run.TestServerId,
                run.DraftRevision, run.Passed, run.StartedAt, run.CompletedAt,
                run.Passed ? null : ErrorCategory(run.Details), run.Passed ? null : TestFailureStage(run.Details))).ToArray(),
            failedActions.OrderByDescending(item => item.At).Select(item => new AuditSnapshot(item.At, SafeAction(item.Action), item.Success,
                ExtractOperationId(item.Details))).ToArray(),
            operationEvents.Select(item => (Item: item, OperationId: ExtractOperationId(item.Details)))
                .Where(item => item.OperationId.HasValue)
                .Select(item => new OperationEventSnapshot(item.Item.At, SafeAction(item.Item.Action), item.Item.Success, item.OperationId!.Value))
                .ToArray(),
            audit.Status,
            truncatedSections,
            "Player names and lists, emails, IPs, hostnames, server console/chat, raw errors, audit actors and details are excluded.");
    }

    private static string? ActivityStage(string? activity)
    {
        if (string.IsNullOrWhiteSpace(activity)) return null;
        var value = activity.ToLowerInvariant();
        if (value.Contains("install") || value.Contains("установ") || value.Contains("download") || value.Contains("загруз")) return "installing";
        if (value.Contains("start") || value.Contains("запуск")) return "starting";
        if (value.Contains("stop") || value.Contains("останов")) return "stopping";
        if (value.Contains("backup") || value.Contains("бэкап") || value.Contains("резервн")) return "backing-up";
        if (value.Contains("run") || value.Contains("работ")) return "running";
        return "other";
    }

    internal static string? ErrorCategory(string? error)
    {
        if (string.IsNullOrWhiteSpace(error)) return null;
        var value = error.ToLowerInvariant();
        if (value.Contains("cancelled") || value.Contains("canceled") || value.Contains("отмен")) return "cancelled";
        if (value.Contains("timeout") || value.Contains("timed out") || value.Contains("время ожидания")) return "timeout";
        if (value.Contains("memory") || value.Contains("outofmemory") || value.Contains("памят")) return "memory";
        if (value.Contains("java") || value.Contains("jvm") || value.Contains("minecraft")) return "runtime";
        if (value.Contains("http") || value.Contains("network") || value.Contains("connection") || value.Contains("сеть")) return "network";
        if (value.Contains("install") || value.Contains("download") || value.Contains("установ")) return "install";
        return "other";
    }

    private static string? TestFailureStage(string? details)
    {
        if (string.IsNullOrWhiteSpace(details)) return null;
        var value = details.ToLowerInvariant();
        foreach (var stage in new[] { "install", "prepare", "start", "stop" })
            if (value.Contains($"during {stage} (", StringComparison.Ordinal)
                || value.Contains($"cancelled during {stage};", StringComparison.Ordinal)
                || value.Contains($"canceled during {stage};", StringComparison.Ordinal))
                return stage;
        return null;
    }

    private static string SafeAction(string action) =>
        action.Length <= 80 && action.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-') ? action : "other";

    private static string SafeOperation(string operation) => operation is "install" or "start" or "stop" or "restart" or "backup" or "restore" or "disk_limit_stop" ? operation : "other";

    private static string SafeOperationOutcome(string outcome) => outcome is "accepted" or "completed" or "cancelled" or "failed" ? outcome : "other";

    private sealed record AuditSource(DateTimeOffset At, string Action, bool Success, string? Details);

    private static Guid? ExtractOperationId(string? details)
    {
        const string prefix = "operation:";
        if (string.IsNullOrEmpty(details))
            return null;
        var start = details.IndexOf(prefix, StringComparison.OrdinalIgnoreCase);
        return start >= 0 && details.Length >= start + prefix.Length + 32
            && Guid.TryParseExact(details.AsSpan(start + prefix.Length, 32), "N", out var id) ? id : null;
    }
}
