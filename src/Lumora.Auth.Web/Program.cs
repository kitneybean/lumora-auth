using System.Net;
using Lumora.Auth.Data;
using Lumora.Auth.Web;
using Lumora.Auth.Web.Components;
using Lumora.Auth.Web.Components.Account;
using Lumora.Auth.Web.Yggdrasil;
using Lumora.Auth.Web.Launcher;
using Lumora.Auth.Web.Security;
using Lumora.Auth.Web.Agents;
using Lumora.Auth.Web.Mcp;
using ModelContextProtocol.Server;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;

var builder = WebApplication.CreateBuilder(args);
// Do not advertise the web server in responses.
builder.WebHost.ConfigureKestrel(o => o.AddServerHeader = false);

var lumoraSection = builder.Configuration.GetSection(LumoraOptions.Section);
builder.Services.Configure<LumoraOptions>(lumoraSection);
var securePublicOrigin = lumoraSection.GetValue<bool>(nameof(LumoraOptions.BehindProxy))
    && (lumoraSection.GetValue<string>(nameof(LumoraOptions.PublicUrl))?.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ?? false);
if (securePublicOrigin)
    builder.Services.Configure<CookiePolicyOptions>(options => options.Secure = CookieSecurePolicy.Always);

builder.Services.AddRazorComponents()
    .AddInteractiveServerComponents();

builder.Services.AddCascadingAuthenticationState();
builder.Services.AddScoped<IdentityRedirectManager>();
builder.Services.AddScoped<AuthenticationStateProvider, IdentityRevalidatingAuthenticationStateProvider>();

builder.Services.AddAuthentication(options =>
    {
        options.DefaultScheme = IdentityConstants.ApplicationScheme;
        options.DefaultSignInScheme = IdentityConstants.ExternalScheme;
    })
    .AddIdentityCookies();
builder.Services.PostConfigure<Microsoft.AspNetCore.Authentication.Cookies.CookieAuthenticationOptions>(
    IdentityConstants.ApplicationScheme, options =>
    {
        var publicUrl = lumoraSection.GetValue<string>(nameof(LumoraOptions.PublicUrl))?.TrimEnd('/');
        if (!lumoraSection.GetValue<bool>(nameof(LumoraOptions.BehindProxy))
            || publicUrl is null
            || !publicUrl.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            return;

        options.Events ??= new Microsoft.AspNetCore.Authentication.Cookies.CookieAuthenticationEvents();
        options.Events.OnRedirectToLogin = context =>
        {
            var returnUrl = $"{context.Request.PathBase}{context.Request.Path}{context.Request.QueryString}";
            var loginUrl = $"{publicUrl}/Account/Login?ReturnUrl={Uri.EscapeDataString(returnUrl)}";
            context.Response.Redirect(loginUrl);
            return Task.CompletedTask;
        };
    });
builder.Services.AddAuthorization();

var connectionString = builder.Configuration.GetConnectionString("Lumora")
    ?? throw new InvalidOperationException("Connection string 'Lumora' not found.");
// Scoped context for Identity and requests; factory for interactive (Blazor Server) admin pages.
builder.Services.AddDbContext<LumoraDbContext>(options => options.UseNpgsql(connectionString), optionsLifetime: ServiceLifetime.Singleton);
builder.Services.AddDbContextFactory<LumoraDbContext>(options => options.UseNpgsql(connectionString));
builder.Services.AddDatabaseDeveloperPageExceptionFilter();

builder.Services.AddIdentityCore<ApplicationUser>(options =>
    {
        // E-mail confirmation is off until an SMTP sender is configured.
        options.SignIn.RequireConfirmedAccount = false;
        options.User.RequireUniqueEmail = true;
        options.Password.RequiredLength = 8;
        options.Password.RequireNonAlphanumeric = false;
        options.Stores.SchemaVersion = IdentitySchemaVersions.Version3;
    })
    .AddRoles<IdentityRole>()
    .AddEntityFrameworkStores<LumoraDbContext>()
    .AddSignInManager()
    .AddDefaultTokenProviders()
    .AddErrorDescriber<LumoraIdentityErrorDescriber>();

builder.Services.AddSingleton<Lumora.Auth.Web.Settings.SiteSettingsService>();
builder.Services.AddSingleton<Lumora.Auth.Web.Settings.SmtpEmailSender>();
builder.Services.AddSingleton<IEmailSender<ApplicationUser>>(sp => sp.GetRequiredService<Lumora.Auth.Web.Settings.SmtpEmailSender>());
builder.Services.AddHealthChecks().AddDbContextCheck<LumoraDbContext>();
builder.Services.AddYggdrasil(builder.Configuration);
builder.Services.AddLumoraSecurity(builder.Configuration);
builder.Services.AddScoped<Lumora.Auth.Web.Security.AdminAudit>();
builder.Services.AddScoped<Lumora.Auth.Web.Admin.DiagnosticsExportService>();
builder.Services.AddScoped<Lumora.Auth.Web.Deployments.DeploymentService>();
builder.Services.AddLumoraAgents();
builder.Services.AddHttpContextAccessor();
builder.Services.AddScoped<Lumora.Auth.Web.Mcp.McpAccessKeyService>();
builder.Services.AddScoped<Lumora.Auth.Web.Mcp.LumoraMcpTools>();
builder.Services.AddSingleton<Lumora.Auth.Web.Mcp.IMcpTestRunLockCoordinator>(
    _ => new Lumora.Auth.Web.Mcp.McpTestRunLockCoordinator(connectionString));
builder.Services.AddSingleton<Lumora.Auth.Web.Mcp.McpTestRunCoordinator>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<Lumora.Auth.Web.Mcp.McpTestRunCoordinator>());
builder.Services.AddMcpServer()
    .WithHttpTransport()
    .WithToolsFromAssembly();
