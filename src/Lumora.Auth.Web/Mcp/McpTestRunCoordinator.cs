using System.Collections.Concurrent;
using System.Threading.Channels;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Lumora.Auth.Web.Mcp;

public sealed record McpTestRunRequest(Guid OperationId, Guid ServerId, Guid AgentId, Guid BuildId,
    int DraftRevision, string Actor, Guid? AccessKeyId);

public sealed record McpTestRunStatus(Guid OperationId, Guid ServerId, Guid BuildId, int DraftRevision,
    string State, string Stage, bool? Passed, string? FailureCategory, DateTimeOffset SubmittedAt,
    DateTimeOffset? CompletedAt);

/// <summary>Runs long server checks outside the MCP request so transports can poll instead of timing out.</summary>
public sealed class McpTestRunCoordinator(
    IServiceScopeFactory scopeFactory,
    ILogger<McpTestRunCoordinator> logger,
    IMcpTestRunLockCoordinator runLocks)
    : BackgroundService
{
    private const int HistoryLimit = 200;
    private readonly Channel<McpTestRunRequest> _queue = Channel.CreateBounded<McpTestRunRequest>(
        new BoundedChannelOptions(16) { FullMode = BoundedChannelFullMode.Wait, SingleReader = true, SingleWriter = false });
    private readonly ConcurrentDictionary<Guid, McpTestRunStatus> _runs = new();
    private readonly ConcurrentDictionary<Guid, Guid> _activeServers = new();
    private readonly ConcurrentQueue<Guid> _history = new();

    internal int HistoryCount => _history.Count;

    public bool TryQueue(McpTestRunRequest request, out McpTestRunStatus? status, out string? reason)
    {
        status = null;
        reason = null;
        if (!_activeServers.TryAdd(request.ServerId, request.OperationId))
        {
            reason = "A startup check is already queued or running for this test server.";
            return false;
        }

        status = new McpTestRunStatus(request.OperationId, request.ServerId, request.BuildId, request.DraftRevision,
            "queued", "queued", null, null, DateTimeOffset.UtcNow, null);
        if (!_runs.TryAdd(request.OperationId, status))
        {
            _activeServers.TryRemove(request.ServerId, out _);
            status = null;
            reason = "This operation ID is already in use.";
            return false;
        }
        if (_queue.Writer.TryWrite(request))
        {
            _history.Enqueue(request.OperationId);
            TrimHistory();
            return true;
        }

        _activeServers.TryRemove(request.ServerId, out _);
        _runs.TryRemove(request.OperationId, out _);
        reason = "The startup check queue is full. Try again later.";
        status = null;
        return false;
    }

    public McpTestRunStatus? GetStatus(Guid operationId) => _runs.GetValueOrDefault(operationId);

    public void SetStage(Guid operationId, string stage)
    {
        if (_runs.TryGetValue(operationId, out var current))
            _runs[operationId] = current with { State = "running", Stage = stage };
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await foreach (var request in _queue.Reader.ReadAllAsync(stoppingToken))
        {
            SetStage(request.OperationId, "install");
            try
            {
                await using var lease = await runLocks.TryAcquireAsync(request.ServerId, stoppingToken);
                if (lease is null)
                {
                    if (_runs.TryGetValue(request.OperationId, out var busy))
                        _runs[request.OperationId] = busy with
                        {
                            State = "failed", Stage = "lock", Passed = false,
                            FailureCategory = "busy", CompletedAt = DateTimeOffset.UtcNow,
                        };
                    continue;
                }
                await using var scope = scopeFactory.CreateAsyncScope();
                var tools = scope.ServiceProvider.GetRequiredService<LumoraMcpTools>();
                var outcome = await tools.ExecuteTestServerStartupAsync(request, stoppingToken);
                if (_runs.TryGetValue(request.OperationId, out var current))
                    _runs[request.OperationId] = current with
                    {
                        State = outcome.Passed ? "passed" : "failed",
                        Stage = outcome.FailureStage ?? "complete",
                        Passed = outcome.Passed,
                        FailureCategory = outcome.FailureCategory,
                        CompletedAt = DateTimeOffset.UtcNow,
                    };
            }
            catch (Exception error)
            {
                logger.LogError(error, "MCP startup check {OperationId} could not complete", request.OperationId);
                if (_runs.TryGetValue(request.OperationId, out var current))
                    _runs[request.OperationId] = current with
                    {
                        State = "failed", Stage = "internal", Passed = false,
                        FailureCategory = "other", CompletedAt = DateTimeOffset.UtcNow,
                    };
            }
            finally
            {
                _activeServers.TryRemove(request.ServerId, out _);
                TrimHistory();
            }
        }
    }

    private void TrimHistory()
    {
        var attempts = _history.Count;
        while (_runs.Count > HistoryLimit && attempts-- > 0 && _history.TryDequeue(out var oldest))
            if (_runs.TryGetValue(oldest, out var status) && status.CompletedAt is not null)
                _runs.TryRemove(oldest, out _);
            else
                _history.Enqueue(oldest);
    }
}
