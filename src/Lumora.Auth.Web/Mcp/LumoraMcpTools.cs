using System.ComponentModel;
using System.Security.Claims;
using System.Text.Json;
using Lumora.Auth.Core.Entities;
using Lumora.Auth.Data;
using Lumora.Auth.Web.Admin;
using Lumora.Auth.Web.Agents;
using Lumora.Auth.Web.Builds;
using Lumora.Auth.Web.Security;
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
    McpTestRunCoordinator testRuns,
    AuditService audit,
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

    [McpServerTool, Description("Lists managed servers with ids, build, test status, agent connectivity, and runtime status. Omits network endpoints, agent ids, player names, and raw errors. Read-only.")]
    public async Task<string> ListServers(CancellationToken cancellationToken = default)
    {
        var items = await servers.ListAsync(cancellationToken);
        return JsonSerializer.Serialize(items.Select(server => new
        {
            server.Id, server.Name, server.IsEnabled, server.IsTestInstance,
            EulaAccepted = server.EulaAcceptedAt is not null,
            server.GameBuildId, Build = server.GameBuild?.Name, DraftRevision = server.GameBuild?.DraftRevision,
            PublishedRevision = server.GameBuild?.Revision,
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
            EulaAccepted = server.EulaAcceptedAt is not null,
            Build = server.GameBuild is null ? null : new { server.GameBuild.Id, server.GameBuild.Name, server.GameBuild.DraftRevision, server.GameBuild.Revision },
            Agent = agent is null ? null : new { agent.IsRevoked, agent.LastSeenAt, Online = connections.IsOnline(server.AgentId!.Value) },
            Status = SafeStatus(connections.Status(server.Id, server.AgentId))
        }, Json);
    }

    [McpServerTool, Description("Reads a sanitized diagnostic text file from an isolated test server only. Allowed files are server.properties, eula.txt, logs/latest.log, and a crash report text file. Player activity, whitelist names, hostnames, IPs, emails, UUIDs, and secret-like values are removed; output is capped at 12 KiB. Log/crash output is omitted if whitelist or host identity data is missing or cannot be safely processed. Read-only and audited.")]
    public async Task<string> ReadTestServerFile(string serverId, string path, CancellationToken cancellationToken = default)
    {
        if (!Guid.TryParse(serverId, out var id)) return "serverId must be a GUID.";
        if (!McpTestFileSanitizer.TryNormalizePath(path, out var safePath, out var kind))
            return "Only server.properties, eula.txt, logs/latest.log, or a crash-reports/*.txt file can be read.";

        var server = (await servers.ListAsync(cancellationToken)).FirstOrDefault(item => item.Id == id);
        if (server is not { IsTestInstance: true, AgentId: not null })
        {
            audit.Log("mcp.test-server.file-read", false, null, Actor, null, $"server {id}; file {safePath}; rejected non-test server");
            return "Only isolated test servers can be read.";
        }
        if (!connections.IsOnline(server.AgentId.Value))
        {
            audit.Log("mcp.test-server.file-read", false, null, Actor, null, $"server {id}; file {safePath}; agent offline");
            return "The test server's agent is offline.";
        }

        var file = await agents.QueryAsync<ServerFileContentDto>(id, AgentMethods.ReadFile, [id, safePath], cancellationToken);
        if (file is not { Ok: true, Content: { } content })
        {
            audit.Log("mcp.test-server.file-read", false, null, Actor, null, $"server {id}; file {safePath}; unavailable");
            return JsonSerializer.Serialize(new { ok = false, serverId = id, path = safePath, reason = "file_unavailable_or_not_readable" }, Json);
        }

        var sanitized = McpTestFileSanitizer.Sanitize(kind, content, server.TestWhitelistJson, server.Agent?.Hostname);
        audit.Log("mcp.test-server.file-read", true, null, Actor, null, $"server {id}; file {safePath}");
        return JsonSerializer.Serialize(new { ok = true, serverId = id, path = safePath, content = sanitized }, Json);
    }

    [McpServerTool, Description("Returns a sanitized operational snapshot: application/database health, agent versions, server states, recent test outcomes with safe failure stages/categories, audit timeline, and recent agent operation lifecycle events. Agent events contain only timestamp, fixed operation category, outcome, and operationId; excludes player data, IPs, hostnames, console/chat, raw errors, and audit details.")]
    public async Task<string> GetDiagnostics(CancellationToken cancellationToken = default) =>
        JsonSerializer.Serialize(await diagnostics.CreateAsync(cancellationToken), Json);

    [McpServerTool, Description("Queues a bounded startup smoke check on an isolated test server. Returns immediately with an operationId; poll get_test_server_startup_status for progress and result. Installs the current draft, starts until ready, then stops. Never publishes a build.")]
    public async Task<string> RunTestServerStartup(string serverId, CancellationToken cancellationToken = default)
    {
        if (!Guid.TryParse(serverId, out var id)) return "serverId must be a GUID.";
        var server = (await servers.ListAsync(cancellationToken)).FirstOrDefault(s => s.Id == id);
        if (server is not { IsEnabled: true, IsTestInstance: true, AgentId: not null, GameBuild: not null })
            return "Only an isolated test server with an assigned agent and build can be tested.";
        if (server.EulaAcceptedAt is null)
        {
            audit.Log("mcp.test-server.startup", false, null, Actor, null, $"server {id}; Minecraft EULA has not been accepted in server settings");
            return "Accept the Minecraft EULA in the test server settings before running a startup check.";
        }
        if (!connections.IsOnline(server.AgentId.Value)) return "The test server's agent is offline.";

        var request = new McpTestRunRequest(Guid.NewGuid(), id, server.AgentId.Value, server.GameBuild.Id,
            server.GameBuild.DraftRevision, Actor, CurrentAccessKeyId);
        if (!testRuns.TryQueue(request, out var queued, out var reason))
            return JsonSerializer.Serialize(new { accepted = false, reason }, Json);
        return JsonSerializer.Serialize(new { accepted = true, status = queued }, Json);
    }

    [McpServerTool, Description("Gets the queued/running/completed state of a startup smoke check by operationId. Returns only the stage and safe failure category, never raw logs.")]
    public string GetTestServerStartupStatus(string operationId)
    {
        if (!Guid.TryParse(operationId, out var id)) return "operationId must be a GUID.";
        var status = testRuns.GetStatus(id);
        return status is null
            ? "Startup check not found; recent completed results remain available in get_diagnostics."
            : JsonSerializer.Serialize(status, Json);
    }

    internal async Task<McpTestRunOutcome> ExecuteTestServerStartupAsync(McpTestRunRequest request, CancellationToken cancellationToken)
    {
        var started = DateTimeOffset.UtcNow;
        var operationId = request.OperationId;
        var id = request.ServerId;
        var buildId = request.BuildId;
        var revision = request.DraftRevision;
        var passed = false;
        var stage = "install";
        string? failureStage = null;
        string? failureCategory = null;
        var details = "Test did not complete.";
        try
        {
            testRuns.SetStage(operationId, stage);
            if (request.AccessKeyId is { } keyId && !await accessKeys.IsActiveAsync(keyId, cancellationToken))
                throw new OperationCanceledException("MCP key expired or revoked before the test started.", cancellationToken);
            await EnsureTestRunTargetAsync(request, cancellationToken);
            var status = connections.Status(id, request.AgentId);
            if (status is null || status.InstalledBuildId != buildId || status.InstalledRevision != revision)
            {
                var previousError = status?.LastError;
                await EnsureTestRunTargetAsync(request, cancellationToken);
                var result = await agents.CommandAsync(id, AgentMethods.Install, [id], request.Actor, $"test draft revision {revision}", TimeSpan.FromMinutes(20), cancellationToken, operationId, request.AgentId, requireTestInstance: true);
                if (!result.Ok) throw new InvalidOperationException(result.Error ?? "Agent rejected installation.");
                status = await WaitForAsync(id, request.AgentId, s =>
                    s.InstalledBuildId == buildId && s.InstalledRevision == revision
                    && s.State is ManagedServerState.Stopped or ManagedServerState.Running
                    || !string.IsNullOrWhiteSpace(s.LastError) && s.LastError != previousError,
                    TimeSpan.FromMinutes(20), cancellationToken, request.AccessKeyId);
                if (status is null || status.InstalledBuildId != buildId || status.InstalledRevision != revision || status.LastError is not null)
                    throw new InvalidOperationException(status?.LastError ?? "Draft installation timed out or reported another revision.");
            }

            stage = "prepare";
            testRuns.SetStage(operationId, stage);
            status = connections.Status(id, request.AgentId);
            if (status?.State is ManagedServerState.Running or ManagedServerState.Starting)
            {
                await EnsureTestRunTargetAsync(request, cancellationToken);
                var stopRunning = await agents.CommandAsync(id, AgentMethods.Stop, [id], request.Actor, "prepare MCP startup check", ct: cancellationToken, operationId: operationId, expectedAgentId: request.AgentId, requireTestInstance: true);
                if (!stopRunning.Ok) throw new InvalidOperationException(stopRunning.Error ?? "Could not stop running test server.");
                status = await WaitForAsync(id, request.AgentId, s => s.State == ManagedServerState.Stopped, TimeSpan.FromMinutes(2), cancellationToken, request.AccessKeyId)
                    ?? throw new TimeoutException("Running server did not stop in two minutes.");
            }

            stage = "start";
            testRuns.SetStage(operationId, stage);
            var priorError = status?.LastError;
            await EnsureTestRunTargetAsync(request, cancellationToken);
            var start = await agents.CommandAsync(id, AgentMethods.Start, [id], request.Actor, "test startup", ct: cancellationToken, operationId: operationId, expectedAgentId: request.AgentId, requireTestInstance: true);
            if (!start.Ok) throw new InvalidOperationException(start.Error ?? "Agent rejected start.");
            status = await WaitForAsync(id, request.AgentId, s => s.State == ManagedServerState.Running || s.LastError is not null && s.LastError != priorError,
                TimeSpan.FromMinutes(8), cancellationToken, request.AccessKeyId) ?? throw new TimeoutException("Server did not become ready in eight minutes.");
            if (status.State != ManagedServerState.Running || status.LastError is not null)
                throw new InvalidOperationException(status.LastError ?? "Server stopped before becoming ready.");

            stage = "stop";
            testRuns.SetStage(operationId, stage);
            await EnsureTestRunTargetAsync(request, cancellationToken);
            var stop = await agents.CommandAsync(id, AgentMethods.Stop, [id], request.Actor, "stop after startup check", ct: cancellationToken, operationId: operationId, expectedAgentId: request.AgentId, requireTestInstance: true);
            if (!stop.Ok) throw new InvalidOperationException(stop.Error ?? "Server started but stop was rejected.");
            if (await WaitForAsync(id, request.AgentId, s => s.State == ManagedServerState.Stopped, TimeSpan.FromMinutes(2), cancellationToken, request.AccessKeyId) is null)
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
            var current = connections.Status(id, request.AgentId);
            if ((current?.State is ManagedServerState.Running or ManagedServerState.Starting)
                && await IsCurrentTestRunTargetAsync(request, CancellationToken.None))
                await agents.CommandAsync(id, AgentMethods.Stop, [id], request.Actor, "stop after failed startup check", timeout: TimeSpan.FromSeconds(30), ct: CancellationToken.None, operationId: operationId, expectedAgentId: request.AgentId, requireTestInstance: true);
        }
        finally
        {
            await builds.RecordTestRunAsync(buildId, id, revision, passed, started, $"operation:{operationId:N}; {details}", CancellationToken.None);
        }

        return new McpTestRunOutcome(operationId, id, buildId, revision, passed, failureStage, failureCategory, details);
    }

    private async Task EnsureTestRunTargetAsync(McpTestRunRequest request, CancellationToken ct)
    {
        if (!await IsCurrentTestRunTargetAsync(request, ct))
            throw new InvalidOperationException("Test server configuration changed after the check was queued; no command was sent.");
    }

    private async Task<bool> IsCurrentTestRunTargetAsync(McpTestRunRequest request, CancellationToken ct)
    {
        var server = (await servers.ListAsync(ct)).FirstOrDefault(s => s.Id == request.ServerId);
        return server is { IsEnabled: true, IsTestInstance: true, EulaAcceptedAt: not null, AgentId: not null, GameBuild: not null }
            && server.AgentId.Value == request.AgentId
            && server.GameBuild.Id == request.BuildId
            && server.GameBuild.DraftRevision == request.DraftRevision;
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

internal sealed record McpTestRunOutcome(Guid OperationId, Guid ServerId, Guid BuildId, int DraftRevision,
    bool Passed, string? FailureStage, string? FailureCategory, string Details);
