using System.ComponentModel;
using System.Security.Claims;
using System.Text.Json;
using Lumora.Auth.Core.Entities;
using Lumora.Auth.Data;
using Lumora.Auth.Web.Admin;
using Lumora.Auth.Web.Agents;
using Lumora.Auth.Web.Builds;
using Lumora.Contracts;
using Microsoft.EntityFrameworkCore;
using ModelContextProtocol.Server;

namespace Lumora.Auth.Web.Mcp;

/// <summary>Read-only diagnostics and a bounded test-server startup check for authenticated administrators.</summary>
[McpServerToolType]
public sealed class LumoraMcpTools(
    IDbContextFactory<LumoraDbContext> dbFactory,
    ServerService servers,
    AgentService agents,
    AgentConnectionManager connections,
    BuildService builds,
    Lumora.Auth.Web.Admin.DiagnosticsExportService diagnostics,
    McpAccessKeyService accessKeys,
    IHttpContextAccessor httpContextAccessor)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    private string Actor
    {
        get
        {
            var user = httpContextAccessor.HttpContext?.User;
            return user?.IsInRole(McpBearerAuthenticationHandler.Role) == true
                ? $"MCP key {user.Identity?.Name} ({user.FindFirstValue(ClaimTypes.NameIdentifier)})"
                : user?.Identity?.Name ?? "MCP administrator";
        }
    }

    [McpServerTool, Description("Lists managed servers with ids, build, test status, agent connectivity, and current runtime status. Read-only.")]
    public async Task<string> ListServers(CancellationToken cancellationToken = default)
    {
        var items = await servers.ListAsync(cancellationToken);
        return JsonSerializer.Serialize(items.Select(server => new
        {
            server.Id, server.Name, server.IsEnabled, server.IsTestInstance,
            server.GameBuildId, Build = server.GameBuild?.Name, DraftRevision = server.GameBuild?.DraftRevision,
            PublishedRevision = server.GameBuild?.Revision, server.AgentId,
            AgentOnline = server.AgentId is { } agentId && connections.IsOnline(agentId),
            Status = SafeStatus(connections.Status(server.Id, server.AgentId))
        }), Json);
    }

    [McpServerTool, Description("Diagnoses a server's runtime, installed revision, connected agent, and test-instance status. Excludes network addresses and player names. Read-only.")]
    public async Task<string> DiagnoseServer(string serverId, CancellationToken cancellationToken = default)
    {
        if (!Guid.TryParse(serverId, out var id)) return "serverId must be a GUID.";
        var server = (await servers.ListAsync(cancellationToken)).FirstOrDefault(s => s.Id == id);
        if (server is null) return "Server not found.";
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var agent = server.AgentId is { } agentId
            ? await db.Agents.AsNoTracking().Where(a => a.Id == agentId).Select(a => new { a.IsRevoked, a.LastSeenAt }).FirstOrDefaultAsync(cancellationToken)
            : null;
        return JsonSerializer.Serialize(new
        {
            server.Id, server.Name, server.IsTestInstance,
            Build = server.GameBuild is null ? null : new { server.GameBuild.Id, server.GameBuild.Name, server.GameBuild.DraftRevision, server.GameBuild.Revision },
            Agent = agent is null ? null : new { agent.IsRevoked, agent.LastSeenAt, Online = connections.IsOnline(server.AgentId!.Value) },
            Status = SafeStatus(connections.Status(server.Id, server.AgentId))
        }, Json);
    }

    [McpServerTool, Description("Returns a sanitized operational snapshot: application/database health, agent versions, server states, recent test outcomes with safe failure stages/categories, audit timeline, and recent agent operation lifecycle events. Agent events contain only timestamp, fixed operation category, outcome, and operationId; excludes player data, IPs, hostnames, console/chat, raw errors, and audit details.")]
    public async Task<string> GetDiagnostics(CancellationToken cancellationToken = default) =>
        JsonSerializer.Serialize(await diagnostics.CreateAsync(cancellationToken), Json);

    [McpServerTool, Description("Runs a bounded startup smoke check on an isolated test server: install current draft, start until ready, stop, and save the result. Returns a safe failure stage/category without raw logs. Never publishes a build. Takes up to 32 minutes.")]
    public async Task<string> RunTestServerStartup(string serverId, CancellationToken cancellationToken = default)
    {
        if (!Guid.TryParse(serverId, out var id)) return "serverId must be a GUID.";
        var server = (await servers.ListAsync(cancellationToken)).FirstOrDefault(s => s.Id == id);
        if (server is not { IsTestInstance: true, AgentId: not null, GameBuild: not null })
            return "Only an isolated test server with an assigned agent and build can be tested.";
        if (!connections.IsOnline(server.AgentId.Value)) return "The test server's agent is offline.";

        var started = DateTimeOffset.UtcNow;
        var operationId = Guid.NewGuid();
        var buildId = server.GameBuild.Id;
        var revision = server.GameBuild.DraftRevision;
        var accessKeyId = CurrentAccessKeyId;
        var passed = false;
        var stage = "install";
        string? failureStage = null;
        string? failureCategory = null;
        var details = "Test did not complete.";
        try
        {
            var status = connections.Status(id, server.AgentId);
            if (status is null || status.InstalledBuildId != buildId || status.InstalledRevision != revision)
            {
                var previousError = status?.LastError;
                var result = await agents.CommandAsync(id, AgentMethods.Install, [id], Actor, $"test draft revision {revision}", TimeSpan.FromMinutes(20), cancellationToken, operationId);
                if (!result.Ok) throw new InvalidOperationException(result.Error ?? "Agent rejected installation.");
                status = await WaitForAsync(id, server.AgentId, s =>
                    s.InstalledBuildId == buildId && s.InstalledRevision == revision
                    && s.State is ManagedServerState.Stopped or ManagedServerState.Running
                    || !string.IsNullOrWhiteSpace(s.LastError) && s.LastError != previousError,
                    TimeSpan.FromMinutes(20), cancellationToken, accessKeyId);
                if (status is null || status.InstalledBuildId != buildId || status.InstalledRevision != revision || status.LastError is not null)
                    throw new InvalidOperationException(status?.LastError ?? "Draft installation timed out or reported another revision.");
            }

            stage = "prepare";
            status = connections.Status(id, server.AgentId);
            if (status?.State is ManagedServerState.Running or ManagedServerState.Starting)
            {
                var stopRunning = await agents.CommandAsync(id, AgentMethods.Stop, [id], Actor, "prepare MCP startup check", ct: cancellationToken, operationId: operationId);
                if (!stopRunning.Ok) throw new InvalidOperationException(stopRunning.Error ?? "Could not stop running test server.");
                status = await WaitForAsync(id, server.AgentId, s => s.State == ManagedServerState.Stopped, TimeSpan.FromMinutes(2), cancellationToken, accessKeyId)
                    ?? throw new TimeoutException("Running server did not stop in two minutes.");
            }

            stage = "start";
            var priorError = status?.LastError;
            var start = await agents.CommandAsync(id, AgentMethods.Start, [id], Actor, "test startup", ct: cancellationToken, operationId: operationId);
            if (!start.Ok) throw new InvalidOperationException(start.Error ?? "Agent rejected start.");
            status = await WaitForAsync(id, server.AgentId, s => s.State == ManagedServerState.Running || s.LastError is not null && s.LastError != priorError,
                TimeSpan.FromMinutes(8), cancellationToken, accessKeyId) ?? throw new TimeoutException("Server did not become ready in eight minutes.");
            if (status.State != ManagedServerState.Running || status.LastError is not null)
                throw new InvalidOperationException(status.LastError ?? "Server stopped before becoming ready.");

            stage = "stop";
            var stop = await agents.CommandAsync(id, AgentMethods.Stop, [id], Actor, "stop after startup check", ct: cancellationToken, operationId: operationId);
            if (!stop.Ok) throw new InvalidOperationException(stop.Error ?? "Server started but stop was rejected.");
            if (await WaitForAsync(id, server.AgentId, s => s.State == ManagedServerState.Stopped, TimeSpan.FromMinutes(2), cancellationToken, accessKeyId) is null)
                throw new TimeoutException("Server started but did not stop in two minutes.");
            passed = true;
            stage = "complete";
            details = $"Draft revision {revision} installed, server became ready and stopped normally.";
        }
        catch (Exception e)
        {
            failureStage = stage;
            failureCategory = e is OperationCanceledException ? "cancelled" : SafeFailureCategory(e);
            details = e is OperationCanceledException
                ? $"Startup check was cancelled during {failureStage}; cleanup was requested."
                : $"Startup check failed during {failureStage} ({failureCategory}).";
            var current = connections.Status(id, server.AgentId);
            if (current?.State is ManagedServerState.Running or ManagedServerState.Starting)
                await agents.CommandAsync(id, AgentMethods.Stop, [id], Actor, "stop after failed startup check", timeout: TimeSpan.FromSeconds(30), ct: CancellationToken.None, operationId: operationId);
        }
        finally
        {
            await builds.RecordTestRunAsync(buildId, id, revision, passed, started, $"operation:{operationId:N}; {details}", CancellationToken.None);
        }

        return JsonSerializer.Serialize(new { operationId, serverId = id, buildId, draftRevision = revision, passed,
            failureStage, failureCategory, details }, Json);
    }

    private Guid? CurrentAccessKeyId => httpContextAccessor.HttpContext?.User.IsInRole(McpBearerAuthenticationHandler.Role) == true
        && Guid.TryParse(httpContextAccessor.HttpContext.User.FindFirstValue(ClaimTypes.NameIdentifier), out var id) ? id : null;

    private static string SafeFailureCategory(Exception error) => error switch
    {
        TimeoutException => "timeout",
        _ => DiagnosticsExportService.ErrorCategory(error.Message) ?? "other",
    };

    private static object? SafeStatus(ServerStatusReportDto? status) => status is null ? null : new
    {
        status.State,
        status.ProgressPercent,
        status.InstalledBuildId,
        status.InstalledRevision,
        OnlinePlayerCount = status.Players.Count,
        status.CpuPercent,
        status.MemoryMb,
        status.DiskUsedMb,
        status.StartedAt,
        HasLastError = !string.IsNullOrWhiteSpace(status.LastError),
        ErrorCategory = Lumora.Auth.Web.Admin.DiagnosticsExportService.ErrorCategory(status.LastError),
        status.OperationId,
    };

    private async Task<ServerStatusReportDto?> WaitForAsync(Guid serverId, Guid? agentId, Func<ServerStatusReportDto, bool> predicate,
        TimeSpan timeout, CancellationToken cancellationToken, Guid? accessKeyId = null)
    {
        var stopAt = DateTimeOffset.UtcNow + timeout;
        while (DateTimeOffset.UtcNow < stopAt)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (accessKeyId is { } keyId && !await accessKeys.IsActiveAsync(keyId, cancellationToken))
                throw new OperationCanceledException("MCP key expired or revoked; stopping the test run.", cancellationToken);
            var current = connections.Status(serverId, agentId);
            if (current is not null && predicate(current)) return current;
            await Task.Delay(TimeSpan.FromSeconds(1), cancellationToken);
        }
        return null;
    }
}
