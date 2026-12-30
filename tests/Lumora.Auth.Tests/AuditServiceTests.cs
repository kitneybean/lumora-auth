using Lumora.Auth.Core.Entities;
using Lumora.Auth.Data;
using Lumora.Auth.Web.Security;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Testcontainers.PostgreSql;

namespace Lumora.Auth.Tests;

public sealed class AuditServiceTests
{
    [Fact]
    public void Spool_saturation_is_counted_without_overwriting_older_events()
    {
        using var directory = new TemporaryDirectory();
        var spool = new AuditSpool(directory.Path, maximumPendingEvents: 2);
        using var service = new AuditService(null!, spool, NullLogger<AuditService>.Instance);

        for (var index = 0; index < 4; index++)
            service.Log("test.synthetic", details: $"event {index}");

        Assert.Equal(2, service.Status.Capacity);
        Assert.Equal(2, service.Status.Pending);
        Assert.Equal(2, service.Status.DroppedEvents);
        Assert.Equal(0, service.Status.UnpersistedEvents);
        Assert.Equal(new[] { "event 0", "event 1" }, spool.ReadBatch(10).Select(e => e.Event.Details));
    }

    [Fact]
    public async Task Durable_spool_survives_service_restart_during_database_outage()
    {
        await using var postgres = new PostgreSqlBuilder("postgres:17-alpine").Build();
        await postgres.StartAsync();
        var workingFactory = new WorkingDbContextFactory(postgres.GetConnectionString());
        await using (var setup = workingFactory.CreateDbContext())
            await setup.Database.EnsureCreatedAsync();

        using var directory = new TemporaryDirectory();
        var firstSpool = new AuditSpool(directory.Path);
        using (var firstService = new AuditService(new FailingDbContextFactory(), firstSpool,
                   NullLogger<AuditService>.Instance))
        {
            await firstService.StartAsync(CancellationToken.None);
            firstService.Log("test.durable", details: "survives a process restart");

            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            while (firstService.Status.Pending == 0)
                await Task.Delay(10, timeout.Token);
            await firstService.StopAsync(CancellationToken.None);
            Assert.Equal(1, firstService.Status.Pending);
            Assert.Equal(0, firstService.Status.UnpersistedEvents);
        }

        var restartedSpool = new AuditSpool(directory.Path);
        using var restartedService = new AuditService(workingFactory, restartedSpool,
            NullLogger<AuditService>.Instance);
        await restartedService.StartAsync(CancellationToken.None);
        await restartedService.FlushAsync();
        await restartedService.StopAsync(CancellationToken.None);

        await using var verify = workingFactory.CreateDbContext();
        var persisted = await verify.AuditEvents.SingleAsync(e => e.Action == "test.durable");
        Assert.Equal("survives a process restart", persisted.Details);
        Assert.NotNull(persisted.SpoolId);
        Assert.Equal(0, restartedSpool.PendingCount);
    }

    [Fact]
    public async Task Replay_after_database_commit_before_spool_cleanup_is_idempotent()
    {
        await using var postgres = new PostgreSqlBuilder("postgres:17-alpine").Build();
        await postgres.StartAsync();
        var factory = new WorkingDbContextFactory(postgres.GetConnectionString());
        await using (var setup = factory.CreateDbContext())
            await setup.Database.EnsureCreatedAsync();

        using var directory = new TemporaryDirectory();
        var spool = new AuditSpool(directory.Path);
        var committed = new AuditEvent { Action = "test.idempotent", Details = "single row" };
        Assert.True(spool.TryAppend(committed));
        await using (var db = factory.CreateDbContext())
        {
            db.AuditEvents.Add(committed);
            await db.SaveChangesAsync();
        }

        using var service = new AuditService(factory, spool, NullLogger<AuditService>.Instance);
        await service.StartAsync(CancellationToken.None);
        await service.FlushAsync();
        await service.StopAsync(CancellationToken.None);

        await using var verify = factory.CreateDbContext();
        Assert.Equal(1, await verify.AuditEvents.CountAsync(e => e.Action == "test.idempotent"));
        Assert.Equal(0, spool.PendingCount);
    }

    [Fact]
    public async Task Events_are_retried_and_persisted_after_a_transient_database_outage()
    {
        await using var postgres = new PostgreSqlBuilder("postgres:17-alpine").Build();
        await postgres.StartAsync();
        var factory = new FailsOnceDbContextFactory(postgres.GetConnectionString());
        await using (var setup = factory.CreateWorkingContext())
            await setup.Database.EnsureCreatedAsync();

        using var directory = new TemporaryDirectory();
        var spool = new AuditSpool(directory.Path);
        using var service = new AuditService(factory, spool, NullLogger<AuditService>.Instance);
        await service.StartAsync(CancellationToken.None);
        service.Log("test.synthetic", details: "survives transient database outage");

        await service.FlushAsync();
        Assert.True(factory.Attempts >= 2);
        Assert.Equal(0, service.Status.Pending);
        await service.StopAsync(CancellationToken.None);

        await using var verify = factory.CreateWorkingContext();
        var persisted = await verify.AuditEvents.SingleAsync(e => e.Action == "test.synthetic");
        Assert.Equal("survives transient database outage", persisted.Details);
        Assert.NotNull(persisted.SpoolId);
        Assert.Equal(0, service.Status.UnpersistedEvents);
    }

    private sealed class TemporaryDirectory : IDisposable
    {
        public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "lumora-audit-" + Guid.NewGuid().ToString("N"));
        public TemporaryDirectory() => Directory.CreateDirectory(Path);
        public void Dispose() => Directory.Delete(Path, recursive: true);
    }

    private sealed class FailingDbContextFactory : IDbContextFactory<LumoraDbContext>
    {
        public LumoraDbContext CreateDbContext() => throw new InvalidOperationException("synthetic database outage");

        public Task<LumoraDbContext> CreateDbContextAsync(CancellationToken cancellationToken = default) =>
            Task.FromException<LumoraDbContext>(new InvalidOperationException("synthetic database outage"));
    }

    private sealed class WorkingDbContextFactory(string connectionString) : IDbContextFactory<LumoraDbContext>
    {
        public LumoraDbContext CreateDbContext() => CreateWorkingContext();

        public Task<LumoraDbContext> CreateDbContextAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(CreateWorkingContext());

        public LumoraDbContext CreateWorkingContext()
        {
            var options = new DbContextOptionsBuilder<LumoraDbContext>().UseNpgsql(connectionString).Options;
            return new LumoraDbContext(options);
        }
    }

    private sealed class FailsOnceDbContextFactory(string connectionString) : IDbContextFactory<LumoraDbContext>
    {
        private int _attempts;
        public int Attempts => Volatile.Read(ref _attempts);

        public LumoraDbContext CreateDbContext()
        {
            if (Interlocked.Increment(ref _attempts) == 1)
                throw new InvalidOperationException("synthetic transient database outage");
            return CreateWorkingContext();
        }

        public Task<LumoraDbContext> CreateDbContextAsync(CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (Interlocked.Increment(ref _attempts) == 1)
                return Task.FromException<LumoraDbContext>(new InvalidOperationException("synthetic transient database outage"));
            return Task.FromResult(CreateWorkingContext());
        }

        public LumoraDbContext CreateWorkingContext()
        {
            var options = new DbContextOptionsBuilder<LumoraDbContext>().UseNpgsql(connectionString).Options;
            return new LumoraDbContext(options);
        }
    }
}
