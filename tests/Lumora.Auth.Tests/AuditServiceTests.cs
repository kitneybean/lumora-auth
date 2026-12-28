using Lumora.Auth.Data;
using Lumora.Auth.Web.Security;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Testcontainers.PostgreSql;

namespace Lumora.Auth.Tests;

public sealed class AuditServiceTests
{
    [Fact]
    public void Queue_saturation_is_counted_without_overwriting_older_events()
    {
        using var service = new AuditService(null!, NullLogger<AuditService>.Instance);

        for (var index = 0; index < AuditService.QueueCapacity + 2; index++)
            service.Log("test.synthetic");

        Assert.Equal(AuditService.QueueCapacity, service.Status.Pending);
        Assert.Equal(2, service.Status.DroppedEvents);
        Assert.Equal(0, service.Status.UnpersistedEvents);
    }

    [Fact]
    public async Task Events_still_pending_during_a_database_outage_are_counted_if_service_stops()
    {
        var factory = new FailingDbContextFactory();
        using var service = new AuditService(factory, NullLogger<AuditService>.Instance);
        await service.StartAsync(CancellationToken.None);
        service.Log("test.synthetic");

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        while (service.Status.Pending == 0 || factory.Attempts == 0)
            await Task.Delay(10, timeout.Token);

        await service.StopAsync(CancellationToken.None);
        Assert.Equal(1, service.Status.UnpersistedEvents);
        Assert.Equal(0, service.Status.DroppedEvents);
    }

    [Fact]
    public async Task Events_are_retried_and_persisted_after_a_transient_database_outage()
    {
        await using var postgres = new PostgreSqlBuilder("postgres:17-alpine").Build();
        await postgres.StartAsync();
        var factory = new FailsOnceDbContextFactory(postgres.GetConnectionString());
        await using (var setup = factory.CreateWorkingContext())
            await setup.Database.EnsureCreatedAsync();

        using var service = new AuditService(factory, NullLogger<AuditService>.Instance);
        await service.StartAsync(CancellationToken.None);
        service.Log("test.synthetic", details: "survives transient database outage");

        await service.FlushAsync();
        Assert.True(factory.Attempts >= 2);
        Assert.Equal(0, service.Status.Pending);
        await service.StopAsync(CancellationToken.None);

        await using var verify = factory.CreateWorkingContext();
        var persisted = await verify.AuditEvents.SingleAsync(e => e.Action == "test.synthetic");
        Assert.Equal("survives transient database outage", persisted.Details);
        Assert.Equal(0, service.Status.UnpersistedEvents);
        Assert.Equal(0, service.Status.Pending);
    }

    private sealed class FailingDbContextFactory : IDbContextFactory<LumoraDbContext>
    {
        private int _attempts;
        public int Attempts => Volatile.Read(ref _attempts);

        public LumoraDbContext CreateDbContext()
        {
            Interlocked.Increment(ref _attempts);
            throw new InvalidOperationException("synthetic database outage");
        }

        public Task<LumoraDbContext> CreateDbContextAsync(CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _attempts);
            return Task.FromException<LumoraDbContext>(new InvalidOperationException("synthetic database outage"));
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
