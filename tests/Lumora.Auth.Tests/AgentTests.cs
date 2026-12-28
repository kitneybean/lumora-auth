using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using Lumora.Auth.Core.Entities;
using Lumora.Auth.Data;
using Lumora.Auth.Tests.Infrastructure;
using Lumora.Auth.Web;
using Lumora.Auth.Web.Agents;
using Lumora.Auth.Web.Builds;
using Lumora.Contracts;
using Microsoft.AspNetCore.Http.Connections;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Lumora.Auth.Tests;

/// <summary>Site side of the agent protocol, driven by a fake agent over a real SignalR connection.</summary>
[Collection(AppCollection.Name)]
public class AgentTests(LumoraAppFactory app)
{
    private static readonly AgentMachineDto Machine = new("0.1.0", "Linux", "x64", "test-host", 8, 16384, 100_000, 200_000,
        ServiceName: "lumora-agent.service");

    private AgentService Agents => app.Services.GetRequiredService<AgentService>();
    private AgentConnectionManager Connections => app.Services.GetRequiredService<AgentConnectionManager>();

    [Fact]
    public async Task Join_token_works_once_and_bad_tokens_are_refused()
    {
        var (token, _) = await Agents.CreateJoinTokenAsync("Node A", "admin");
        var http = app.CreateClient();

        var ok = await http.PostAsJsonAsync("/api/agent/register", new AgentRegisterRequest(token, null, Machine), LumoraJson.Options);
        Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
        var registered = (await ok.Content.ReadFromJsonAsync<AgentRegisterResponse>(LumoraJson.Options))!;
        Assert.Equal("Node A", registered.Name);
        Assert.StartsWith(AgentKeys.KeyPrefix, registered.Key);

        // The key is stored only as a hash.
        await app.WithDbAsync(async db =>
        {
            var agent = await db.Agents.SingleAsync(a => a.Id == registered.AgentId);
            Assert.NotEqual(registered.Key, agent.KeyHash);
            Assert.Equal(AgentKeys.Hash(registered.Key), agent.KeyHash);
            Assert.Equal("test-host", agent.Hostname);
        });

        var again = await http.PostAsJsonAsync("/api/agent/register", new AgentRegisterRequest(token, null, Machine), LumoraJson.Options);
        Assert.Equal(HttpStatusCode.Forbidden, again.StatusCode);
        var junk = await http.PostAsJsonAsync("/api/agent/register", new AgentRegisterRequest("lmj_nope", null, Machine), LumoraJson.Options);
        Assert.Equal(HttpStatusCode.Forbidden, junk.StatusCode);
    }

    [Fact]
    public async Task Agent_gets_its_servers_answers_commands_and_reports_status()
    {
        var (agentId, key) = await RegisterAsync("Node B");
        var serverId = await CreateManagedServerAsync("Agent Realm", agentId, 25601);
        var otherId = await CreateManagedServerAsync("Someone Else", null, 25602);

        var started = new TaskCompletionSource<Guid>();
        await using var hub = Connect(key);
        hub.On<Guid, AgentResult>(AgentMethods.Start, id =>
        {
            started.TrySetResult(id);
            return AgentResult.Success;
        });
        hub.On<Guid, string, AgentResult>(AgentMethods.SendCommand, (_, cmd) =>
            cmd == "list" ? AgentResult.Success : AgentResult.Fail("unknown"));
        await hub.StartAsync();

        var configs = await hub.InvokeAsync<List<ManagedServerConfigDto>>(AgentHubMethods.Hello, Machine);
        var config = Assert.Single(configs);
        Assert.Equal(serverId, config.ServerId);
        Assert.Equal(25601, config.Port);
        Assert.False(config.EulaAccepted);
        Assert.True(Connections.IsOnline(agentId));

        // Admin command → agent → result, written to the journal.
        var result = await Agents.CommandAsync(serverId, AgentMethods.Start, [serverId], "admin");
        Assert.True(result.Ok, result.Error);
        Assert.Equal(serverId, await started.Task.WaitAsync(TimeSpan.FromSeconds(10)));
        var failed = await Agents.CommandAsync(serverId, AgentMethods.SendCommand, [serverId, "oops"], "admin", "oops");
        Assert.False(failed.Ok);

        // Reports about own servers are accepted, about others ignored.
        await hub.InvokeAsync(AgentHubMethods.Status, Report(serverId, ManagedServerState.Running, "Steve"));
        await hub.InvokeAsync(AgentHubMethods.Status, Report(otherId, ManagedServerState.Running, "Intruder"));
        await hub.InvokeAsync(AgentHubMethods.Console, new ConsoleLinesDto(serverId, ["[Server thread/INFO]: Done (3.2s)!"]));
        Assert.Equal(["Steve"], Connections.Status(serverId, agentId)!.Players);
        Assert.Null(Connections.Status(otherId, agentId));
        Assert.Contains(Connections.Console(serverId), l => l.Contains("Done"));

        await app.WithDbAsync(async db =>
            Assert.True(await db.AuditEvents.AnyAsync(e => e.Action == "admin.server.start" && e.Success && e.Details!.Contains("Agent Realm"))));
    }

