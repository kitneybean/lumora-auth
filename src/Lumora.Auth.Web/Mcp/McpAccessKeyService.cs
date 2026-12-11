using System.Security.Cryptography;
using System.Text;
using Lumora.Auth.Core.Entities;
using Lumora.Auth.Data;
using Microsoft.EntityFrameworkCore;

namespace Lumora.Auth.Web.Mcp;

public sealed class McpAccessKeyService(IDbContextFactory<LumoraDbContext> dbFactory)
{
    public static readonly TimeSpan MaximumLifetime = TimeSpan.FromDays(90);
    public const string Prefix = "lmc_";
    public const string Scope = "servers:read diagnostics:test-startup";

    public sealed record KeySummary(Guid Id, string Name, string CreatedBy, DateTimeOffset CreatedAt,
        DateTimeOffset ExpiresAt, DateTimeOffset? LastUsedAt, DateTimeOffset? RevokedAt);

    public static string Hash(string token) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(token)));

    public async Task<(KeySummary Key, string Secret)> CreateAsync(string name, string createdBy, CancellationToken ct = default)
    {
        name = name.Trim();
        if (name.Length is < 2 or > 64 || name.Any(char.IsControl))
            throw new ArgumentException("Название ключа должно содержать 2–64 печатных символа.", nameof(name));
        var secret = Prefix + Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        var entity = new McpAccessKey
        {
            Name = name,
            TokenHash = Hash(secret),
            CreatedBy = createdBy.Length > 256 ? createdBy[..256] : createdBy,
            ExpiresAt = DateTimeOffset.UtcNow + MaximumLifetime,
        };
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        db.McpAccessKeys.Add(entity);
        await db.SaveChangesAsync(ct);
        return (Summary(entity), secret);
    }

    public async Task<List<KeySummary>> ListAsync(CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        return await db.McpAccessKeys.AsNoTracking().OrderByDescending(k => k.CreatedAt)
            .Select(k => new KeySummary(k.Id, k.Name, k.CreatedBy, k.CreatedAt, k.ExpiresAt, k.LastUsedAt, k.RevokedAt))
            .ToListAsync(ct);
    }

    public async Task<bool> RevokeAsync(Guid id, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        return await db.McpAccessKeys.Where(k => k.Id == id && k.RevokedAt == null)
            .ExecuteUpdateAsync(s => s.SetProperty(k => k.RevokedAt, DateTimeOffset.UtcNow), ct) > 0;
    }

    public async Task<bool> IsActiveAsync(Guid id, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var now = DateTimeOffset.UtcNow;
        return await db.McpAccessKeys.AnyAsync(k => k.Id == id && k.RevokedAt == null && k.ExpiresAt > now, ct);
    }

    private static KeySummary Summary(McpAccessKey k) =>
        new(k.Id, k.Name, k.CreatedBy, k.CreatedAt, k.ExpiresAt, k.LastUsedAt, k.RevokedAt);
}
