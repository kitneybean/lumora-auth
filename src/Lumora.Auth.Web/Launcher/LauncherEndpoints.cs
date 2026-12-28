using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Lumora.Auth.Core.Entities;
using Lumora.Auth.Core.Servers;
using Lumora.Auth.Data;
using Lumora.Auth.Web.Builds;
using Lumora.Auth.Web.Yggdrasil;
using Lumora.Contracts;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;

namespace Lumora.Auth.Web.Launcher;

/// <summary>
/// API for Lumora Launcher: <c>/api/launcher/...</c>. Server list, build manifests and files need
/// the launcher access token (<c>Authorization: Bearer</c>); icons and authlib-injector are public.
/// </summary>
public static class LauncherEndpoints
{
    public const string Prefix = "/api/launcher";

    public static IEndpointRouteBuilder MapLauncherApi(this IEndpointRouteBuilder app)
    {
        var api = app.MapGroup(Prefix).DisableAntiforgery().WithTags("Launcher");

        var secured = api.MapGroup("").AddEndpointFilter(RequireToken);
        secured.MapGet("/servers", Servers);
        secured.MapGet("/builds/{id:guid}/manifest", Manifest);
        secured.MapGet("/files/{sha1}", File);

        api.MapGet("/servers/{id:guid}/icon", Icon);
        api.MapGet("/authlib-injector", AuthlibInjector);
        api.MapGet("/authlib-injector/download", AuthlibInjectorDownload);
        return app;
    }

    private static string PublicUrl(IOptions<LumoraOptions> o) => o.Value.PublicUrl.TrimEnd('/');

    private static async Task<IResult> Servers(HttpContext http, LumoraDbContext db, IOptions<LumoraOptions> options, TokenService tokens, CancellationToken ct)
    {
        PreventSharedCaching(http);
        var url = PublicUrl(options);
        var access = await CurrentAccessAsync(http, tokens, ct);
        var candidates = await db.Servers.AsNoTracking()
            .Where(GameServerVisibility.LauncherEligible)
            .OrderBy(s => s.SortOrder).ThenBy(s => s.Name)
            .Select(s => new
            {
                s.Id, s.Name, s.Description, s.Address, s.Port, s.IconBase64, s.AddToServerList, s.AutoConnect, s.IsTestInstance, s.TestWhitelistJson,
                Build = new { s.GameBuild!.Id, s.GameBuild.Name, Revision = s.IsTestInstance ? s.GameBuild.DraftRevision : s.GameBuild.Revision, s.GameBuild.MinecraftVersion, s.GameBuild.Loader, s.GameBuild.LoaderVersion },
            })
            .ToListAsync(ct);
        var servers = candidates.Where(s => !s.IsTestInstance || IsAllowed(s.TestWhitelistJson, access?.ProfileId)).ToList();

        return Results.Json(servers.Select(s => new LauncherServerDto(
            s.Id, s.Name, s.Description, s.Address, s.Port,
            s.IconBase64 is null ? null : $"{url}{Prefix}/servers/{s.Id}/icon?v={IconVersion(s.IconBase64)}",
            s.AddToServerList, s.AutoConnect,
            new LauncherBuildSummaryDto(s.Build.Id, s.Build.Name, s.Build.Revision, s.Build.MinecraftVersion, s.Build.Loader, s.Build.LoaderVersion))).ToList(),
            LumoraJson.Options);
    }

    private static async Task<IResult> Manifest(Guid id, HttpContext http, LumoraDbContext db, IOptions<LumoraOptions> options, TokenService tokens, CancellationToken ct)
    {
        PreventSharedCaching(http);
        var build = await db.Builds.AsNoTracking().Include(b => b.Files).FirstOrDefaultAsync(b => b.Id == id, ct);
        if (build is null)
            return Results.NotFound();

        var access = await CurrentAccessAsync(http, tokens, ct);
        var testServers = await db.Servers.AsNoTracking()
            .Where(s => s.IsTestInstance && s.IsEnabled && s.GameBuildId == id && s.AddToServerList)
            .Select(s => new { s.Name, s.Address, s.Port, s.IconBase64, s.TestWhitelistJson })
            .ToListAsync(ct);
        var allowedTests = testServers.Where(s => IsAllowed(s.TestWhitelistJson, access?.ProfileId)).ToList();
        BuildManifestDto manifest;
        if (allowedTests.Count > 0)
            manifest = BuildService.ClientManifestOf(build, build.DraftRevision);
        else if (build.IsPublished && build.PublishedManifestJson is { } snapshot)
            manifest = JsonSerializer.Deserialize<BuildManifestDto>(snapshot, LumoraJson.Options)!;
        else
            return Results.NotFound();
        var url = PublicUrl(options);
        var publicServers = await db.Servers.AsNoTracking()
            .Where(s => s.GameBuildId == id && !s.IsTestInstance && s.IsEnabled && s.AddToServerList)
            .OrderBy(s => s.SortOrder).ThenBy(s => s.Name)
            .ToListAsync(ct);
        var serverEntries = publicServers.Select(s => new LauncherServerEntryDto(s.Name, s.ConnectionString, s.IconBase64))
            .Concat(allowedTests.Select(s => new LauncherServerEntryDto(s.Name, s.Port == 25565 ? s.Address : $"{s.Address}:{s.Port}", s.IconBase64)))
            .ToList();

        return Results.Json(manifest with
        {
            Files = manifest.Files.Select(f => f with { Url = $"{url}{Prefix}/files/{f.Sha1}" }).ToList(),
            Servers = serverEntries,
        }, LumoraJson.Options);
    }

