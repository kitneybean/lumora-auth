using Lumora.Auth.Data;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;

namespace Lumora.Auth.Tests;

public sealed class TestServerLeaseMigrationTests
{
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