builder.Services.AddScoped<Lumora.Auth.Web.Profiles.ProfileService>();
builder.Services.AddScoped<Lumora.Auth.Web.Textures.SkinService>();
builder.Services.AddSingleton<Lumora.Auth.Web.Builds.BuildFileStore>();
builder.Services.AddScoped<Lumora.Auth.Web.Builds.BuildService>();
builder.Services.AddScoped<Lumora.Auth.Web.Builds.ServerService>();
builder.Services.AddScoped<Lumora.Auth.Web.Admin.PlayerAdminService>();
builder.Services.AddSingleton<Lumora.Auth.Web.Launcher.AuthlibInjectorProvider>();
builder.Services.AddSingleton<Lumora.Auth.Web.Launcher.GameVersionsService>();
// Keep Russian text readable in HTML instead of &#x...; escapes (also makes pages smaller).
builder.Services.Configure<Microsoft.Extensions.WebEncoders.WebEncoderOptions>(o =>
    o.TextEncoderSettings = new System.Text.Encodings.Web.TextEncoderSettings(
        System.Text.Unicode.UnicodeRanges.BasicLatin, System.Text.Unicode.UnicodeRanges.Latin1Supplement,
        System.Text.Unicode.UnicodeRanges.Cyrillic, System.Text.Unicode.UnicodeRanges.GeneralPunctuation));
builder.Services.AddSingleton<Lumora.Auth.Web.Showcase.ShowcaseService>();
builder.Services.AddHttpClient(nameof(Lumora.Auth.Web.Showcase.ShowcaseService), c =>
{
    c.Timeout = TimeSpan.FromSeconds(10);
    c.DefaultRequestHeaders.UserAgent.ParseAdd("LumoraAuth/1.0 (launcher release check)");
    c.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
});
builder.Services.AddHttpClient(nameof(Lumora.Auth.Web.Launcher.AuthlibInjectorProvider), c => c.Timeout = TimeSpan.FromMinutes(2));
builder.Services.AddHttpClient(nameof(Lumora.Auth.Web.Launcher.GameVersionsService), c => c.Timeout = TimeSpan.FromSeconds(15));
builder.Services.AddHttpClient(nameof(Lumora.Auth.Web.Builds.BuildService), c =>
{
    c.Timeout = TimeSpan.FromMinutes(5);
    c.DefaultRequestHeaders.UserAgent.ParseAdd("LumoraAuth/1.0 (modpack import)");
});
builder.Services.AddHttpClient(nameof(Lumora.Auth.Web.Deployments.DeploymentService), c =>
{
    c.BaseAddress = new Uri("https://api.github.com/");
    c.Timeout = TimeSpan.FromSeconds(15);
    c.DefaultRequestHeaders.UserAgent.ParseAdd("LumoraAuth-DeploymentControl/1.0");
    c.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
    c.DefaultRequestHeaders.Add("X-GitHub-Api-Version", "2022-11-28");
});