    private static async Task<IResult> File(string sha1, HttpContext http, LumoraDbContext db, TokenService tokens, BuildFileStore store, IMemoryCache cache, CancellationToken ct)
    {
        PreventSharedCaching(http);
        if (!store.Exists(sha1))
            return Results.NotFound();
        var access = await CurrentAccessAsync(http, tokens, ct);
        var cacheKey = $"launcher-published-file:{sha1}";
        if (!cache.TryGetValue(cacheKey, out bool isPublishedFile))
        {
            var candidates = await db.BuildFiles.AsNoTracking().Where(f => f.Sha1 == sha1)
                .Join(db.Builds.AsNoTracking().Where(b => b.IsPublished), f => f.GameBuildId, b => b.Id,
                    (f, b) => new { f.Path, b.PublishedManifestJson })
                .ToListAsync(ct);
            isPublishedFile = candidates.Any(c => c.PublishedManifestJson is { } json
                && JsonSerializer.Deserialize<BuildManifestDto>(json, LumoraJson.Options)?.Files.Any(file => file.Sha1 == sha1 && file.Path == c.Path) == true);
            if (isPublishedFile)
                cache.Set(cacheKey, true, TimeSpan.FromMinutes(10));
        }
        var profileId = access?.ProfileId;
        if (!isPublishedFile && profileId.HasValue)
        {
            var lists = await db.Servers.AsNoTracking()
                .Where(s => s.IsTestInstance && s.IsEnabled && s.GameBuild != null && s.GameBuild.Files.Any(f => f.Sha1 == sha1))
                .Select(s => s.TestWhitelistJson).ToListAsync(ct);
            isPublishedFile = lists.Any(list => IsAllowed(list, profileId.Value));
        }
        return isPublishedFile
            ? Results.File(store.PathOf(sha1), "application/octet-stream", enableRangeProcessing: true)
            : Results.NotFound();
    }

    private static async Task<YggdrasilToken?> CurrentAccessAsync(HttpContext http, TokenService tokens, CancellationToken ct)
    {
        var header = http.Request.Headers.Authorization.ToString();
        var token = header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) ? header[7..].Trim() : null;
        return await tokens.FindUsableAsync(token, null, ct);
    }

    private static bool IsAllowed(string? whitelistJson, Guid? profileId)
    {
        if (profileId is null || string.IsNullOrWhiteSpace(whitelistJson))
            return false;
        try
        {
            return JsonSerializer.Deserialize<IReadOnlyList<TestWhitelistProfileDto>>(whitelistJson, LumoraJson.Options)
                ?.Any(entry => entry.ProfileId == profileId.Value) == true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static async Task<IResult> Icon(Guid id, LumoraDbContext db, HttpContext http, CancellationToken ct)
    {
        var icon = await db.Servers.AsNoTracking().Where(s => s.Id == id).Select(s => s.IconBase64).FirstOrDefaultAsync(ct);
        if (icon is null)
            return Results.NotFound();
        http.Response.Headers.CacheControl = "public, max-age=86400";
        return Results.Bytes(Convert.FromBase64String(icon), "image/png");
    }

    private static async Task<IResult> AuthlibInjector(AuthlibInjectorProvider provider, IOptions<LumoraOptions> options, CancellationToken ct)
    {
        var info = await provider.GetAsync(ct);
        return info is null
            ? Results.Problem("authlib-injector is not available yet", statusCode: StatusCodes.Status503ServiceUnavailable)
            : Results.Json(new AuthlibInjectorDto(info.Version, $"{PublicUrl(options)}{Prefix}/authlib-injector/download", info.Sha256), LumoraJson.Options);
    }

    private static async Task<IResult> AuthlibInjectorDownload(AuthlibInjectorProvider provider, CancellationToken ct)
    {
        var info = await provider.GetAsync(ct);
        return info is null
            ? Results.Problem("authlib-injector is not available yet", statusCode: StatusCodes.Status503ServiceUnavailable)
            : Results.File(provider.JarPath, "application/java-archive", $"authlib-injector-{info.Version}.jar");
    }

    private static string IconVersion(string base64) =>
        Convert.ToHexStringLower(SHA1.HashData(Encoding.ASCII.GetBytes(base64)))[..8];

    private static void PreventSharedCaching(HttpContext http) =>
        http.Response.Headers.CacheControl = "private, no-store";

    private static async ValueTask<object?> RequireToken(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        var http = context.HttpContext;
        var header = http.Request.Headers.Authorization.ToString();
        var token = header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) ? header[7..].Trim() : null;
        var tokens = http.RequestServices.GetRequiredService<TokenService>();
        if (await tokens.FindUsableAsync(token, null, http.RequestAborted) is null)
        {
            http.Response.Headers.WWWAuthenticate = "Bearer";
            return Results.Json(new ErrorResponse("UnauthorizedOperationException", "Invalid token."),
                YggdrasilJson.Options, statusCode: StatusCodes.Status401Unauthorized);
        }
        return await next(context);
    }
}
