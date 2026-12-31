using Lumora.Auth.Data;
using Lumora.Auth.Core.Entities;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using Testcontainers.PostgreSql;

namespace Lumora.Auth.Tests;

public sealed class TestServerLeaseMigrationTests
{
    [Fact]
    public async Task Existing_isolated_servers_receive_a_lease_when_migration_runs()
    {
        await using var postgres = new PostgreSqlBuilder("postgres:17-alpine").Build();
        await postgres.StartAsync();

        await using var services = CreateServices(postgres.GetConnectionString());
        await using var db = services.GetRequiredService<LumoraDbContext>();
        var migrator = db.GetService<IMigrator>();
        await migrator.MigrateAsync("20261209160236_TestWhitelistAndDraftRevision");

        var serverId = Guid.NewGuid();
        var productionServerId = Guid.NewGuid();
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO "Servers" ("Id", "Name", "Address", "Port", "SortOrder", "AddToServerList", "AutoConnect", "IsEnabled", "IsTestInstance")
            VALUES ({serverId}, {"Legacy isolated server"}, {"127.0.0.1"}, {25565}, {0}, {true}, {false}, {true}, {true});
            """);
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO "Servers" ("Id", "Name", "Address", "Port", "SortOrder", "AddToServerList", "AutoConnect", "IsEnabled", "IsTestInstance")
            VALUES ({productionServerId}, {"Production server"}, {"127.0.0.2"}, {25566}, {1}, {true}, {false}, {true}, {false});
            """);

        await migrator.MigrateAsync();
        var firstUpgradeExpiry = await db.Servers.Where(server => server.Id == serverId)
            .Select(server => server.TestExpiresAt).SingleAsync();
        await migrator.MigrateAsync();

        var expiries = await db.Servers.Where(server => server.Id == serverId || server.Id == productionServerId)
            .ToDictionaryAsync(server => server.Id, server => server.TestExpiresAt);
        var expiresAt = expiries[serverId];
        Assert.NotNull(expiresAt);
        Assert.InRange(expiresAt.Value - DateTimeOffset.UtcNow, TimeSpan.FromDays(13.99), TimeSpan.FromDays(14.01));
        Assert.Equal(firstUpgradeExpiry, expiresAt);
        Assert.Null(expiries[productionServerId]);
    }

    [Fact]
    public async Task Runtime_identity_model_matches_the_migration_snapshot()
    {
        await using var services = CreateServices("Host=localhost;Database=lumora_model_test;Username=test;Password=test");
        await using var db = services.GetRequiredService<LumoraDbContext>();

        var snapshot = db.GetService<IMigrationsAssembly>().ModelSnapshot!.Model;
        var initializedSnapshot = db.GetService<IModelRuntimeInitializer>().Initialize(snapshot, designTime: true);
        var runtime = db.GetService<IDesignTimeModel>().Model;
        var differ = db.GetService<IMigrationsModelDiffer>();

        Assert.False(differ.HasDifferences(initializedSnapshot.GetRelationalModel(), runtime.GetRelationalModel()));
    }

    private static ServiceProvider CreateServices(string connectionString)
    {
        var services = new ServiceCollection();
        services.AddDbContext<LumoraDbContext>(options => options.UseNpgsql(connectionString));
        services.AddIdentityCore<ApplicationUser>(options => options.Stores.SchemaVersion = IdentitySchemaVersions.Version3)
            .AddRoles<IdentityRole>()
            .AddEntityFrameworkStores<LumoraDbContext>();
        return services.BuildServiceProvider();
    }
}