    [Fact]
    public async Task Test_command_rejects_a_server_that_is_no_longer_isolated_or_on_the_expected_agent()
    {
        var (agentId, _) = await RegisterAsync("Guarded test node");
        var serverId = await CreateManagedServerAsync("Guarded test server", agentId, 25603);

        var productionRejected = await Agents.CommandAsync(serverId, AgentMethods.Start, [serverId], "admin",
            expectedAgentId: agentId, requireTestInstance: true);
        Assert.False(productionRejected.Ok);
        Assert.Contains("изолирован", productionRejected.Error, StringComparison.OrdinalIgnoreCase);

        var staleAgentRejected = await Agents.CommandAsync(serverId, AgentMethods.Start, [serverId], "admin",
            expectedAgentId: Guid.NewGuid(), requireTestInstance: true);
        Assert.False(staleAgentRejected.Ok);
        Assert.Contains("Агент тестового сервера изменился", staleAgentRejected.Error, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Test_installs_are_serialized_across_agents_on_the_same_host()
    {
        var hostname = "shared-test-host-" + Guid.NewGuid().ToString("N");
        var machine = Machine with { Hostname = hostname, Capabilities = ["operation-ids-v1"] };
        var (firstAgentId, firstKey) = await RegisterAsync("Test host A", machine);
        var (secondAgentId, secondKey) = await RegisterAsync("Test host B", machine);
        var firstServerId = await CreateManagedServerAsync("Test server A", firstAgentId, 25631);
        var secondServerId = await CreateManagedServerAsync("Test server B", secondAgentId, 25632);
        await app.WithDbAsync(async db =>
        {
            await db.Servers.Where(server => server.Id == firstServerId || server.Id == secondServerId)
                .ExecuteUpdateAsync(update => update.SetProperty(server => server.IsTestInstance, true));
        });

        var firstInstallInvoked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondInstallInvoked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var firstHub = Connect(firstKey);
        await using var secondHub = Connect(secondKey);
        firstHub.On<Guid, Guid, AgentResult>(AgentMethods.InstallWithOperation, (_, _) =>
        {
            firstInstallInvoked.TrySetResult();
            return AgentResult.Success;
        });
        secondHub.On<Guid, Guid, AgentResult>(AgentMethods.InstallWithOperation, (_, _) =>
        {
            secondInstallInvoked.TrySetResult();
            return AgentResult.Success;
        });
        await firstHub.StartAsync();
        await secondHub.StartAsync();
        await firstHub.InvokeAsync<List<ManagedServerConfigDto>>(AgentHubMethods.Hello, machine);
        await secondHub.InvokeAsync<List<ManagedServerConfigDto>>(AgentHubMethods.Hello, machine);

        Guid? installOperationId = null;
        try
        {
            var first = await Agents.CommandAsync(firstServerId, AgentMethods.Install, [firstServerId], "admin");
            Assert.True(first.Ok, first.Error);
            installOperationId = first.OperationId;
            await firstInstallInvoked.Task.WaitAsync(TimeSpan.FromSeconds(5));

            var connectionString = app.Services.GetRequiredService<IConfiguration>().GetConnectionString("Lumora")!;
            await using (var secondReplicaCoordinator = new TestInstallCoordinator(connectionString))
                Assert.False(await secondReplicaCoordinator.TryAcquireAsync(hostname, Guid.NewGuid()));

            var second = await Agents.CommandAsync(secondServerId, AgentMethods.Install, [secondServerId], "admin");
            Assert.False(second.Ok);
            Assert.Contains("устанавливается другой тестовый сервер", second.Error, StringComparison.OrdinalIgnoreCase);
            Assert.False(secondInstallInvoked.Task.IsCompleted);
        }
        finally
        {
            if (installOperationId is { } operationId)
                await app.Services.GetRequiredService<TestInstallCoordinator>().ReleaseAsync(hostname, operationId);
        }
    }

    [Fact]
    public async Task Timed_out_test_install_keeps_host_lock_until_agent_operation_is_terminal()
    {
        var hostname = "uncertain-test-host-" + Guid.NewGuid().ToString("N");
        var machine = Machine with { Hostname = hostname, Capabilities = ["operation-ids-v1"] };
        var (agentId, key) = await RegisterAsync("Uncertain test host", machine);
        var serverId = await CreateManagedServerAsync("Uncertain test install", agentId, 25633);
        await app.WithDbAsync(async db =>
            await db.Servers.Where(server => server.Id == serverId)
                .ExecuteUpdateAsync(update => update.SetProperty(server => server.IsTestInstance, true)));

        var installInvoked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var pendingAgentResponse = new TaskCompletionSource<AgentResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var hub = Connect(key);
        hub.On<Guid, Guid, AgentResult>(AgentMethods.InstallWithOperation, (_, _) =>
        {
            installInvoked.TrySetResult();
            return pendingAgentResponse.Task;
        });
        await hub.StartAsync();
        await hub.InvokeAsync<List<ManagedServerConfigDto>>(AgentHubMethods.Hello, machine);

        Guid? operationId = null;
        try
        {
            using var cancellation = new CancellationTokenSource();
            var command = Agents.CommandAsync(serverId, AgentMethods.Install, [serverId], "admin",
                timeout: TimeSpan.FromSeconds(10), ct: cancellation.Token);
            await installInvoked.Task.WaitAsync(TimeSpan.FromSeconds(5));
            cancellation.Cancel();
            var result = await command;
            Assert.False(result.Ok);
            operationId = result.OperationId;

            var connectionString = app.Services.GetRequiredService<IConfiguration>().GetConnectionString("Lumora")!;
            await using var secondReplicaCoordinator = new TestInstallCoordinator(connectionString);
            Assert.False(await secondReplicaCoordinator.TryAcquireAsync(hostname, Guid.NewGuid()));
        }
        finally
        {
            if (operationId is { } id)
                await app.Services.GetRequiredService<TestInstallCoordinator>().ReleaseAsync(hostname, id);
            pendingAgentResponse.TrySetResult(AgentResult.Fail("Test operation cleaned up."));
        }
    }

    [Fact]
    public async Task Revoking_agent_keeps_its_servers_assigned_for_recovery()
    {
        var (agentId, _) = await RegisterAsync("Node with servers");
        var serverId = await CreateManagedServerAsync("Persistent Realm", agentId, 25604);

        await Agents.RevokeAsync(agentId, "admin");

        var agent = Assert.Single(await Agents.ListAsync(), a => a.Id == agentId);
        Assert.True(agent.IsRevoked);
        Assert.Contains(agent.Servers, server => server.Id == serverId);

        await app.WithDbAsync(async db =>
        {
            var server = await db.Servers.SingleAsync(s => s.Id == serverId);
            Assert.Equal(agentId, server.AgentId);
            Assert.True(server.IsEnabled);
        });
    }

    [Fact]
    public async Task Test_copy_is_assigned_to_online_dedicated_agent_on_same_host()
    {
        var (productionId, _) = await RegisterAsync("Production host");
        var (testAgentId, testKey) = await RegisterAsync("Isolated test host");
        var buildId = await WithBuilds(async builds =>
        {
            var id = await builds.CreateAsync("Test pack", "1.21.1", LoaderType.NeoForge, "21.1.77");
            await builds.PublishAsync(id);
            return id;
        });
        var sourceId = await CreateManagedServerAsync("Production realm", productionId, 25610, buildId);
        await app.WithDbAsync(async db =>
        {
            var source = await db.Servers.SingleAsync(server => server.Id == sourceId);
            source.EulaAcceptedAt = DateTimeOffset.UtcNow;
            source.EulaAcceptedBy = "test-admin";
        });

        Assert.Contains("production-серверами", await Agents.SetTestAgentAsync(productionId, true, "admin"));
        Assert.Null(await Agents.SetTestAgentAsync(testAgentId, true, "admin"));
        await using var hub = Connect(testKey);
        hub.On<ManagedServerConfigDto, AgentResult>(AgentMethods.ApplyConfig, _ => AgentResult.Success);
        await hub.StartAsync();
        await hub.InvokeAsync<List<ManagedServerConfigDto>>(AgentHubMethods.Hello, Machine);

        var (test, error) = await app.Services.GetRequiredService<ServerService>().CreateTestInstanceAsync(sourceId);

        Assert.Null(error);
        Assert.NotNull(test);
        Assert.Equal(testAgentId, test.AgentId);
        Assert.NotEqual(productionId, test.AgentId);
        Assert.True(test.IsTestInstance);
        Assert.Null(test.EulaAcceptedAt);
        Assert.Null(test.EulaAcceptedBy);
        Assert.NotNull(test.TestExpiresAt);
        Assert.InRange(test.TestExpiresAt.Value - DateTimeOffset.UtcNow,
            TimeSpan.FromDays(13.9), TimeSpan.FromDays(14.1));
        await app.WithDbAsync(async db =>
        {
            Assert.Equal(productionId, (await db.Servers.SingleAsync(s => s.Id == sourceId)).AgentId);
            Assert.Equal(testAgentId, (await db.Servers.SingleAsync(s => s.Id == test!.Id)).AgentId);
        });
    }

    [Fact]
    public async Task Extending_test_lease_sets_a_new_fourteen_day_deadline()
    {
        var (agentId, _) = await RegisterAsync("Lease extension host");
        var serverId = await CreateManagedServerAsync("Leased test realm", agentId, 25619);
        await app.WithDbAsync(async db =>
        {
            var server = await db.Servers.SingleAsync(item => item.Id == serverId);
            server.IsTestInstance = true;
            server.TestExpiresAt = DateTimeOffset.UtcNow.AddDays(-1);
        });

        var (expiresAt, error) = await app.Services.GetRequiredService<ServerService>()
            .ExtendTestLeaseAsync(serverId);

        Assert.Null(error);
        Assert.NotNull(expiresAt);
        Assert.InRange(expiresAt.Value - DateTimeOffset.UtcNow,
            TimeSpan.FromDays(13.9), TimeSpan.FromDays(14.1));
        await app.WithDbAsync(async db =>
        {
            var stored = (await db.Servers.SingleAsync(item => item.Id == serverId)).TestExpiresAt;
            Assert.NotNull(stored);
            Assert.InRange(Math.Abs((stored.Value - expiresAt.Value).Ticks), 0, TimeSpan.FromMicroseconds(2).Ticks);
        });
    }

    [Fact]
    public async Task Deleting_production_server_removes_panel_record_without_remote_file_deletion()
    {
        var (agentId, _) = await RegisterAsync("Production deletion host");
        var serverId = await CreateManagedServerAsync("Persistent production realm", agentId, 25611);

        var error = await app.Services.GetRequiredService<ServerService>().DeleteAsync(serverId);

        Assert.Null(error);
        await app.WithDbAsync(async db => Assert.False(await db.Servers.AnyAsync(server => server.Id == serverId)));
    }

    [Fact]
    public async Task Deleting_managed_server_files_waits_for_agent_confirmation()
    {
        var (agentId, key) = await RegisterAsync("Production cleanup host");
        var serverId = await CreateManagedServerAsync("Cleanup realm", agentId, 25614);
        await using var hub = Connect(key);
        var removeCalled = new TaskCompletionSource<(Guid ServerId, bool DeleteFiles)>(TaskCreationOptions.RunContinuationsAsynchronously);
        hub.On<Guid, bool, AgentResult>(AgentMethods.RemoveServer, (id, deleteFiles) =>
        {
            removeCalled.TrySetResult((id, deleteFiles));
            return AgentResult.Success;
        });
        await hub.StartAsync();
        await hub.InvokeAsync<List<ManagedServerConfigDto>>(AgentHubMethods.Hello, Machine);

        var error = await app.Services.GetRequiredService<ServerService>().DeleteAsync(serverId, deleteFiles: true);

        Assert.Null(error);
        Assert.Equal((serverId, true), await removeCalled.Task.WaitAsync(TimeSpan.FromSeconds(10)));
        await app.WithDbAsync(async db => Assert.False(await db.Servers.AnyAsync(server => server.Id == serverId)));
    }

    [Fact]
    public async Task Deleting_server_files_while_agent_is_offline_keeps_record_and_data()
    {
        var (agentId, _) = await RegisterAsync("Offline cleanup host");
        var serverId = await CreateManagedServerAsync("Offline realm", agentId, 25615);

        var error = await app.Services.GetRequiredService<ServerService>().DeleteAsync(serverId, deleteFiles: true);

        Assert.Contains("Файлы и мир сохранены", error);
        await app.WithDbAsync(async db => Assert.True(await db.Servers.AnyAsync(server => server.Id == serverId)));
    }

    [Fact]
    public async Task Agent_orphan_inventory_is_read_only_until_admin_confirms_cleanup()
    {
        var (agentId, key) = await RegisterAsync("Orphan inventory host");
        var orphanId = Guid.NewGuid();
        await using var hub = Connect(key);
        hub.On<IReadOnlyList<OrphanedServerDataDto>>(AgentMethods.ListOrphanedServerData,
            () => [new OrphanedServerDataDto(orphanId, 512, 64)]);
        var deleteCalled = new TaskCompletionSource<Guid>(TaskCreationOptions.RunContinuationsAsynchronously);
        hub.On<Guid, AgentResult>(AgentMethods.DeleteOrphanedServerData, id =>
        {
            deleteCalled.TrySetResult(id);
            return AgentResult.Success;
        });
        await hub.StartAsync();
        await hub.InvokeAsync<List<ManagedServerConfigDto>>(AgentHubMethods.Hello, Machine);

        var (items, error) = await app.Services.GetRequiredService<AgentService>().ListOrphanedServerDataAsync(agentId);
        Assert.Null(error);
        Assert.Equal(new OrphanedServerDataDto(orphanId, 512, 64), Assert.Single(items!));

        var deleted = await app.Services.GetRequiredService<AgentService>()
            .DeleteOrphanedServerDataAsync(agentId, orphanId, "admin");
        Assert.True(deleted.Ok);
        Assert.Equal(orphanId, await deleteCalled.Task.WaitAsync(TimeSpan.FromSeconds(10)));
    }

    [Fact]
    public async Task Deleting_test_copy_waits_for_agent_confirmation_before_removing_record()
    {
        var (agentId, key) = await RegisterAsync("Test deletion host");
        var serverId = await CreateManagedServerAsync("Disposable test realm", agentId, 25612);
        await app.WithDbAsync(async db =>
        {
            var server = await db.Servers.SingleAsync(item => item.Id == serverId);
            server.IsTestInstance = true;
        });

        await using var hub = Connect(key);
        var removeCalled = new TaskCompletionSource<(Guid ServerId, bool DeleteFiles)>(TaskCreationOptions.RunContinuationsAsynchronously);
        hub.On<Guid, bool, AgentResult>(AgentMethods.RemoveServer, (id, deleteFiles) =>
        {
            removeCalled.TrySetResult((id, deleteFiles));
            return AgentResult.Success;
        });
        await hub.StartAsync();
        await hub.InvokeAsync<List<ManagedServerConfigDto>>(AgentHubMethods.Hello, Machine);

        var error = await app.Services.GetRequiredService<ServerService>().DeleteAsync(serverId);

        Assert.Null(error);
        Assert.Equal((serverId, true), await removeCalled.Task.WaitAsync(TimeSpan.FromSeconds(10)));
        await app.WithDbAsync(async db => Assert.False(await db.Servers.AnyAsync(server => server.Id == serverId)));
    }

    [Fact]
    public async Task Failed_test_copy_cleanup_keeps_panel_record()
    {
        var (agentId, key) = await RegisterAsync("Test cleanup failure host");
        var serverId = await CreateManagedServerAsync("Retained test realm", agentId, 25613);
        await app.WithDbAsync(async db =>
        {
            var server = await db.Servers.SingleAsync(item => item.Id == serverId);
            server.IsTestInstance = true;
        });

        await using var hub = Connect(key);
        hub.On<Guid, bool, AgentResult>(AgentMethods.RemoveServer, (_, _) => AgentResult.Fail("cleanup failed"));
        await hub.StartAsync();
        await hub.InvokeAsync<List<ManagedServerConfigDto>>(AgentHubMethods.Hello, Machine);

        var error = await app.Services.GetRequiredService<ServerService>().DeleteAsync(serverId);

        Assert.Contains("Файлы и мир сохранены", error);
        await app.WithDbAsync(async db => Assert.True(await db.Servers.AnyAsync(server => server.Id == serverId)));
    }

    [Fact]
    public async Task Server_manifest_contains_server_files_and_files_are_limited_to_own_builds()
    {
        var (agentId, key) = await RegisterAsync("Node C");
        var (_, otherKey) = await RegisterAsync("Node D");
        var buildId = await WithBuilds(async b =>
        {
            var id = await b.CreateAsync("Agent pack", "1.21.1", LoaderType.NeoForge, "21.1.77");
            await b.AddFileAsync(id, "mods/common.jar", Bytes("common"));
            await b.AddFileAsync(id, "mods/server.jar", Bytes("server side"));
            await b.AddFileAsync(id, "mods/client.jar", Bytes("client side"));
            var build = (await b.GetAsync(id))!;
            await b.UpdateFileAsync(build.Files.Single(f => f.Path == "mods/server.jar").Id, FileSide.Server, FileInstallMode.Required, null);
            await b.UpdateFileAsync(build.Files.Single(f => f.Path == "mods/client.jar").Id, FileSide.Client, FileInstallMode.Required, null);
            await b.PublishAsync(id);
            return id;
        });
        var serverId = await CreateManagedServerAsync("Pack Realm", agentId, 25603, buildId);

        var http = AgentClient(key);
        var manifest = (await http.GetFromJsonAsync<ServerManifestDto>($"/api/agent/servers/{serverId}/manifest", LumoraJson.Options))!;
        Assert.Equal(["mods/common.jar", "mods/server.jar"], manifest.Files.Select(f => f.Path).ToArray());
        Assert.Equal($"{LumoraAppFactory.PublicUrl}/api/yggdrasil", manifest.YggdrasilUrl);
        var serverJar = manifest.Files.Single(f => f.Path == "mods/server.jar");
        Assert.Equal("server side", await http.GetStringAsync(new Uri(serverJar.Url).PathAndQuery));

        // Another agent sees neither the server nor its files; no key, no access.
        var other = AgentClient(otherKey);
        Assert.Equal(HttpStatusCode.NotFound, (await other.GetAsync($"/api/agent/servers/{serverId}/manifest")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await other.GetAsync(new Uri(serverJar.Url).PathAndQuery)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await app.CreateClient().GetAsync($"/api/agent/servers/{serverId}/manifest")).StatusCode);
    }

    [Fact]
    public async Task Revoked_agent_is_disconnected_and_locked_out()
    {
        var (agentId, key) = await RegisterAsync("Node E");
        await using var hub = Connect(key);
        var closed = new TaskCompletionSource();
        hub.Closed += _ => { closed.TrySetResult(); return Task.CompletedTask; };
        await hub.StartAsync();
        await hub.InvokeAsync<List<ManagedServerConfigDto>>(AgentHubMethods.Hello, Machine);

        await Agents.RevokeAsync(agentId, "admin");
        await closed.Task.WaitAsync(TimeSpan.FromSeconds(15));
        Assert.False(Connections.IsOnline(agentId));

        await using var again = Connect(key);
        await Assert.ThrowsAnyAsync<Exception>(() => again.StartAsync());
    }

    [Fact]
    public async Task Install_script_points_to_this_site()
    {
        var script = await app.CreateClient().GetStringAsync("/agent/install.sh");
        Assert.StartsWith("#!/usr/bin/env bash", script);
        Assert.Contains($"SITE_URL=\"{LumoraAppFactory.PublicUrl}\"", script);
        Assert.Contains("download_limited", script);
        Assert.Contains("release archive contains an unexpected, linked, or duplicate entry", script);
        Assert.Contains("timeout 120s gh attestation verify", script);
        Assert.DoesNotContain("tar -xzf", script);
        Assert.DoesNotContain("\r", script);

        var windowsScript = await app.CreateClient().GetStringAsync("/agent/install.ps1");
        Assert.Contains("function Download-Limited", windowsScript);
        Assert.Contains("ResponseHeadersRead", windowsScript);
        Assert.Contains("archive.Entries.Count -ne 1", windowsScript);
        Assert.DoesNotContain("Invoke-WebRequest -Uri", windowsScript);
        Assert.Contains("$serviceCreatedByThisAttempt", windowsScript);
        Assert.Contains("Remove-Item -LiteralPath $installedExecutable", windowsScript);

        var bootstrap = await app.CreateClient().GetStringAsync("/agent/updater-bootstrap.sh");
        Assert.Contains("release.json", bootstrap);
        Assert.Contains("4 * 1024 * 1024", bootstrap);
        Assert.Contains("512 * 1024 * 1024", bootstrap);
        Assert.Contains("timeout --kill-after=10s 120s gh attestation verify", bootstrap);
        Assert.Contains("max_expanded_archive_size = 1024 * 1024 * 1024", bootstrap);
        Assert.Contains("BoundedReader(expanded_archive, max_expanded_archive_size)", bootstrap);
        Assert.Contains("tarfile.open(fileobj=bounded_archive, mode=\"r|\")", bootstrap);
        Assert.DoesNotContain("tar -xzf", bootstrap);
        Assert.DoesNotContain("__AGENT_REPO__", bootstrap);
    }

    [Fact]
    public async Task Panel_update_targets_the_current_platform_release_for_linux_and_windows()
    {
        var linuxRelease = new AgentReleaseInfo(new Version(0, 3, 0), "v0.3.0", "test release",
            "https://example.invalid/releases/v0.3.0", false,
            new HashSet<string>(StringComparer.Ordinal)
            {
                "lumora-agent-linux-x64.tar.gz", "lumora-agent-linux-x64.tar.gz.attestation.jsonl",
                "lumora-agent-win-x64.zip", "lumora-agent-win-x64.zip.attestation.jsonl",
            });
        var repository = app.Services.GetRequiredService<IOptions<LumoraOptions>>().Value.AgentRepository;
        app.Services.GetRequiredService<IMemoryCache>().Set(
            "agent-latest-release:" + repository.ToLowerInvariant(), linuxRelease, TimeSpan.FromMinutes(5));

        var (legacyId, legacyKey) = await RegisterAsync("Linux legacy updater test", Machine with { ServiceName = null });
        await using (var legacyHub = Connect(legacyKey))
        {
            await legacyHub.StartAsync();
            await legacyHub.InvokeAsync<List<ManagedServerConfigDto>>(AgentHubMethods.Hello, Machine with { ServiceName = null });
            var legacyResult = await Agents.UpdateAgentAsync(legacyId, linuxRelease.Tag, "admin");
            Assert.False(legacyResult.Ok);
            Assert.Contains("адресный updater", legacyResult.Error ?? "", StringComparison.OrdinalIgnoreCase);
        }

        var (linuxId, linuxKey) = await RegisterAsync("Linux updater test");
        var requestedVersion = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var linuxHub = Connect(linuxKey);
        linuxHub.On<string, AgentResult>(AgentMethods.UpdateAgent, tag =>
        {
            requestedVersion.TrySetResult(tag);
            return AgentResult.Success;
        });
        await linuxHub.StartAsync();
        await linuxHub.InvokeAsync<List<ManagedServerConfigDto>>(AgentHubMethods.Hello, Machine);

        var linuxResult = await Agents.UpdateAgentAsync(linuxId, linuxRelease.Tag, "admin");
        Assert.True(linuxResult.Ok, linuxResult.Error);
        Assert.Equal(linuxRelease.Tag, await requestedVersion.Task.WaitAsync(TimeSpan.FromSeconds(5)));

        var windowsMachine = Machine with { Os = "Windows", Architecture = "x64" };
        var (windowsId, windowsKey) = await RegisterAsync("Windows updater test", windowsMachine);
        var windowsRequest = new TaskCompletionSource<AgentUpdateRequest>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var windowsHub = Connect(windowsKey);
        windowsHub.On<AgentUpdateRequest, AgentResult>(AgentMethods.UpdateWindowsAgent, request =>
        {
            windowsRequest.TrySetResult(request);
            return AgentResult.Success;
        });
        await windowsHub.StartAsync();
        await windowsHub.InvokeAsync<List<ManagedServerConfigDto>>(AgentHubMethods.Hello, windowsMachine);

        var windowsResult = await Agents.UpdateAgentAsync(windowsId, linuxRelease.Tag, "admin");
        Assert.True(windowsResult.Ok, windowsResult.Error);
        var updateRequest = await windowsRequest.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(linuxRelease.Tag, updateRequest.Version);
        Assert.Equal(repository, updateRequest.Repository);
    }

    [Theory]
    [InlineData("4:00, 16:30", new[] { "04:00", "16:30" }, false)]
    [InlineData("25:00", new string[0], true)]
    [InlineData("", new string[0], false)]
    public void Times_are_parsed(string text, string[] expected, bool hasError)
    {
        Assert.Equal(expected, AgentService.ParseTimes(text, out var error));
        Assert.Equal(hasError, error is not null);
    }

    [Fact]
    public void Managed_properties_cannot_be_overridden()
    {
        var props = AgentService.ParseProperties("# comment\nmotd=Hello\nmax-players = 50\nserver-port=1", out var error);
        Assert.Equal("Hello", props["motd"]);
        Assert.Equal("50", props["max-players"]);
        Assert.False(props.ContainsKey("server-port"));
        Assert.NotNull(error);
    }

    // ------------------------------------------------------------------

    private async Task<(Guid AgentId, string Key)> RegisterAsync(string name, AgentMachineDto? machine = null)
    {
        var (token, _) = await Agents.CreateJoinTokenAsync(name, "admin");
        var r = await Agents.RegisterAsync(new AgentRegisterRequest(token, null, machine ?? Machine), null);
        return (r!.AgentId, r.Key);
    }

    private async Task<Guid> CreateManagedServerAsync(string name, Guid? agentId, int port, Guid? buildId = null)
    {
        var server = new GameServer { Name = name, Address = "agent.test", Port = port, GameBuildId = buildId, AgentId = agentId };
        await app.WithDbAsync(async db =>
        {
            db.Servers.Add(server);
            await db.SaveChangesAsync();
        });
        return server.Id;
    }

    private HubConnection Connect(string key) =>
        new HubConnectionBuilder()
            .WithUrl(new Uri(app.Server.BaseAddress, AgentEndpoints.HubPath), o =>
            {
                o.Transports = HttpTransportType.LongPolling;
                o.HttpMessageHandlerFactory = _ => app.Server.CreateHandler();
                o.AccessTokenProvider = () => Task.FromResult<string?>(key);
            })
            .Build();

    private HttpClient AgentClient(string key)
    {
        var client = app.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", key);
        return client;
    }

    private static ServerStatusReportDto Report(Guid id, ManagedServerState state, params string[] players) =>
        new(id, state, null, null, null, 1, players, 12.5, 2048, 500, DateTimeOffset.UtcNow, null);

    private async Task<T> WithBuilds<T>(Func<BuildService, Task<T>> action)
    {
        await using var scope = app.Services.CreateAsyncScope();
        return await action(scope.ServiceProvider.GetRequiredService<BuildService>());
    }

    private static MemoryStream Bytes(string text) => new(Encoding.UTF8.GetBytes(text));
}
