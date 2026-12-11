using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Lumora.Auth.Core.Entities;
using Lumora.Auth.Tests.Infrastructure;
using Lumora.Auth.Web.Admin;
using Lumora.Auth.Web.Builds;
using Lumora.Auth.Web.Mcp;
using Lumora.Contracts;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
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
}
