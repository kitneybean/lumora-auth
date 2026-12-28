using System.Text.RegularExpressions;
using System.Text.Json;
using Lumora.Auth.Core.Entities;
using Lumora.Auth.Data;
using Lumora.Auth.Web.Security;
using Lumora.Contracts;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Lumora.Auth.Web.Agents;

/// <summary>Agents in the database: join tokens, registration, revocation, server configs and admin commands.</summary>
public sealed partial class AgentService(
    IDbContextFactory<LumoraDbContext> dbFactory,
    AgentConnectionManager connections,
    TestInstallCoordinator testInstalls,
    AgentReleaseService releases,
    IOptions<LumoraOptions> options,
    AuditService audit,
    TimeProvider time,
    ILogger<AgentService> logger)
{
    public static readonly TimeSpan JoinTokenLifetime = TimeSpan.FromMinutes(30);

    /// <summary>Keys the site always sets in server.properties itself.</summary>
    public static readonly IReadOnlySet<string> ManagedProperties = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "server-port", "online-mode", "enforce-secure-profile",
    };

    // ---------- Join tokens and registration ----------

    public async Task<(string Token, DateTimeOffset ExpiresAt)> CreateJoinTokenAsync(string? name, string? createdBy, CancellationToken ct = default)
    {
        var token = AgentKeys.NewJoinToken();
        var expires = time.GetUtcNow() + JoinTokenLifetime;
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        db.AgentJoinTokens.Add(new AgentJoinToken
        {
            TokenHash = AgentKeys.Hash(token),
            Name = CleanName(name),
            ExpiresAt = expires,
            CreatedBy = createdBy,
        });
        // Old tokens are of no use to anyone.
        var stale = time.GetUtcNow() - TimeSpan.FromDays(7);
        await db.AgentJoinTokens.Where(t => t.ExpiresAt < stale).ExecuteDeleteAsync(ct);
        await db.SaveChangesAsync(ct);
        return (token, expires);
    }

    /// <summary>Exchanges a join token for a new agent and its key; null when the token is unknown, used or expired.</summary>
    public async Task<AgentRegisterResponse?> RegisterAsync(AgentRegisterRequest request, string? ip, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(request.Token) || !request.Token.StartsWith(AgentKeys.TokenPrefix, StringComparison.Ordinal))
            return null;
        var hash = AgentKeys.Hash(request.Token.Trim());
        var now = time.GetUtcNow();
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var token = await db.AgentJoinTokens.FirstOrDefaultAsync(t => t.TokenHash == hash, ct);
        if (token is null || token.UsedAt is not null || token.ExpiresAt < now)
            return null;

        var key = AgentKeys.NewKey();
        var m = request.Machine;
        var agent = new Agent
        {
            Name = CleanName(token.Name) ?? CleanName(request.Name) ?? CleanName(m.Hostname) ?? "agent",
            KeyHash = AgentKeys.Hash(key),
            CreatedBy = token.CreatedBy,
            LastSeenAt = now,
            LastIp = ip,
        };
        Apply(agent, m);
        db.Agents.Add(agent);
        token.UsedAt = now;
        token.AgentId = agent.Id;
        await db.SaveChangesAsync(ct);
        audit.Log("agent.register", true, null, token.CreatedBy, ip, $"агент «{agent.Name}» ({m.Hostname}, {m.Os})");
        return new AgentRegisterResponse(agent.Id, agent.Name, key);
    }

    // ---------- Agents ----------

    public async Task<List<Agent>> ListAsync(CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        return await db.Agents.AsNoTracking().Include(a => a.Servers).OrderBy(a => a.IsRevoked).ThenByDescending(a => a.IsTestAgent).ThenBy(a => a.Name).ToListAsync(ct);
    }

    public async Task<string?> SetTestAgentAsync(Guid agentId, bool isTestAgent, string? actor, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var agent = await db.Agents.FirstOrDefaultAsync(a => a.Id == agentId, ct);
        if (agent is null || agent.IsRevoked)
            return "Активный агент не найден.";
        if (agent.IsTestAgent == isTestAgent)
            return null;

        if (isTestAgent)
        {
            if (string.IsNullOrWhiteSpace(agent.Hostname))
                return "Агент ещё не сообщил имя хоста.";
            if (!IsLinux(agent.Os))
                return "Изолированные игровые тесты поддерживаются только на Linux.";
            if (await db.Servers.AnyAsync(s => s.AgentId == agentId && !s.IsTestInstance, ct))
                return "Агент с production-серверами нельзя назначить тестовым.";
            if (await db.Agents.AnyAsync(a => a.Id != agentId && !a.IsRevoked && a.IsTestAgent
                && a.Hostname != null && a.Hostname.ToLower() == agent.Hostname.ToLower(), ct))
                return "На этом хосте уже назначен отдельный тестовый агент.";
        }
        else if (await db.Servers.AnyAsync(s => s.AgentId == agentId && s.IsTestInstance, ct))
        {
            return "Сначала удалите или переназначьте тестовые серверы этого агента.";
        }

        agent.IsTestAgent = isTestAgent;
        await db.SaveChangesAsync(ct);
        audit.Log("admin.agent.test-role", true, null, actor, null,
            $"агент «{agent.Name}»: {(isTestAgent ? "назначен изолированным тестовым" : "тестовая роль снята")}");
        return null;
    }

    private static bool IsLinux(string? os) => os is not null &&
        (os.Contains("linux", StringComparison.OrdinalIgnoreCase)
            || os.Contains("ubuntu", StringComparison.OrdinalIgnoreCase)
            || os.Contains("debian", StringComparison.OrdinalIgnoreCase)
            || os.Contains("fedora", StringComparison.OrdinalIgnoreCase)
            || os.Contains("red hat", StringComparison.OrdinalIgnoreCase)
            || os.Contains("centos", StringComparison.OrdinalIgnoreCase)
            || os.Contains("alpine", StringComparison.OrdinalIgnoreCase)
            || os.Contains("suse", StringComparison.OrdinalIgnoreCase));

    public async Task RevokeAsync(Guid agentId, string? by, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var agent = await db.Agents.FirstOrDefaultAsync(a => a.Id == agentId, ct);
        if (agent is null || agent.IsRevoked)
            return;
        agent.IsRevoked = true;
        agent.RevokedAt = time.GetUtcNow();
        await db.SaveChangesAsync(ct);
        connections.Disconnect(agentId);
        audit.Log("admin.agent.revoke", true, null, by, null, $"агент «{agent.Name}»");
    }

    /// <summary>Removes a server from its agent, optionally deleting its local data.</summary>
    public async Task<AgentResult> RemoveServerAsync(Guid agentId, Guid serverId, bool deleteFiles, CancellationToken ct = default)
    {
        AgentResult result;
        try
        {
            result = await connections.InvokeAsync<AgentResult>(agentId, AgentMethods.RemoveServer, [serverId, deleteFiles], TimeSpan.FromMinutes(2), ct);
        }
        catch (Exception e) when (e is AgentOfflineException or OperationCanceledException or HubException or IOException)
        {
            result = AgentResult.Fail(e is AgentOfflineException ? e.Message : "Агент не подтвердил удаление сервера.");
        }
        audit.Log("admin.agent.server.remove", result.Ok, null, null, null,
            $"сервер {serverId}; удалить файлы: {deleteFiles}" + (result.Ok ? "" : $" — {result.Error}"));
        return result;
    }

    public async Task<(IReadOnlyList<OrphanedServerDataDto>? Items, string? Error)> ListOrphanedServerDataAsync(Guid agentId, CancellationToken ct = default)
    {
        if (!connections.IsOnline(agentId))
            return (null, "Агент не в сети.");
        try
        {
            var items = await connections.InvokeAsync<IReadOnlyList<OrphanedServerDataDto>>(
                agentId, AgentMethods.ListOrphanedServerData, [], TimeSpan.FromSeconds(20), ct);
            audit.Log("admin.agent.orphan.scan", true, null, null, null, $"агент {agentId}; найдено {items.Count} каталогов");
            return (items, null);
        }
        catch (Exception e) when (e is AgentOfflineException or OperationCanceledException or HubException or IOException)
        {
            return (null, "Не удалось получить список каталогов от агента. Проверьте, что агент обновлён и подключён.");
        }
    }

    public async Task<AgentResult> DeleteOrphanedServerDataAsync(Guid agentId, Guid serverId, string? actor, CancellationToken ct = default)
    {
        AgentResult result;
        try
        {
            result = await connections.InvokeAsync<AgentResult>(agentId, AgentMethods.DeleteOrphanedServerData,
                [serverId], TimeSpan.FromMinutes(2), ct);
        }
        catch (Exception e) when (e is AgentOfflineException or OperationCanceledException or HubException or IOException)
        {
            result = AgentResult.Fail("Агент не подтвердил очистку. Каталог не удалён.");
        }
        audit.Log("admin.agent.orphan.delete", result.Ok, null, actor, null,
            $"агент {agentId}; сервер {serverId}" + (result.Ok ? "" : $" — {result.Error}"));
        return result;
    }

    public async Task<AgentResult> UpdateAgentAsync(Guid agentId, string tag, string? actor, CancellationToken ct = default)
    {
        var agent = await FindAsync(agentId, ct);
        if (agent is null || agent.IsRevoked)
            return AgentResult.Fail("Агент не найден или отозван.");

        AgentResult Reject(string message)
        {
            audit.Log("admin.agent.update", false, null, actor, null, $"агент «{agent.Name}», {tag}: {message}");
            return AgentResult.Fail(message);
        }

        var latest = await releases.LatestAsync(ct);
        if (latest is null || !string.Equals(latest.Tag, tag, StringComparison.Ordinal))
            return Reject("Версия больше не является последним стабильным релизом. Обновите страницу агентов.");
        if (!connections.IsOnline(agentId))
            return Reject("Агент не в сети.");
        if (agent.Os?.Contains("linux", StringComparison.OrdinalIgnoreCase) == true
            && !AgentReleaseService.IsValidServiceName(connections.Session(agentId)?.Machine?.ServiceName))
            return Reject("Сначала подключите адресный updater для этой systemd-службы агента.");
        var isWindows = agent.Os?.Contains("windows", StringComparison.OrdinalIgnoreCase) == true;
        var isLinux = agent.Os?.Contains("linux", StringComparison.OrdinalIgnoreCase) == true;
        if (!isLinux && !isWindows)
            return Reject("Удалённое обновление для этой операционной системы не поддерживается.");
        if (AgentReleaseService.CompatibleAsset(agent.Os, latest) is null)
            return Reject("Для ОС или архитектуры агента нет пакета с проверяемой provenance.");

        AgentResult result;
        try
        {
            result = isWindows
                ? await connections.InvokeAsync<AgentResult>(agentId, AgentMethods.UpdateWindowsAgent,
                    [new AgentUpdateRequest(tag, options.Value.AgentRepository)], TimeSpan.FromSeconds(20), ct)
                : await connections.InvokeAsync<AgentResult>(agentId, AgentMethods.UpdateAgent, [tag], TimeSpan.FromSeconds(20), ct);
        }
        catch (Exception e) when (e is AgentOfflineException or OperationCanceledException or HubException or IOException)
        {
            result = AgentResult.Fail(e is OperationCanceledException
                ? "Агент не подтвердил запрос обновления вовремя. Проверьте его состояние перед повтором."
                : e is AgentOfflineException ? e.Message : "Агент не смог принять запрос обновления.");
        }
        audit.Log("admin.agent.update", result.Ok, null, actor, null, $"агент «{agent.Name}», {tag}" + (result.Ok ? "" : $" — {result.Error}"));
        return result;
    }

    private async Task<Agent?> FindAsync(Guid id, CancellationToken ct)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        return await db.Agents.AsNoTracking().FirstOrDefaultAsync(a => a.Id == id, ct);
    }

    /// <summary>Removes a revoked agent; its servers stay on the site without an agent.</summary>
    public async Task DeleteAsync(Guid agentId, string? by, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var agent = await db.Agents.Include(a => a.Servers).FirstOrDefaultAsync(a => a.Id == agentId && a.IsRevoked, ct);
        if (agent is null)
            return;
        foreach (var s in agent.Servers)
            s.AgentId = null;
        db.Agents.Remove(agent);
        await db.SaveChangesAsync(ct);
        audit.Log("admin.agent.delete", true, null, by, null, $"агент «{agent.Name}»");
    }

    public async Task RenameAsync(Guid agentId, string name, CancellationToken ct = default)
    {
        var clean = CleanName(name);
        if (clean is null)
            return;
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        await db.Agents.Where(a => a.Id == agentId).ExecuteUpdateAsync(s => s.SetProperty(a => a.Name, clean), ct);
    }

    /// <summary>Agent said hello: remember its machine and return the servers it must run.</summary>
    public async Task<IReadOnlyList<ManagedServerConfigDto>> HelloAsync(Guid agentId, AgentMachineDto machine, string? ip, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var agent = await db.Agents.FirstOrDefaultAsync(a => a.Id == agentId, ct);
        if (agent is null)
            return [];
        Apply(agent, machine);
        agent.LastSeenAt = time.GetUtcNow();
        agent.LastIp = ip;
        await db.SaveChangesAsync(ct);

        var servers = await db.Servers.AsNoTracking().Include(s => s.GameBuild)
            .Where(s => s.AgentId == agentId).ToListAsync(ct);
        connections.SetServers(agentId, servers.Select(s => s.Id), servers.Where(s => s.IsTestInstance).Select(s => s.Id));
        return servers.Select(ConfigOf).ToList();
    }

    public async Task TouchAsync(Guid agentId, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var now = time.GetUtcNow();
        await db.Agents.Where(a => a.Id == agentId).ExecuteUpdateAsync(s => s.SetProperty(a => a.LastSeenAt, now), ct);
    }

    private static void Apply(Agent agent, AgentMachineDto m)
    {
        agent.Version = Trim(m.AgentVersion, 32);
        agent.Os = Trim($"{m.Os} {m.Architecture}", 128);
        agent.Hostname = Trim(m.Hostname, 128);
        agent.CpuCount = Math.Clamp(m.CpuCount, 0, 4096);
        agent.MemoryMb = Math.Max(0, m.MemoryMb);
    }

    // ---------- Server configuration ----------

    public static ManagedServerConfigDto ConfigOf(GameServer s) => new(
        s.Id,
        s.Name,
        s.Port,
        s.MemoryMb,
        SplitLines(s.ExtraJvmArgs),
        s.AutoStart,
        s.AutoRestart,
        ParseTimes(s.RestartTimes, out _),
        ParseTimes(s.BackupTimes, out _),
        s.BackupsToKeep,
        s.EulaAcceptedAt is not null,
        s.GameBuild is { IsPublished: true } || (s.IsTestInstance && s.GameBuild is not null) ? s.GameBuildId : null,
        s.GameBuild is { IsPublished: true } b ? b.Revision : s.IsTestInstance ? s.GameBuild?.DraftRevision ?? 1 : 0,
        ParseProperties(s.ServerProperties, out _), s.IsTestInstance,
        s.IsTestInstance && !string.IsNullOrWhiteSpace(s.TestWhitelistJson)
            ? JsonSerializer.Deserialize<IReadOnlyList<TestWhitelistProfileDto>>(s.TestWhitelistJson, LumoraJson.Options) ?? []
            : [],
        s.TestExpiresAt);

    /// <summary>Sends the current config of a server to its agent (if online). Also tells the old agent to forget it.</summary>
    public async Task PushConfigAsync(Guid serverId, Guid? previousAgentId = null, CancellationToken ct = default)
    {
        try
        {
            await PushConfigCoreAsync(serverId, previousAgentId, ct);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            // Called fire-and-forget after saves: the agent gets the config again on its next connect anyway.
            logger.LogWarning(e, "Could not send the config of server {ServerId} to its agent", serverId);
        }
    }

    private async Task PushConfigCoreAsync(Guid serverId, Guid? previousAgentId, CancellationToken ct)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var server = await db.Servers.AsNoTracking().Include(s => s.GameBuild).FirstOrDefaultAsync(s => s.Id == serverId, ct);

        if (previousAgentId is { } old && old != server?.AgentId && connections.IsOnline(old))
        {
            await SafeInvokeAsync(old, AgentMethods.RemoveServer, [serverId, false], ct);
            await RefreshOwnershipAsync(db, old, ct);
        }
        if (server?.AgentId is not { } agentId || !connections.IsOnline(agentId))
            return;
        await RefreshOwnershipAsync(db, agentId, ct);
        await SafeInvokeAsync(agentId, AgentMethods.ApplyConfig, [ConfigOf(server)], ct);
    }

    /// <summary>A build was published: agents running servers on it get the new revision.</summary>
    public async Task PushBuildAsync(Guid buildId, CancellationToken ct = default)
    {
        List<Guid> ids;
        try
        {
            await using var db = await dbFactory.CreateDbContextAsync(ct);
            ids = await db.Servers.Where(s => s.GameBuildId == buildId && s.AgentId != null).Select(s => s.Id).ToListAsync(ct);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            logger.LogWarning(e, "Could not notify agents about build {BuildId}", buildId);
            return;
        }
        foreach (var id in ids)
            await PushConfigAsync(id, null, ct);
    }

    private async Task RefreshOwnershipAsync(LumoraDbContext db, Guid agentId, CancellationToken ct)
    {
        var servers = await db.Servers.Where(s => s.AgentId == agentId)
            .Select(s => new { s.Id, s.IsTestInstance }).ToListAsync(ct);
        connections.SetServers(agentId, servers.Select(s => s.Id), servers.Where(s => s.IsTestInstance).Select(s => s.Id));
    }

    private async Task SafeInvokeAsync(Guid agentId, string method, object?[] args, CancellationToken ct)
    {
        try
        {
            var result = await connections.InvokeAsync<AgentResult>(agentId, method, args, ct: ct);
            if (!result.Ok)
                logger.LogWarning("Agent {AgentId} rejected {Method}: {Error}", agentId, method, result.Error);
        }
        catch (Exception e) when (e is AgentOfflineException or OperationCanceledException or HubException or IOException)
        {
            logger.LogWarning("Agent {AgentId} did not answer {Method}: {Message}", agentId, method, e.Message);
        }
    }

    // ---------- Admin commands ----------

    /// <summary>Runs a command on the server's agent and writes it to the security journal.</summary>
    public async Task<AgentResult> CommandAsync(Guid serverId, string method, object?[] args, string? actor, string? details = null,
        TimeSpan? timeout = null, CancellationToken ct = default, Guid? operationId = null,
        Guid? expectedAgentId = null, bool requireTestInstance = false)
    {
        operationId ??= Guid.NewGuid();
        using var operationScope = logger.BeginScope(new Dictionary<string, object> { ["OperationId"] = operationId.Value });
        var (agentId, name, isTestInstance, storedHostname) = await AgentOfAsync(serverId, ct);
        AgentResult result;
        if (agentId is null)
            result = AgentResult.Fail("Сервер не привязан к агенту.");
        else if (expectedAgentId is { } expected && agentId != expected)
            result = AgentResult.Fail("Агент тестового сервера изменился; команда отменена.");
        else if (requireTestInstance && !isTestInstance)
            result = AgentResult.Fail("Сервер больше не помечен как изолированный тестовый; команда отменена.");
        else
        {
            string? installHost = null;
            var installLockAcquired = false;
            var installOutcomeUnknown = false;
            result = AgentResult.Fail("Команду не удалось отправить агенту.");
            try
            {
                var agentSession = connections.Session(agentId.Value);
                var supportsOperationIds = agentSession?.Machine?.Capabilities?.Contains("operation-ids-v1", StringComparer.Ordinal) == true;
                var shouldInvoke = true;
                if (method == AgentMethods.Install && isTestInstance)
                {
                    installHost = agentSession?.Machine?.Hostname ?? storedHostname;
                    if (!supportsOperationIds)
                    {
                        result = AgentResult.Fail("Перед установкой тестового сервера обновите агент до версии с поддержкой operation IDs.");
                        shouldInvoke = false;
                    }
                    else if (string.IsNullOrWhiteSpace(installHost))
                    {
                        result = AgentResult.Fail("Не удалось определить общий хост агента; установка тестового сервера запрещена.");
                        shouldInvoke = false;
                    }
                    else if (connections.HasTestInstallInProgressOnHost(installHost)
                        || !await testInstalls.TryAcquireAsync(installHost, operationId.Value, ct))
                    {
                        result = AgentResult.Fail("На этом хосте уже устанавливается другой тестовый сервер. Дождитесь завершения установки.");
                        shouldInvoke = false;
                    }
                    else
                        installLockAcquired = true;
                }

                if (shouldInvoke)
                {
                    var operationMethod = supportsOperationIds ? method switch
                    {
                        AgentMethods.Install => AgentMethods.InstallWithOperation,
                        AgentMethods.Start => AgentMethods.StartWithOperation,
                        AgentMethods.Stop => AgentMethods.StopWithOperation,
                        AgentMethods.Restart => AgentMethods.RestartWithOperation,
                        AgentMethods.Kill => AgentMethods.KillWithOperation,
                        _ => null,
                    } : null;
                    var commandArgs = operationMethod is null ? args : new object?[] { args[0], operationId.Value };
                    result = await connections.InvokeAsync<AgentResult>(agentId.Value, operationMethod ?? method, commandArgs, timeout, ct);
                }
            }
            catch (Exception e) when (e is AgentOfflineException or OperationCanceledException or HubException or IOException)
            {
                installOutcomeUnknown = installLockAcquired
                    && method == AgentMethods.Install
                    && e is (OperationCanceledException or HubException or IOException);
                result = AgentResult.Fail(e is OperationCanceledException ? "Агент не ответил вовремя." : e is AgentOfflineException ? e.Message : "Агент не смог выполнить команду: " + e.Message);
            }
            finally
            {
                if (installLockAcquired && installHost is not null && !result.Ok && !installOutcomeUnknown)
                    await testInstalls.ReleaseAsync(installHost, operationId.Value);
            }
            if (installLockAcquired && installHost is not null && (result.Ok || installOutcomeUnknown))
            {
                if (installOutcomeUnknown)
                    logger.LogWarning("Test install command outcome is unknown; retaining host lock until operation {OperationId} reaches a terminal agent state", operationId);
                _ = WatchTestInstallAsync(installHost, serverId, agentId.Value, operationId.Value);
            }
        }
        result = result with { OperationId = operationId };
        logger.LogInformation("Server command {Method} completed for {ServerId}; accepted={Accepted}; operation={OperationId}",
            method, serverId, result.Ok, operationId);
        audit.Log($"admin.server.{method.ToLowerInvariant()}", result.Ok, null, actor, null,
            Trim($"operation:{operationId:N}; сервер «{name}»" + (details is null ? "" : ": " + details) + (result.Ok ? "" : " — " + result.Error), 2000));
        return result;
    }

    /// <summary>Asks the agent for data (files, backups, console); no journal entry.</summary>
    public async Task<T?> QueryAsync<T>(Guid serverId, string method, object?[] args, CancellationToken ct = default)
    {
        var (agentId, _, _, _) = await AgentOfAsync(serverId, ct);
        if (agentId is null)
            return default;
        try
        {
            return await connections.InvokeAsync<T>(agentId.Value, method, args, ct: ct);
        }
        catch (Exception e) when (e is AgentOfflineException or OperationCanceledException or HubException or IOException)
        {
            logger.LogInformation("Query {Method} to agent {AgentId} failed: {Message}", method, agentId, e.Message);
            return default;
        }
    }

    private async Task<(Guid? AgentId, string Name, bool IsTestInstance, string? Hostname)> AgentOfAsync(Guid serverId, CancellationToken ct)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var s = await db.Servers.AsNoTracking().Where(x => x.Id == serverId)
            .Select(x => new { x.AgentId, x.Name, x.IsTestInstance, Hostname = x.Agent == null ? null : x.Agent.Hostname })
            .FirstOrDefaultAsync(ct);
        return (s?.AgentId, s?.Name ?? serverId.ToString(), s?.IsTestInstance ?? false, s?.Hostname);
    }

    private async Task WatchTestInstallAsync(string hostname, Guid serverId, Guid agentId, Guid operationId)
    {
        var acceptedAt = time.GetUtcNow();
        try
        {
            while (time.GetUtcNow() - acceptedAt < TimeSpan.FromHours(6))
            {
                var status = connections.Status(serverId, agentId);
                var events = status?.RecentOperations ?? [];
                if (events.Any(e => e.OperationId == operationId && e.Operation == "install"
                    && e.Outcome is "completed" or "failed" or "cancelled"))
                    return;
                if (status is null && time.GetUtcNow() - acceptedAt > TimeSpan.FromMinutes(2))
                    return;
                await Task.Delay(TimeSpan.FromSeconds(1));
            }
            logger.LogWarning("Test install lock for host {Hostname} operation {OperationId} expired after six hours", hostname, operationId);
        }
        finally
        {
            await testInstalls.ReleaseAsync(hostname, operationId);
        }
    }

    // ---------- Parsing helpers (also used to validate admin input) ----------

    [GeneratedRegex(@"^([01]?\d|2[0-3]):([0-5]\d)$")]
    private static partial Regex TimeRegex();

    /// <summary>"4:00, 16:30" → ["04:00", "16:30"]; error names the first bad entry.</summary>
    public static IReadOnlyList<string> ParseTimes(string? text, out string? error)
    {
        error = null;
        var result = new List<string>();
        foreach (var part in (text ?? "").Split([',', ';', ' ', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var m = TimeRegex().Match(part);
            if (!m.Success)
            {
                error ??= $"«{part}» — не время в формате ЧЧ:ММ.";
                continue;
            }
            var t = $"{int.Parse(m.Groups[1].Value):00}:{m.Groups[2].Value}";
            if (!result.Contains(t))
                result.Add(t);
        }
        result.Sort(StringComparer.Ordinal);
        return result;
    }

    [GeneratedRegex(@"^[a-z0-9][a-z0-9.\-]{0,63}$")]
    private static partial Regex PropertyKeyRegex();

    /// <summary>"key=value" per line (# comments allowed) → dictionary; managed keys are rejected.</summary>
    public static IReadOnlyDictionary<string, string> ParseProperties(string? text, out string? error)
    {
        error = null;
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var raw in (text ?? "").Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0 || line.StartsWith('#'))
                continue;
            var eq = line.IndexOf('=');
            var key = eq < 0 ? line : line[..eq].Trim();
            var value = eq < 0 ? "" : line[(eq + 1)..].Trim();
            if (eq < 0 || !PropertyKeyRegex().IsMatch(key) || value.Length > 1000 || value.Contains('\r'))
            {
                error ??= $"Строка «{Trim(line, 60)}» — нужен формат ключ=значение.";
                continue;
            }
            if (ManagedProperties.Contains(key))
            {
                error ??= $"Ключ {key} сайт задаёт сам.";
                continue;
            }
            result[key] = value;
        }
        return result;
    }

    public static IReadOnlyList<string> SplitLines(string? text) =>
        (text ?? "").Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();

    private static string? CleanName(string? name)
    {
        var clean = new string((name ?? "").Where(c => !char.IsControl(c)).ToArray()).Trim();
        return clean.Length == 0 ? null : Trim(clean, 64);
    }

    private static string Trim(string? s, int max) => s is null ? "" : s.Length <= max ? s : s[..max];
}
