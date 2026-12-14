using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Lumora.Auth.Core.Entities;
using Lumora.Auth.Tests.Infrastructure;
using Lumora.Auth.Web.Admin;
using Lumora.Auth.Web.Agents;
using Lumora.Auth.Web.Builds;
using Lumora.Auth.Web.Mcp;
using Lumora.Contracts;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.AspNetCore.Http.Connections;
using Microsoft.AspNetCore.SignalR.Client;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace Lumora.Auth.Tests;

[Collection(AppCollection.Name)]
public sealed class McpApiTests(LumoraAppFactory app)
{
    [Fact]
    public async Task Bearer_key_can_initialize_mcp_but_cannot_call_launcher_api_and_revocation_is_immediate()
    {
        var (summary, secret) = await app.Services.GetRequiredService<McpAccessKeyService>()
            .CreateAsync("integration test", "test-admin");
        using var client = app.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", secret);

        var init = new HttpRequestMessage(HttpMethod.Post, "/mcp")
        {
            Content = new StringContent("""
                {"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-03-26","capabilities":{},"clientInfo":{"name":"lumora-auth-tests","version":"1.0"}}}
                """, Encoding.UTF8, "application/json")
        };
        init.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        init.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));

        using var initialized = await client.SendAsync(init);
        Assert.True(initialized.IsSuccessStatusCode, $"MCP initialize returned {(int)initialized.StatusCode}: {await initialized.Content.ReadAsStringAsync()}");

        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/launcher/servers")).StatusCode);

        Assert.True(await app.Services.GetRequiredService<McpAccessKeyService>().RevokeAsync(summary.Id));
        using var revoked = await client.SendAsync(new HttpRequestMessage(HttpMethod.Post, "/mcp")
        {
            Content = new StringContent("""
                {"jsonrpc":"2.0","id":2,"method":"initialize","params":{"protocolVersion":"2025-03-26","capabilities":{},"clientInfo":{"name":"lumora-auth-tests","version":"1.0"}}}
                """, Encoding.UTF8, "application/json")
        });
        Assert.Equal(HttpStatusCode.Unauthorized, revoked.StatusCode);
    }

    [Fact]
    public async Task Mcp_endpoint_rejects_requests_without_a_bearer_key_or_admin_session()
    {
        using var client = app.CreateClient();
        using var response = await client.PostAsync("/mcp", new StringContent(
            "{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"initialize\",\"params\":{}}",
            Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task Mcp_endpoint_rejects_an_expired_key()
    {
        var (summary, secret) = await app.Services.GetRequiredService<McpAccessKeyService>()
            .CreateAsync("expired integration test", "test-admin");
        await app.WithDbAsync(async db =>
        {
            await db.McpAccessKeys.Where(key => key.Id == summary.Id)
                .ExecuteUpdateAsync(update => update.SetProperty(key => key.ExpiresAt, DateTimeOffset.UtcNow.AddMinutes(-1)));
        });

        using var client = app.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", secret);
        using var response = await client.PostAsync("/mcp", new StringContent(
            "{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"initialize\",\"params\":{}}",
            Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task Official_mcp_client_discovers_and_calls_read_only_diagnostics()
    {
        var (_, secret) = await app.Services.GetRequiredService<McpAccessKeyService>()
            .CreateAsync("client integration test", "test-admin");
        using var http = app.CreateClient();
        var transport = new HttpClientTransport(new HttpClientTransportOptions
        {
            Endpoint = new Uri(http.BaseAddress!, "/mcp"),
            AdditionalHeaders = new Dictionary<string, string> { ["Authorization"] = $"Bearer {secret}" },
        }, http, NullLoggerFactory.Instance, ownsHttpClient: false);

        await using var client = await McpClient.CreateAsync(transport);
        var tools = await client.ListToolsAsync();
        Assert.Contains(tools, tool => tool.Name == "get_diagnostics");
        Assert.Contains(tools, tool => tool.Name == "list_servers");

        var result = await client.CallToolAsync("get_diagnostics", new Dictionary<string, object?>());
        Assert.NotEqual(true, result.IsError);
        Assert.NotEmpty(result.Content);
    }

    [Fact]
    public async Task Mcp_server_list_hides_agent_ids_and_network_endpoints()
    {
        const string privateHostname = "mcp-private-host.example.invalid";
        const string privateAddress = "192.0.2.44";
        const int privatePort = 25678;
        var (joinToken, _) = await app.Services.GetRequiredService<AgentService>()
            .CreateJoinTokenAsync("MCP privacy test agent", "test-admin");
        var machine = new AgentMachineDto("0.2.2", "Linux", "x64", privateHostname, 4, 8192, 20000, 40000);
        var agent = (await app.Services.GetRequiredService<AgentService>()
            .RegisterAsync(new AgentRegisterRequest(joinToken, null, machine), null))!;
        var buildId = await app.Services.GetRequiredService<BuildService>()
            .CreateAsync("MCP privacy test build", "1.21.1", LoaderType.Vanilla, null);
        var serverId = Guid.NewGuid();
        await app.WithDbAsync(async db =>
        {
            db.Servers.Add(new GameServer
            {
                Id = serverId,
                Name = "MCP privacy test server",
                Address = privateAddress,
                Port = privatePort,
                IsEnabled = true,
                GameBuildId = buildId,
                AgentId = agent.AgentId,
            });
            await db.SaveChangesAsync();
        });

        var (_, secret) = await app.Services.GetRequiredService<McpAccessKeyService>()
            .CreateAsync("server list privacy test", "test-admin");
        using var http = app.CreateClient();
        var transport = new HttpClientTransport(new HttpClientTransportOptions
        {
            Endpoint = new Uri(http.BaseAddress!, "/mcp"),
            AdditionalHeaders = new Dictionary<string, string> { ["Authorization"] = $"Bearer {secret}" },
        }, http, NullLoggerFactory.Instance, ownsHttpClient: false);
        await using var client = await McpClient.CreateAsync(transport);

        var result = await client.CallToolAsync("list_servers", new Dictionary<string, object?>());
        Assert.NotEqual(true, result.IsError);
        var output = Assert.IsType<TextContentBlock>(Assert.Single(result.Content)).Text;
        Assert.Contains(serverId.ToString(), output, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(agent.AgentId.ToString(), output, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(privateHostname, output, StringComparison.Ordinal);
        Assert.DoesNotContain(privateAddress, output, StringComparison.Ordinal);
        Assert.DoesNotContain(privatePort.ToString(), output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Diagnostics_snapshot_keeps_operation_id_but_excludes_private_audit_data()
    {
        var operationId = Guid.NewGuid();
        await app.WithDbAsync(db =>
        {
            db.AuditEvents.Add(new AuditEvent
            {
                Action = "admin.test.action",
                Success = false,
                UserName = "private-player@example.invalid",
                Ip = "203.0.113.17",
                Details = $"operation:{operationId:N};password=diagnostic-secret-value",
            });
            return Task.CompletedTask;
        });

        var service = app.Services.GetRequiredService<DiagnosticsExportService>();
        var snapshot = await service.CreateAsync();
        var exported = JsonSerializer.Serialize(snapshot);

        var audit = Assert.Single(snapshot.RecentFailedActions, item => item.OperationId == operationId);
        Assert.Equal("admin.test.action", audit.Action);
        Assert.Contains(operationId.ToString(), exported, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("private-player@example.invalid", exported, StringComparison.Ordinal);
        Assert.DoesNotContain("203.0.113.17", exported, StringComparison.Ordinal);
        Assert.DoesNotContain("diagnostic-secret-value", exported, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Official_mcp_client_cannot_run_startup_check_on_a_production_server()
    {
        var buildId = await app.Services.GetRequiredService<BuildService>()
            .CreateAsync("MCP guard test", "1.21.1", LoaderType.Vanilla, null);
        var serverId = Guid.NewGuid();
        await app.WithDbAsync(db =>
        {
            db.Servers.Add(new GameServer
            {
                Id = serverId,
                Name = "Production MCP guard test",
                Address = "production.example.test",
                IsEnabled = true,
                IsTestInstance = false,
                GameBuildId = buildId,
            });
            return Task.CompletedTask;
        });
        var (_, secret) = await app.Services.GetRequiredService<McpAccessKeyService>()
            .CreateAsync("production guard test", "test-admin");
        using var http = app.CreateClient();
        var transport = new HttpClientTransport(new HttpClientTransportOptions
        {
            Endpoint = new Uri(http.BaseAddress!, "/mcp"),
            AdditionalHeaders = new Dictionary<string, string> { ["Authorization"] = $"Bearer {secret}" },
        }, http, NullLoggerFactory.Instance, ownsHttpClient: false);

        await using var client = await McpClient.CreateAsync(transport);
        var result = await client.CallToolAsync("run_test_server_startup",
            new Dictionary<string, object?> { ["serverId"] = serverId.ToString() });

        Assert.NotEqual(true, result.IsError);
        var text = Assert.IsType<TextContentBlock>(Assert.Single(result.Content)).Text;
        Assert.Contains("Only an isolated test server", text);
    }

    [Fact]
    public async Task Official_mcp_client_can_read_sanitized_logs_from_test_server_only()
    {
        const string privatePlayer = "McpPrivatePlayer";
        const string privateHostname = "mcp-read-host.example.invalid";
        const string privateIp = "203.0.113.77";
        const string privateIpv6 = "2001:db8::1";
        const string privateEmail = "mcp-reader@example.invalid";
        const string privateSecret = "mcp-private-secret-value";
        const string privateBearer = "lmc_abcdefghijklmnopqrstuvwxyz0123456789";
        var (joinToken, _) = await app.Services.GetRequiredService<AgentService>()
            .CreateJoinTokenAsync("MCP test-file agent", "test-admin");
        var machine = new AgentMachineDto("0.2.2", "Linux", "x64", privateHostname, 4, 8192, 20000, 40000,
            Capabilities: ["operation-ids-v1"]);
        var registered = (await app.Services.GetRequiredService<AgentService>()
            .RegisterAsync(new AgentRegisterRequest(joinToken, null, machine), null))!;
        var buildId = await app.Services.GetRequiredService<BuildService>()
            .CreateAsync("MCP test-file build", "1.21.1", LoaderType.Vanilla, null);
        var testServerId = Guid.NewGuid();
        var productionServerId = Guid.NewGuid();
        await app.WithDbAsync(async db =>
        {
            db.Servers.AddRange(
                new GameServer
                {
                    Id = testServerId,
                    Name = "MCP test-file isolated server",
                    Address = "127.0.0.1",
                    Port = 25641,
                    IsEnabled = true,
                    IsTestInstance = true,
                    TestWhitelistJson = JsonSerializer.Serialize(new[] { new { id = Guid.NewGuid(), name = privatePlayer } }),
                    GameBuildId = buildId,
                    AgentId = registered.AgentId,
                },
                new GameServer
                {
                    Id = productionServerId,
                    Name = "MCP test-file production server",
                    Address = "127.0.0.1",
                    Port = 25642,
                    IsEnabled = true,
                    IsTestInstance = false,
                    GameBuildId = buildId,
                    AgentId = registered.AgentId,
                });
            await db.SaveChangesAsync();
        });

        const string log = """
            [12:00:00] [Server thread/ERROR]: Failed to load config for McpPrivatePlayer at 203.0.113.77 and 2001:db8::1 on mcp-read-host.example.invalid; email mcp-reader@example.invalid token=mcp-private-secret-value Authorization: Bearer lmc_abcdefghijklmnopqrstuvwxyz0123456789
                at net.example.ModLoader.load(ModLoader.java:42)
            [12:00:01] [Server thread/INFO]: <McpPrivatePlayer> private chat message
            [12:00:02] [Server thread/INFO]: McpPrivatePlayer joined the game
            """;
        await using var hub = new HubConnectionBuilder()
            .WithUrl(new Uri(app.Server.BaseAddress, AgentEndpoints.HubPath), options =>
            {
                options.Transports = HttpTransportType.LongPolling;
                options.HttpMessageHandlerFactory = _ => app.Server.CreateHandler();
                options.AccessTokenProvider = () => Task.FromResult<string?>(registered.Key);
            })
            .Build();
        hub.On<Guid, string, ServerFileContentDto>(AgentMethods.ReadFile, (_, path) =>
            new ServerFileContentDto(path is "logs/latest.log" or "server.properties" or "eula.txt", null, path,
                path switch
                {
                    "logs/latest.log" => log,
                    "server.properties" => "max-players=20\nserver-port=25641\nrcon.password=secret-property-value\nmotd=private server name\n",
                    "eula.txt" => "# secret from untrusted file\neula=true\nprivate-value=do-not-return\n",
                    _ => null,
                }, true));
        await hub.StartAsync();
        await hub.InvokeAsync<IReadOnlyList<ManagedServerConfigDto>>(AgentHubMethods.Hello, machine);

        var (_, secret) = await app.Services.GetRequiredService<McpAccessKeyService>()
            .CreateAsync("test-file reader", "test-admin");
        using var http = app.CreateClient();
        var transport = new HttpClientTransport(new HttpClientTransportOptions
        {
            Endpoint = new Uri(http.BaseAddress!, "/mcp"),
            AdditionalHeaders = new Dictionary<string, string> { ["Authorization"] = $"Bearer {secret}" },
        }, http, NullLoggerFactory.Instance, ownsHttpClient: false);
        await using var client = await McpClient.CreateAsync(transport);

        var result = await client.CallToolAsync("read_test_server_file", new Dictionary<string, object?>
        {
            ["serverId"] = testServerId.ToString(),
            ["path"] = "logs/latest.log",
        });
        Assert.NotEqual(true, result.IsError);
        var output = Assert.IsType<TextContentBlock>(Assert.Single(result.Content)).Text;
        Assert.Contains("Failed to load config", output, StringComparison.Ordinal);
        Assert.Contains("net.example.ModLoader.load", output, StringComparison.Ordinal);
        Assert.DoesNotContain(privatePlayer, output, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(privateHostname, output, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(privateIp, output, StringComparison.Ordinal);
        Assert.DoesNotContain(privateIpv6, output, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(privateEmail, output, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(privateSecret, output, StringComparison.Ordinal);
        Assert.DoesNotContain(privateBearer, output, StringComparison.Ordinal);
        Assert.DoesNotContain("private chat message", output, StringComparison.Ordinal);

        var propertiesResult = await client.CallToolAsync("read_test_server_file", new Dictionary<string, object?>
        {
            ["serverId"] = testServerId.ToString(),
            ["path"] = "server.properties",
        });
        var propertiesOutput = Assert.IsType<TextContentBlock>(Assert.Single(propertiesResult.Content)).Text;
        Assert.Contains("max-players=20", propertiesOutput, StringComparison.Ordinal);
        Assert.DoesNotContain("server-port", propertiesOutput, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("secret-property-value", propertiesOutput, StringComparison.Ordinal);
        Assert.DoesNotContain("private server name", propertiesOutput, StringComparison.Ordinal);

        var eulaResult = await client.CallToolAsync("read_test_server_file", new Dictionary<string, object?>
        {
            ["serverId"] = testServerId.ToString(),
            ["path"] = "eula.txt",
        });
        var eulaOutput = Assert.IsType<TextContentBlock>(Assert.Single(eulaResult.Content)).Text;
        Assert.Contains("eula=true", eulaOutput, StringComparison.Ordinal);
        Assert.DoesNotContain("private-value", eulaOutput, StringComparison.Ordinal);
        Assert.DoesNotContain("secret from untrusted file", eulaOutput, StringComparison.Ordinal);

        var productionResult = await client.CallToolAsync("read_test_server_file", new Dictionary<string, object?>
        {
            ["serverId"] = productionServerId.ToString(),
            ["path"] = "logs/latest.log",
        });
        Assert.NotEqual(true, productionResult.IsError);
        var productionOutput = Assert.IsType<TextContentBlock>(Assert.Single(productionResult.Content)).Text;
        Assert.Contains("Only isolated test servers can be read", productionOutput, StringComparison.Ordinal);

        var sensitivePathResult = await client.CallToolAsync("read_test_server_file", new Dictionary<string, object?>
        {
            ["serverId"] = testServerId.ToString(),
            ["path"] = "whitelist.json",
        });
        Assert.NotEqual(true, sensitivePathResult.IsError);
        Assert.Contains("Only server.properties", Assert.IsType<TextContentBlock>(Assert.Single(sensitivePathResult.Content)).Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Startup_check_returns_an_operation_id_while_agent_install_is_still_running()
    {
        var (joinToken, _) = await app.Services.GetRequiredService<AgentService>().CreateJoinTokenAsync("MCP async test agent", "test-admin");
        var machine = new AgentMachineDto("0.2.2", "Linux", "x64", "mcp-test-host", 4, 8192, 20000, 40000,
            Capabilities: ["operation-ids-v1"]);
        var registered = (await app.Services.GetRequiredService<AgentService>()
            .RegisterAsync(new AgentRegisterRequest(joinToken, null, machine), null))!;
        var buildId = await app.Services.GetRequiredService<BuildService>()
            .CreateAsync("MCP async startup test", "1.21.1", LoaderType.Vanilla, null);
        var serverId = Guid.NewGuid();
        await app.WithDbAsync(async db =>
        {
            db.Servers.Add(new GameServer
            {
                Id = serverId,
                Name = "MCP isolated startup test",
                Address = "mcp-test.example.test",
                Port = 25630,
                IsEnabled = true,
                IsTestInstance = true,
                GameBuildId = buildId,
                AgentId = registered.AgentId,
            });
            await db.SaveChangesAsync();
        });

        await using var hub = new HubConnectionBuilder()
            .WithUrl(new Uri(app.Server.BaseAddress, AgentEndpoints.HubPath), options =>
            {
                options.Transports = HttpTransportType.LongPolling;
                options.HttpMessageHandlerFactory = _ => app.Server.CreateHandler();
                options.AccessTokenProvider = () => Task.FromResult<string?>(registered.Key);
            })
            .Build();
        var installRequested = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        hub.On<Guid, Guid, AgentResult>(AgentMethods.InstallWithOperation, (_, _) =>
        {
            installRequested.TrySetResult();
            return AgentResult.Success;
        });
        await hub.StartAsync();
        await hub.InvokeAsync<IReadOnlyList<ManagedServerConfigDto>>(AgentHubMethods.Hello, machine);

        var (keySummary, secret) = await app.Services.GetRequiredService<McpAccessKeyService>()
            .CreateAsync("async startup integration test", "test-admin");
        var (pollKeySummary, pollSecret) = await app.Services.GetRequiredService<McpAccessKeyService>()
            .CreateAsync("async startup poll integration test", "test-admin");
        try
        {
            using var http = app.CreateClient();
            var transport = new HttpClientTransport(new HttpClientTransportOptions
            {
                Endpoint = new Uri(http.BaseAddress!, "/mcp"),
                AdditionalHeaders = new Dictionary<string, string> { ["Authorization"] = $"Bearer {secret}" },
            }, http, NullLoggerFactory.Instance, ownsHttpClient: false);
            await using var client = await McpClient.CreateAsync(transport);

            using var pollHttp = app.CreateClient();
            var pollTransport = new HttpClientTransport(new HttpClientTransportOptions
            {
                Endpoint = new Uri(pollHttp.BaseAddress!, "/mcp"),
                AdditionalHeaders = new Dictionary<string, string> { ["Authorization"] = $"Bearer {pollSecret}" },
            }, pollHttp, NullLoggerFactory.Instance, ownsHttpClient: false);
            await using var pollClient = await McpClient.CreateAsync(pollTransport);

            var result = await client.CallToolAsync("run_test_server_startup",
                new Dictionary<string, object?> { ["serverId"] = serverId.ToString() });
            Assert.NotEqual(true, result.IsError);
            var response = JsonDocument.Parse(Assert.IsType<TextContentBlock>(Assert.Single(result.Content)).Text);
            Assert.True(response.RootElement.GetProperty("accepted").GetBoolean());
            var operationId = response.RootElement.GetProperty("status").GetProperty("operationId").GetGuid();

            await installRequested.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var statusResult = await pollClient.CallToolAsync("get_test_server_startup_status",
                new Dictionary<string, object?> { ["operationId"] = operationId.ToString() });
            var status = JsonDocument.Parse(Assert.IsType<TextContentBlock>(Assert.Single(statusResult.Content)).Text);
            Assert.Equal("running", status.RootElement.GetProperty("state").GetString());
            Assert.Equal("install", status.RootElement.GetProperty("stage").GetString());

            Assert.True(await app.Services.GetRequiredService<McpAccessKeyService>().RevokeAsync(keySummary.Id));
            await AssertEventuallyAsync(async () =>
            {
                var polled = await pollClient.CallToolAsync("get_test_server_startup_status",
                    new Dictionary<string, object?> { ["operationId"] = operationId.ToString() });
                using var parsed = JsonDocument.Parse(Assert.IsType<TextContentBlock>(Assert.Single(polled.Content)).Text);
                return parsed.RootElement.GetProperty("state").GetString() == "failed";
            });
        }
        finally
        {
            await app.Services.GetRequiredService<McpAccessKeyService>().RevokeAsync(keySummary.Id);
            await app.Services.GetRequiredService<McpAccessKeyService>().RevokeAsync(pollKeySummary.Id);
        }
    }

    private static async Task AssertEventuallyAsync(Func<Task<bool>> condition)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (!timeout.IsCancellationRequested)
        {
            if (await condition()) return;
            await Task.Delay(50);
        }
        Assert.Fail("The expected asynchronous operation state was not reached.");
    }
}