// Keep cookie keys across restarts and container rebuilds.
var dataRoot = Path.GetFullPath(lumoraSection["DataPath"] ?? "data", builder.Environment.ContentRootPath);
builder.Services.AddDataProtection()
    .SetApplicationName("Lumora.Auth")
    .PersistKeysToFileSystem(new DirectoryInfo(Path.Combine(dataRoot, "keys", "data-protection")));

// Behind a reverse proxy (Caddy/nginx): trust X-Forwarded-* so the site knows the real scheme and client IP.
if (lumoraSection.GetValue<bool>("BehindProxy"))
{
    var trustedProxyAddresses = lumoraSection.GetSection(nameof(LumoraOptions.TrustedProxies))
        .Get<string[]>() ?? [];
    var trustedProxies = new List<IPAddress>();
    foreach (var value in trustedProxyAddresses.Where(value => !string.IsNullOrWhiteSpace(value)))
    {
        if (!IPAddress.TryParse(value, out var address))
            throw new InvalidOperationException($"Invalid Lumora:TrustedProxies IP address: {value}");
        trustedProxies.Add(address);
    }

    builder.Services.Configure<Microsoft.AspNetCore.Builder.ForwardedHeadersOptions>(o =>
    {
        o.ForwardedHeaders = Microsoft.AspNetCore.HttpOverrides.ForwardedHeaders.XForwardedFor
            | Microsoft.AspNetCore.HttpOverrides.ForwardedHeaders.XForwardedProto
            | Microsoft.AspNetCore.HttpOverrides.ForwardedHeaders.XForwardedHost;
        foreach (var proxy in trustedProxies)
        {
            o.KnownProxies.Add(proxy);
            // Kestrel on dual-mode sockets can expose an IPv4 peer as an
            // IPv4-mapped IPv6 address (for example, ::ffff:192.168.2.104).
            // Trust only that mapped form of the same explicitly configured IP.
            if (proxy.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)
                o.KnownProxies.Add(proxy.MapToIPv6());
        }
    });
}

var app = builder.Build();

if (lumoraSection.GetValue<bool>("BehindProxy"))
    app.UseForwardedHeaders();
if (securePublicOrigin)
    app.UseCookiePolicy();

// Blocked IPs, scanner probes, hidden /healthz and security headers — before anything else runs.
app.UseLumoraSecurity();

if (app.Environment.IsDevelopment())
{
    app.UseMigrationsEndPoint();
}
else
{
    app.UseExceptionHandler("/Error", createScopeForErrors: true);
    app.UseHsts();
}

if (!lumoraSection.GetValue<bool>(nameof(LumoraOptions.SkipDatabaseInit)))
{
    await DatabaseInitializer.InitializeAsync(app.Services);
    await app.Services.GetRequiredService<Lumora.Auth.Web.Settings.SiteSettingsService>().LoadAsync();
}

// Create or load the texture signing key now rather than on the first game login.
_ = app.Services.GetRequiredService<Lumora.Auth.Core.Yggdrasil.SigningKey>();

app.UseStatusCodePagesWithReExecute("/not-found", createScopeForStatusCodePages: true);
app.UseHttpsRedirection();

app.UseYggdrasilApiLocation();
app.UseRateLimiter();
app.UseAntiforgery();

app.MapHealthChecks("/healthz");
app.MapYggdrasil();
app.MapTextures();
app.MapLauncherApi();
app.MapLumoraAgents();
app.MapMcp("/mcp").RequireAuthorization(Policies.Mcp);
app.MapGet("/admin/diagnostics.json", async (Lumora.Auth.Web.Admin.DiagnosticsExportService diagnostics, CancellationToken ct) =>
{
    var snapshot = await diagnostics.CreateAsync(ct);
    var json = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(snapshot,
        new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web) { WriteIndented = true });
    return Results.File(json, "application/json; charset=utf-8", $"lumora-diagnostics-{DateTimeOffset.UtcNow:yyyyMMdd-HHmmss}Z.json");
}).RequireAuthorization(Policies.Admin);
app.MapStaticAssets();
app.MapRazorComponents<App>()
    .AddInteractiveServerRenderMode();

app.MapAdditionalIdentityEndpoints();

app.Run();

/// <summary>Exposed for WebApplicationFactory in tests.</summary>
public partial class Program;
