using System.Linq.Expressions;
using Lumora.Auth.Core.Entities;

namespace Lumora.Auth.Core.Servers;

public enum LauncherVisibility
{
    Disabled,
    MissingBuild,
    BuildNotPublished,
    TestWhitelist,
    Public,
}

/// <summary>Shared visibility rules for the launcher API and admin diagnostics.</summary>
public static class GameServerVisibility
{
    public static Expression<Func<GameServer, bool>> LauncherEligible =>
        server => server.IsEnabled && server.GameBuild != null &&
            (server.IsTestInstance || (server.GameBuild.IsPublished && server.GameBuild.PublishedManifestJson != null));

    public static LauncherVisibility GetLauncherVisibility(GameServer server)
    {
        if (!server.IsEnabled)
            return LauncherVisibility.Disabled;
        if (server.GameBuild is null)
            return LauncherVisibility.MissingBuild;
        if (!server.IsTestInstance && (!server.GameBuild.IsPublished || server.GameBuild.PublishedManifestJson is null))
            return LauncherVisibility.BuildNotPublished;
        return server.IsTestInstance ? LauncherVisibility.TestWhitelist : LauncherVisibility.Public;
    }

    public static bool IsShownOnWebsite(GameServer server) => !server.IsTestInstance;
}
