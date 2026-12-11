using System.Security.Claims;
using System.Text.Encodings.Web;
using Lumora.Auth.Data;
using Lumora.Auth.Web.Security;
using Microsoft.AspNetCore.Authentication;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Lumora.Auth.Web.Mcp;

/// <summary>Bearer auth for the narrow MCP endpoint; credentials are revocable and stored only as hashes.</summary>
public sealed class McpBearerAuthenticationHandler(
    IOptionsMonitor<AuthenticationSchemeOptions> options,
    ILoggerFactory logger,
    UrlEncoder encoder,
    IDbContextFactory<LumoraDbContext> dbFactory,
    AutoBanService autoBan)
    : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    public const string SchemeName = "McpAccessKey";
    public const string Role = "LumoraMcp";

    protected override async Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        var header = Request.Headers.Authorization.ToString();
        if (!header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)) return AuthenticateResult.NoResult();
        var token = header[7..].Trim();
        if (!token.StartsWith(McpAccessKeyService.Prefix, StringComparison.Ordinal)) return AuthenticateResult.NoResult();

        await using var db = await dbFactory.CreateDbContextAsync(Context.RequestAborted);
        var tokenHash = McpAccessKeyService.Hash(token);
        var key = await db.McpAccessKeys.AsNoTracking().Where(k => k.TokenHash == tokenHash
                && k.RevokedAt == null && k.ExpiresAt > DateTimeOffset.UtcNow)
            .Select(k => new { k.Id, k.Name, k.ExpiresAt })
            .FirstOrDefaultAsync(Context.RequestAborted);
        if (key is null)
        {
            autoBan.Record(ClientIp.Of(Context), AutoBanService.Offence.FailedLogin);
            return AuthenticateResult.Fail("Unknown, expired, or revoked MCP key");
        }

        var now = DateTimeOffset.UtcNow;
        await db.McpAccessKeys.Where(k => k.Id == key.Id && (k.LastUsedAt == null || k.LastUsedAt < now.AddMinutes(-1)))
            .ExecuteUpdateAsync(s => s.SetProperty(k => k.LastUsedAt, now), Context.RequestAborted);
        var identity = new ClaimsIdentity(
        [
            new Claim(ClaimTypes.NameIdentifier, key.Id.ToString()),
            new Claim(ClaimTypes.Name, key.Name),
            new Claim(ClaimTypes.Role, Role),
            new Claim("mcp_scope", McpAccessKeyService.Scope),
        ], SchemeName);
        return AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), SchemeName));
    }
}
