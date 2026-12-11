using Lumora.Auth.Core.Entities;
using Lumora.Auth.Core.Servers;

namespace Lumora.Auth.Tests;

public class GameServerVisibilityTests
{
    [Fact]
    public void Disabled_server_is_hidden_from_launcher_but_remains_on_website()
    {
        var server = Server();
        server.IsEnabled = false;

        Assert.Equal(LauncherVisibility.Disabled, GameServerVisibility.GetLauncherVisibility(server));
        Assert.True(GameServerVisibility.IsShownOnWebsite(server));
    }

    [Fact]
    public void Enabled_server_without_build_is_hidden_from_launcher()
    {
        var server = Server();
        server.GameBuild = null;

        Assert.Equal(LauncherVisibility.MissingBuild, GameServerVisibility.GetLauncherVisibility(server));
    }

    [Fact]
    public void Production_server_requires_published_build_and_manifest()
    {
        var server = Server();
        Assert.Equal(LauncherVisibility.BuildNotPublished, GameServerVisibility.GetLauncherVisibility(server));

        server.GameBuild!.IsPublished = true;
        Assert.Equal(LauncherVisibility.BuildNotPublished, GameServerVisibility.GetLauncherVisibility(server));

        server.GameBuild.PublishedManifestJson = "{}";
        Assert.Equal(LauncherVisibility.Public, GameServerVisibility.GetLauncherVisibility(server));
    }

    [Fact]
    public void Test_server_is_whitelist_only_and_never_shown_on_website()
    {
        var server = Server();
        server.IsTestInstance = true;

        Assert.Equal(LauncherVisibility.TestWhitelist, GameServerVisibility.GetLauncherVisibility(server));
        Assert.False(GameServerVisibility.IsShownOnWebsite(server));
    }

    private static GameServer Server() => new()
    {
        Name = "Test server",
        Address = "example.test",
        IsEnabled = true,
        GameBuild = new GameBuild { Name = "Test pack", MinecraftVersion = "1.21.1" },
    };
}
