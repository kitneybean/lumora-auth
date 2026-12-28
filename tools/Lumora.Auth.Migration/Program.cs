using System.IO.Compression;
using System.Data;
using System.Security.Cryptography;
using System.Text.Json;
using Lumora.Auth.Core.Entities;
using Lumora.Auth.Core.Textures;
using Lumora.Auth.Data;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;

const string Usage = "Usage: lumora-auth-migration export --archive <path> [--data-path <path>]\n" +
                     "       lumora-auth-migration import --archive <path> [--dry-run | --confirm <token>] [--data-path <path>]\n" +
                     "Set ConnectionStrings__Lumora and optionally LUMORA_EXPORT_PASSWORD; otherwise the password is prompted securely.";
if (args.Length == 0 || args[0] is "--help" or "-h")
{
    Console.WriteLine(Usage);
    return 0;
}

try
{
    var command = args[0];
    var archivePath = Option(args, "--archive") ?? throw new ArgumentException("--archive is required.");
    var dataPath = Option(args, "--data-path") ?? Environment.GetEnvironmentVariable("LUMORA_DATA_PATH");
    if (string.IsNullOrWhiteSpace(dataPath)) throw new ArgumentException("Set LUMORA_DATA_PATH or pass --data-path.");
    var connection = Environment.GetEnvironmentVariable("ConnectionStrings__Lumora");
    if (string.IsNullOrWhiteSpace(connection)) throw new ArgumentException("Set ConnectionStrings__Lumora to the source or target PostgreSQL connection string.");

    var password = ReadPassword(command == "export");
    var services = new ServiceCollection();
    services.AddDbContext<LumoraDbContext>(options => options.UseNpgsql(connection));
    services.AddIdentityCore<ApplicationUser>(options => options.Stores.SchemaVersion = IdentitySchemaVersions.Version3)
        .AddRoles<IdentityRole>()
        .AddEntityFrameworkStores<LumoraDbContext>();
    await using var provider = services.BuildServiceProvider();
    await using var db = provider.GetRequiredService<LumoraDbContext>();
    await RequireCurrentSchemaAsync(db);
    var paths = Path.GetFullPath(dataPath);
    EnsureNoReparsePointAncestors(paths);
    Directory.CreateDirectory(paths);
    EnsureNoReparsePointAncestors(paths);
    var service = new MigrationArchive(db, paths);

    if (command == "export")
    {
        if (File.Exists(archivePath)) throw new IOException("Archive already exists; choose a new path so an existing backup cannot be overwritten.");
        var fullArchivePath = Path.GetFullPath(archivePath);
        Directory.CreateDirectory(Path.GetDirectoryName(fullArchivePath)!);
        await service.ExportAsync(fullArchivePath, password);
        Console.WriteLine($"Encrypted export written: {fullArchivePath}");
    }
    else if (command == "import")
    {
        var dryRun = args.Contains("--dry-run", StringComparer.Ordinal);
        var confirmation = Option(args, "--confirm");
        if (dryRun == (confirmation is not null))
            throw new ArgumentException("Run either --dry-run first or import with the confirmation token returned by a ready dry-run.");
        var summary = await service.ImportAsync(Path.GetFullPath(archivePath), password, dryRun, confirmation);
        Console.WriteLine(summary);
    }
    else throw new ArgumentException("Command must be export or import.\n" + Usage);
    return 0;
}
catch (Exception e)
{
    Console.Error.WriteLine($"Migration utility failed: {e.Message}");
    return 1;
}

static string? Option(string[] args, string name)
{
    var index = Array.IndexOf(args, name);
    return index >= 0 && index + 1 < args.Length ? args[index + 1] : null;
}

static string ReadPassword(bool confirm)
{
    var env = Environment.GetEnvironmentVariable("LUMORA_EXPORT_PASSWORD");
    if (!string.IsNullOrEmpty(env))
    {
        if (env.Length < 14) throw new ArgumentException("LUMORA_EXPORT_PASSWORD must be at least 14 characters.");
        return env;
    }
    var first = ReadHidden("Archive password (at least 14 characters): ");
    if (first.Length < 14) throw new ArgumentException("Password must be at least 14 characters.");
    if (confirm && !CryptographicOperations.FixedTimeEquals(System.Text.Encoding.UTF8.GetBytes(first), System.Text.Encoding.UTF8.GetBytes(ReadHidden("Repeat password: "))))
        throw new ArgumentException("Passwords did not match.");
    return first;
}

static string ReadHidden(string prompt)
{
    Console.Write(prompt);
    var chars = new List<char>();
    while (true)
    {
        var key = Console.ReadKey(intercept: true);
        if (key.Key == ConsoleKey.Enter) break;
        if (key.Key == ConsoleKey.Backspace) { if (chars.Count > 0) chars.RemoveAt(chars.Count - 1); continue; }
        if (!char.IsControl(key.KeyChar)) chars.Add(key.KeyChar);
    }
    Console.WriteLine();
    return new string(chars.ToArray());
}

static async Task RequireCurrentSchemaAsync(LumoraDbContext db)
{
    var latest = db.Database.GetMigrations().LastOrDefault() ?? throw new InvalidOperationException("No EF migrations were found.");
    var applied = (await db.Database.GetAppliedMigrationsAsync()).LastOrDefault();
    if (!string.Equals(latest, applied, StringComparison.Ordinal))
        throw new InvalidOperationException($"Database schema is not current (latest={latest}, applied={applied ?? "none"}). Apply app migrations before export/import.");
}

static void EnsureNoReparsePointAncestors(string path)
{
    var current = new DirectoryInfo(Path.GetFullPath(path));
    while (current is not null)
    {
        try
        {
            if ((File.GetAttributes(current.FullName) & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException($"Migration data path contains a symbolic link or reparse point: {current.FullName}");
        }
        catch (FileNotFoundException)
        {
            // Check existing parents when the final directory does not exist yet.
        }
        catch (DirectoryNotFoundException)
        {
            // Check existing parents when one of the path segments is not created yet.
        }
        current = current.Parent;
    }
}

sealed class MigrationArchive(LumoraDbContext db, string dataPath)
{
    private const int FormatVersion = 1;
    private const long MaxArchiveBytes = 2L * 1024 * 1024 * 1024;
    private const long MaxJsonEntryBytes = 512L * 1024 * 1024;
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web) { WriteIndented = false };
    private string TexturePath(string hash)
    {
        if (hash.Length != 64 || hash.Any(c => !Uri.IsHexDigit(c)))
            throw new InvalidDataException("Database contains an invalid texture hash.");
        var directory = Path.Combine(dataPath, "textures");
        var path = Path.Combine(directory, hash + ".png");
        EnsureNoReparsePoints(path);
        return path;
    }

    private static void EnsureNoReparsePoints(string path)
    {
        var current = Path.GetFullPath(path);
        while (true)
        {
            try
            {
                if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                    throw new InvalidDataException($"Migration data path contains a symbolic link or reparse point: {current}");
            }
            catch (FileNotFoundException)
            {
                // Continue upward to validate existing parents of a not-yet-created texture.
            }
            catch (DirectoryNotFoundException)
            {
                // Continue upward to validate existing parents of a not-yet-created texture.
            }

            var parent = Directory.GetParent(current);
            if (parent is null)
                return;
            current = parent.FullName;
        }
    }

    public async Task ExportAsync(string archivePath, string password)
    {
        var temp = TempFile();
        try
        {
            await using var snapshotTransaction = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead);
            var snapshot = await ReadSnapshotAsync();
            await snapshotTransaction.CommitAsync();
            await using (var file = CreatePrivateFile(temp, FileAccess.ReadWrite))
            using (var zip = new ZipArchive(file, ZipArchiveMode.Create, leaveOpen: true))
            {
                var contentHashes = new Dictionary<string, string>(StringComparer.Ordinal);
                foreach (var texture in snapshot.Textures)
                {
                    var pngPath = TexturePath(texture.Hash);
                    if (!File.Exists(pngPath)) throw new FileNotFoundException($"Texture file is missing for hash {texture.Hash}.");
                    var bytes = await ReadTextureFileAsync(pngPath, texture.Hash);
                    var checkedImage = TextureImages.Process(bytes, texture.Type);
                    if (checkedImage.Hash != texture.Hash || checkedImage.Width != texture.Width || checkedImage.Height != texture.Height)
                        throw new InvalidDataException($"Texture metadata does not match file for hash {texture.Hash}.");
                    contentHashes[$"textures/{texture.Hash}.png"] = Convert.ToHexStringLower(SHA256.HashData(bytes));
                    var entry = zip.CreateEntry($"textures/{texture.Hash}.png", CompressionLevel.Optimal);
                    await using var target = entry.Open();
                    await target.WriteAsync(bytes);
                }
                var manifest = new ArchiveManifest(FormatVersion, snapshot.SchemaMigration, DateTimeOffset.UtcNow,
                    snapshot.Users.Count, snapshot.Profiles.Count, snapshot.Textures.Count,
                    "AspNetUsers password hashes, linked logins, roles/claims, and Identity user tokens are included. Yggdrasil game sessions and operational records are excluded.", contentHashes);
                await WriteJsonAsync(zip, "manifest.json", manifest);
                await WriteJsonAsync(zip, "accounts.json", snapshot);
            }
            using (var verifyZip = ZipFile.OpenRead(temp))
                if (verifyZip.GetEntry("accounts.json")?.Length > MaxJsonEntryBytes)
                    throw new InvalidDataException("Account snapshot exceeds the 512 MiB format limit.");
            await EncryptFileAsync(temp, archivePath, password);
        }
        finally { DeleteTemp(temp); }
    }

    public async Task<string> ImportAsync(string archivePath, string password, bool dryRun, string? confirmation)
    {
        var temp = TempFile();
        try
        {
            var archiveSha256 = await ArchiveSha256Async(archivePath);
            await DecryptFileAsync(archivePath, temp, password);
            await using var input = File.OpenRead(temp);
            using var zip = new ZipArchive(input, ZipArchiveMode.Read);
            EnsureUniqueEntryNames(zip);
            var manifest = await ReadJsonAsync<ArchiveManifest>(zip, "manifest.json");
            if (manifest.FormatVersion != FormatVersion) throw new InvalidDataException($"Unsupported archive version {manifest.FormatVersion}.");
            var snapshot = await ReadJsonAsync<AccountSnapshot>(zip, "accounts.json");
            ValidateSnapshot(snapshot, manifest);
            ValidateEntryAllowlist(zip, snapshot);
            var currentSchema = (await db.Database.GetAppliedMigrationsAsync()).Last();
            if (snapshot.SchemaMigration != currentSchema) throw new InvalidDataException($"Archive schema {snapshot.SchemaMigration} does not match target schema {currentSchema}.");
            await ValidateTextureEntriesAsync(zip, snapshot, manifest);
            var target = await InspectImportTargetAsync();
            var expectedConfirmation = ConfirmationToken(archiveSha256, currentSchema, target);
            if (dryRun)
                return JsonSerializer.Serialize(new
                {
                    dryRun = true,
                    ready = target.Conflicts.Count == 0,
                    confirmationToken = expectedConfirmation,
                    source = new { accounts = snapshot.Users.Count, profiles = snapshot.Profiles.Count, textures = snapshot.Textures.Count },
                    target = new { accounts = target.Accounts, profiles = target.Profiles, activeSessions = target.ActiveSessions, textures = target.Textures },
                    targetRolesPresent = target.Roles,
                    conflicts = target.Conflicts
                }, JsonOptions);
            if (target.Conflicts.Count != 0)
                throw new InvalidOperationException("Import target conflicts: " + string.Join("; ", target.Conflicts));
            if (!ConfirmationMatches(confirmation, expectedConfirmation))
                throw new InvalidOperationException("Confirmation token does not match this archive and target database state. Run --dry-run again and use its token.");
            await ImportSnapshotAsync(zip, snapshot, archiveSha256, expectedConfirmation);
            return $"Import completed: {snapshot.Users.Count} accounts, {snapshot.Profiles.Count} profiles, {snapshot.Textures.Count} skins/capes. Active launcher/game sessions were intentionally not imported; players must sign in again.";
        }
        finally { DeleteTemp(temp); }
    }

    private async Task<AccountSnapshot> ReadSnapshotAsync()
    {
        var users = await db.Users.AsNoTracking().OrderBy(x => x.Id).ToListAsync();
        var roles = await db.Roles.AsNoTracking().OrderBy(x => x.Name).ToListAsync();
        var profiles = await db.Profiles.AsNoTracking().OrderBy(x => x.Id).ToListAsync();
        var userIds = users.Select(u => u.Id).ToHashSet(StringComparer.Ordinal);
        var roleIds = roles.Select(r => r.Id).ToHashSet(StringComparer.Ordinal);
        var logins = await db.UserLogins.AsNoTracking().Where(x => userIds.Contains(x.UserId)).ToListAsync();
        var userClaims = await db.UserClaims.AsNoTracking().Where(x => userIds.Contains(x.UserId)).ToListAsync();
        var userTokens = await db.UserTokens.AsNoTracking().Where(x => userIds.Contains(x.UserId)).ToListAsync();
        var userRoles = await db.UserRoles.AsNoTracking().Where(x => userIds.Contains(x.UserId)).ToListAsync();
        var roleClaims = await db.RoleClaims.AsNoTracking().Where(x => roleIds.Contains(x.RoleId)).ToListAsync();
        var hashes = profiles.SelectMany(p => new[] { p.SkinHash, p.CapeHash }).Where(h => h is not null).Cast<string>().Distinct().ToHashSet(StringComparer.Ordinal);
        var textures = await db.Textures.AsNoTracking().Where(t => hashes.Contains(t.Hash)).OrderBy(t => t.Hash).ToListAsync();
        if (textures.Count != hashes.Count) throw new InvalidDataException("A profile references a texture missing from the database.");
        var schema = (await db.Database.GetAppliedMigrationsAsync()).Last();
        return new AccountSnapshot(schema,
            users.Select(UserRow.From).ToList(), roles.Select(RoleRow.From).ToList(),
            profiles.Select(ProfileRow.From).ToList(), textures.Select(TextureRow.From).ToList(),
            logins.Select(LoginRow.From).ToList(), userClaims.Select(ClaimRow.From).ToList(),
            userTokens.Select(TokenRow.From).ToList(),
            userRoles.Select(x => new UserRoleRow(x.UserId, roles.Single(r => r.Id == x.RoleId).Name!)).ToList(),
            roleClaims.Select(x => new RoleClaimRow(roles.Single(r => r.Id == x.RoleId).Name!, x.ClaimType, x.ClaimValue)).ToList());
    }

    private async Task<TargetInspection> InspectImportTargetAsync()
    {
        var accounts = await db.Users.CountAsync();
        var profiles = await db.Profiles.CountAsync();
        var activeSessions = await db.Tokens.CountAsync();
        var textures = await db.Textures.CountAsync();
        var roleNames = await db.Roles.AsNoTracking().OrderBy(r => r.NormalizedName)
            .Select(r => r.NormalizedName ?? "").ToListAsync();
        var conflicts = new List<string>();
        if (accounts != 0) conflicts.Add($"target already contains {accounts} accounts; merge is not supported");
        if (profiles != 0) conflicts.Add($"target already contains {profiles} profiles; merge is not supported");
        if (activeSessions != 0) conflicts.Add($"target already contains {activeSessions} game sessions");
        if (textures != 0) conflicts.Add($"target already contains {textures} texture records; merge is not supported");
        return new TargetInspection(accounts, profiles, activeSessions, textures, roleNames.Count, roleNames, conflicts);
    }

    private async Task<string> ArchiveSha256Async(string archivePath)
    {
        await using var archive = File.OpenRead(archivePath);
        return Convert.ToHexStringLower(await SHA256.HashDataAsync(archive));
    }

    private string ConfirmationToken(string archiveSha256, string schema, TargetInspection target)
    {
        var connectionSha256 = Convert.ToHexStringLower(SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes(db.Database.GetDbConnection().ConnectionString)));
        var payload = JsonSerializer.SerializeToUtf8Bytes(new
        {
            purpose = "Lumora account import v1",
            archiveSha256,
            schema,
            connectionSha256,
            target.Accounts,
            target.Profiles,
            target.ActiveSessions,
            target.Textures,
            target.RoleNames
        }, JsonOptions);
        return Convert.ToHexStringLower(SHA256.HashData(payload));
    }

    private static bool ConfirmationMatches(string? actual, string expected)
    {
        if (actual is not { Length: 64 } || actual.Any(c => !Uri.IsHexDigit(c))) return false;
        return CryptographicOperations.FixedTimeEquals(Convert.FromHexString(actual), Convert.FromHexString(expected));
    }

    private async Task ImportSnapshotAsync(ZipArchive zip, AccountSnapshot snapshot, string archiveSha256, string expectedConfirmation)
    {
        // Serialize the empty-target check and all inserts. If the site starts writing accounts
        // concurrently, PostgreSQL aborts one transaction instead of allowing a partial merge.
        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable);
        var currentSchema = (await db.Database.GetAppliedMigrationsAsync()).Last();
        if (snapshot.SchemaMigration != currentSchema) throw new InvalidDataException($"Archive schema {snapshot.SchemaMigration} does not match target schema {currentSchema}.");
        var targetState = await InspectImportTargetAsync();
        if (!ConfirmationMatches(expectedConfirmation, ConfirmationToken(archiveSha256, currentSchema, targetState)))
            throw new InvalidOperationException("Target database changed after dry-run. Run --dry-run again before importing.");
        if (targetState.Conflicts.Count != 0)
            throw new InvalidOperationException("Import target conflicts: " + string.Join("; ", targetState.Conflicts));
        var existingRoles = await db.Roles.ToListAsync();
        var roleMap = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var role in snapshot.Roles)
        {
            if (role.Name is null) throw new InvalidDataException("A role has no name.");
            var existing = existingRoles.FirstOrDefault(r => r.NormalizedName == role.NormalizedName);
            if (existing is not null) roleMap.Add(role.Name, existing.Id);
            else
            {
                var id = existingRoles.Any(r => r.Id == role.Id) ? Guid.NewGuid().ToString("N") : role.Id;
                var added = role.ToEntity(id);
                db.Roles.Add(added);
                existingRoles.Add(added);
                roleMap.Add(role.Name, added.Id);
            }
        }

        var written = new List<string>();
        var staged = new List<string>();
        var commitAttempted = false;
        try
        {
            db.Users.AddRange(snapshot.Users.Select(x => x.ToEntity()));
            db.Profiles.AddRange(snapshot.Profiles.Select(ProfileRow.ToEntity));
            foreach (var texture in snapshot.Textures)
            {
                db.Textures.Add(texture.ToEntity());
                var name = $"textures/{texture.Hash}.png";
                var entry = zip.GetEntry(name) ?? throw new InvalidDataException($"Archive is missing {name}.");
                var bytes = await ReadEntryBytesAsync(entry, TextureImages.MaxUploadBytes);
                var image = TextureImages.Process(bytes, texture.Type);
                var target = TexturePath(texture.Hash);
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                if (File.Exists(target))
                {
                    var existing = TextureImages.Process(await ReadTextureFileAsync(target, texture.Hash), texture.Type);
                    if (existing.Hash != texture.Hash) throw new InvalidDataException($"Existing texture file does not match {texture.Hash}.");
                }
                else
                {
                    var stage = Path.Combine(dataPath, "tmp", "texture-import-" + Guid.NewGuid().ToString("N") + ".tmp");
                    staged.Add(stage);
                    await using (var stagedTexture = CreatePrivateFile(stage, FileAccess.Write))
                        await stagedTexture.WriteAsync(image.Png);
                    File.Move(stage, target);
                    staged.Remove(stage);
                    written.Add(target);
                }
            }
            db.UserLogins.AddRange(snapshot.Logins.Select(x => x.ToEntity()));
            db.UserClaims.AddRange(snapshot.UserClaims.Select(x => x.ToEntity()));
            db.UserTokens.AddRange(snapshot.UserTokens.Select(x => x.ToEntity()));
            db.UserRoles.AddRange(snapshot.UserRoles.Select(x => new IdentityUserRole<string> { UserId = x.UserId, RoleId = roleMap[x.RoleName] }));
            db.RoleClaims.AddRange(snapshot.RoleClaims.Select(x => new IdentityRoleClaim<string> { RoleId = roleMap[x.RoleName], ClaimType = x.ClaimType, ClaimValue = x.ClaimValue }));
            await db.SaveChangesAsync();
            commitAttempted = true;
            await transaction.CommitAsync();
        }
        catch
        {
            try { await transaction.RollbackAsync(); } catch { }
            foreach (var file in staged) DeleteTemp(file);
            // A failed commit response is ambiguous; keeping content-addressed files is safer than
            // deleting a texture that may already be referenced by a committed database row.
            if (!commitAttempted)
                foreach (var file in written) try { File.Delete(file); } catch { }
            throw;
        }
    }

    private async Task ValidateTextureEntriesAsync(ZipArchive zip, AccountSnapshot snapshot, ArchiveManifest manifest)
    {
        if (snapshot.SchemaMigration != manifest.SchemaMigration) throw new InvalidDataException("Archive schema metadata does not match.");
        if (snapshot.Users.Count != manifest.AccountCount || snapshot.Profiles.Count != manifest.ProfileCount || snapshot.Textures.Count != manifest.TextureCount)
            throw new InvalidDataException("Archive counts do not match the manifest.");
        foreach (var texture in snapshot.Textures)
        {
            var name = $"textures/{texture.Hash}.png";
            var entry = zip.GetEntry(name) ?? throw new InvalidDataException($"Archive is missing {name}.");
            var bytes = await ReadEntryBytesAsync(entry, TextureImages.MaxUploadBytes);
            if (!manifest.TextureFiles.TryGetValue(name, out var expected) || !CryptographicOperations.FixedTimeEquals(
                    Convert.FromHexString(expected), SHA256.HashData(bytes)))
                throw new InvalidDataException($"Texture checksum failed for {name}.");
            var image = TextureImages.Process(bytes, texture.Type);
            if (image.Hash != texture.Hash || image.Width != texture.Width || image.Height != texture.Height)
                throw new InvalidDataException($"Texture identity validation failed for {name}.");
        }
    }

    private static void ValidateSnapshot(AccountSnapshot s, ArchiveManifest manifest)
    {
        var userIds = s.Users.Select(x => x.Id).ToHashSet(StringComparer.Ordinal);
        var roleNames = s.Roles.Select(x => x.Name).Where(x => x is not null).Cast<string>().ToHashSet(StringComparer.Ordinal);
        if (userIds.Count != s.Users.Count || s.Profiles.Select(p => p.UserId).Distinct(StringComparer.Ordinal).Count() != s.Profiles.Count
            || s.Profiles.Select(p => p.Id).Distinct().Count() != s.Profiles.Count
            || s.Profiles.Any(p => p.Id == Guid.Empty || !Enum.IsDefined(p.SkinModel) || p.Name.Length is < 3 or > 16
                || p.Name.Any(c => !(char.IsAsciiLetterOrDigit(c) || c == '_')))
            || s.Profiles.Select(p => p.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count() != s.Profiles.Count
            || s.Users.Select(u => u.NormalizedUserName).Where(x => x is not null).Distinct(StringComparer.Ordinal).Count()
                != s.Users.Count(u => u.NormalizedUserName is not null)
            || s.Users.Select(u => u.NormalizedEmail).Where(x => x is not null).Distinct(StringComparer.Ordinal).Count()
                != s.Users.Count(u => u.NormalizedEmail is not null)
            || s.Roles.Select(r => r.NormalizedName).Where(x => x is not null).Distinct(StringComparer.Ordinal).Count()
                != s.Roles.Count(r => r.NormalizedName is not null))
            throw new InvalidDataException("Duplicate account or profile rows in archive.");
        if (s.Profiles.Any(p => !userIds.Contains(p.UserId)) || s.Logins.Any(x => !userIds.Contains(x.UserId))
            || s.UserClaims.Any(x => !userIds.Contains(x.UserId)) || s.UserTokens.Any(x => !userIds.Contains(x.UserId))
            || s.UserRoles.Any(x => !userIds.Contains(x.UserId) || !roleNames.Contains(x.RoleName))
            || s.RoleClaims.Any(x => !roleNames.Contains(x.RoleName)))
            throw new InvalidDataException("Archive contains a broken account relationship.");
        var hashes = s.Textures.Select(x => x.Hash).ToHashSet(StringComparer.Ordinal);
        if (s.Textures.Any(t => t.Hash.Length != 64 || t.Hash.Any(c => !Uri.IsHexDigit(c)) || !Enum.IsDefined(t.Type)))
            throw new InvalidDataException("Archive contains an invalid texture hash.");
        if (s.Profiles.SelectMany(p => new[] { p.SkinHash, p.CapeHash }).Where(x => x is not null).Any(x => !hashes.Contains(x!)))
            throw new InvalidDataException("Archive is missing a referenced skin or cape.");
        if (manifest.TextureFiles.Count != s.Textures.Count) throw new InvalidDataException("Archive texture manifest has unexpected entries.");
    }

    private static void EnsureUniqueEntryNames(ZipArchive zip)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in zip.Entries)
            if (!names.Add(entry.FullName))
                throw new InvalidDataException($"Archive contains a duplicate entry: {entry.FullName}.");
    }

    private static void ValidateEntryAllowlist(ZipArchive zip, AccountSnapshot snapshot)
    {
        var expected = new HashSet<string>(StringComparer.Ordinal) { "manifest.json", "accounts.json" };
        foreach (var texture in snapshot.Textures)
            expected.Add($"textures/{texture.Hash}.png");
        foreach (var entry in zip.Entries)
            if (!expected.Remove(entry.FullName))
                throw new InvalidDataException($"Archive contains an unexpected entry: {entry.FullName}.");
        if (expected.Count != 0)
            throw new InvalidDataException("Archive is missing one or more expected entries.");
    }

    private string TempFile()
    {
        var tempDirectory = Path.Combine(dataPath, "tmp");
        EnsureNoReparsePoints(tempDirectory);
        if (OperatingSystem.IsWindows())
            Directory.CreateDirectory(tempDirectory);
        else
            Directory.CreateDirectory(tempDirectory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        EnsureNoReparsePoints(tempDirectory);
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(tempDirectory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return Path.Combine(tempDirectory, "lumora-export-" + Guid.NewGuid().ToString("N") + ".tmp");
    }
    private static void DeleteTemp(string path)
    {
        if (!File.Exists(path)) return;
        try { File.Delete(path); }
        catch (Exception e) { throw new IOException($"Could not remove sensitive temporary file {path}.", e); }
    }
    private static FileStream CreatePrivateFile(string path, FileAccess access)
    {
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = access, Share = FileShare.None };
        if (!OperatingSystem.IsWindows())
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        return new FileStream(path, options);
    }

    private static async Task WriteJsonAsync<T>(ZipArchive zip, string name, T value)
    {
        var entry = zip.CreateEntry(name, CompressionLevel.Optimal);
        await using var stream = entry.Open();
        await JsonSerializer.SerializeAsync(stream, value, JsonOptions);
    }

    private static async Task<T> ReadJsonAsync<T>(ZipArchive zip, string name)
    {
        var entry = zip.GetEntry(name) ?? throw new InvalidDataException($"Archive is missing {name}.");
        if (entry.Length > MaxJsonEntryBytes) throw new InvalidDataException($"Archive entry {name} exceeds the 512 MiB limit.");
        await using var stream = new LimitedEntryReadStream(entry.Open(), MaxJsonEntryBytes, entry.Length);
        var value = await JsonSerializer.DeserializeAsync<T>(stream, JsonOptions)
            ?? throw new InvalidDataException($"Archive entry {name} is empty.");
        await stream.DrainAsync();
        return value;
    }

    private static async Task<byte[]> ReadEntryBytesAsync(ZipArchiveEntry entry, int maxBytes)
    {
        if (maxBytes < 0) throw new ArgumentOutOfRangeException(nameof(maxBytes));
        if (entry.Length > maxBytes) throw new InvalidDataException($"Archive entry {entry.FullName} exceeds the texture limit.");
        await using var stream = entry.Open();
        using var output = new MemoryStream((int)Math.Min(entry.Length, maxBytes));
        var buffer = new byte[32 * 1024];
        int read;
        while ((read = await stream.ReadAsync(buffer)) > 0)
        {
            if (read > maxBytes - output.Length)
                throw new InvalidDataException($"Archive entry {entry.FullName} expands beyond the texture limit.");
            await output.WriteAsync(buffer.AsMemory(0, read));
        }
        return output.ToArray();
    }

    private static async Task<byte[]> ReadTextureFileAsync(string path, string hash)
    {
        EnsureNoReparsePoints(path);
        await using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 32 * 1024,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        using var output = new MemoryStream((int)Math.Min(input.Length, TextureImages.MaxUploadBytes));
        var buffer = new byte[32 * 1024];
        int read;
        while ((read = await input.ReadAsync(buffer)) > 0)
        {
            if (read > TextureImages.MaxUploadBytes - output.Length)
                throw new InvalidDataException($"Texture file exceeds the allowed size for hash {hash}.");
            await output.WriteAsync(buffer.AsMemory(0, read));
        }
        return output.ToArray();
    }

    private sealed class LimitedEntryReadStream(Stream inner, long maximumBytes, long declaredLength) : Stream
    {
        private long _read;
        private bool _endChecked;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => declaredLength;
        public override long Position { get => _read; set => throw new NotSupportedException(); }

        public override int Read(byte[] buffer, int offset, int count)
        {
            if (count == 0) return 0;
            var allowed = (int)Math.Min(count, maximumBytes - _read + 1);
            return RecordRead(inner.Read(buffer, offset, allowed));
        }

        public override int Read(Span<byte> buffer)
        {
            if (buffer.Length == 0) return 0;
            var allowed = (int)Math.Min(buffer.Length, maximumBytes - _read + 1);
            return RecordRead(inner.Read(buffer[..allowed]));
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (buffer.Length == 0) return 0;
            var allowed = (int)Math.Min(buffer.Length, maximumBytes - _read + 1);
            return RecordRead(await inner.ReadAsync(buffer[..allowed], cancellationToken));
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadCompatAsync(buffer, offset, count, cancellationToken);

        private async Task<int> ReadCompatAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            await ReadAsync(buffer.AsMemory(offset, count), cancellationToken);

        private int RecordRead(int count)
        {
            if (count == 0)
            {
                if (!_endChecked && _read != declaredLength)
                    throw new InvalidDataException("ZIP entry length does not match the bytes actually decompressed.");
                _endChecked = true;
                return 0;
            }
            if (count > maximumBytes - _read)
                throw new InvalidDataException("ZIP entry expands beyond the JSON size limit.");
            _read += count;
            return count;
        }

        internal async Task DrainAsync()
        {
            var buffer = new byte[8192];
            while (await ReadAsync(buffer.AsMemory()) != 0) { }
        }

        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        protected override void Dispose(bool disposing)
        {
            if (disposing) inner.Dispose();
            base.Dispose(disposing);
        }
        public override async ValueTask DisposeAsync()
        {
            await inner.DisposeAsync();
            GC.SuppressFinalize(this);
        }
    }

    private static async Task EncryptFileAsync(string source, string target, string password)
    {
        var sourceLength = new FileInfo(source).Length;
        if (sourceLength + 16 + 72 > MaxArchiveBytes)
            throw new InvalidDataException("Encrypted archive would exceed the 2 GiB format limit.");
        var salt = RandomNumberGenerator.GetBytes(16);
        var iv = RandomNumberGenerator.GetBytes(16);
        var keys = Rfc2898DeriveBytes.Pbkdf2(password, salt, 600_000, HashAlgorithmName.SHA256, 64);
        var header = new byte[40];
        "LUMEXP01"u8.CopyTo(header);
        salt.CopyTo(header, 8); iv.CopyTo(header, 24);
        try
        {
            await using var input = File.OpenRead(source);
            await using var output = CreatePrivateFile(target, FileAccess.Write);
            using var hmac = new HMACSHA256(keys[32..]);
            hmac.TransformBlock(header, 0, header.Length, header, 0);
            await output.WriteAsync(header);
            using var crypto = Aes.Create();
            crypto.KeySize = 256; crypto.Mode = CipherMode.CBC; crypto.Padding = PaddingMode.PKCS7;
            crypto.Key = keys[..32]; crypto.IV = iv;
            using (var cryptoStream = new CryptoStream(new HashingWriteStream(output, hmac), crypto.CreateEncryptor(), CryptoStreamMode.Write, leaveOpen: true))
                await input.CopyToAsync(cryptoStream);
            hmac.TransformFinalBlock([], 0, 0);
            var mac = hmac.Hash ?? throw new CryptographicException("Could not calculate archive authentication code.");
            await output.WriteAsync(mac);
        }
        catch { DeleteTemp(target); throw; }
        finally { CryptographicOperations.ZeroMemory(keys); }
    }

    private static async Task DecryptFileAsync(string source, string target, string password)
    {
        await using var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (input.Length > MaxArchiveBytes) throw new InvalidDataException("Encrypted archive exceeds the 2 GiB limit.");
        if (input.Length < 40 + 16 + 32) throw new InvalidDataException("Encrypted archive is truncated.");
        var header = new byte[40]; await input.ReadExactlyAsync(header);
        if (!header.AsSpan(0, 8).SequenceEqual("LUMEXP01"u8)) throw new InvalidDataException("Unknown encrypted archive format.");
        var salt = header.AsSpan(8, 16).ToArray(); var iv = header.AsSpan(24, 16).ToArray();
        var keys = Rfc2898DeriveBytes.Pbkdf2(password, salt, 600_000, HashAlgorithmName.SHA256, 64);
        try
        {
            var payloadLength = input.Length - 40 - 32;
            using var hmac = new HMACSHA256(keys[32..]); hmac.TransformBlock(header, 0, header.Length, header, 0);
            var buffer = new byte[64 * 1024]; var remaining = payloadLength;
            while (remaining > 0)
            {
                var read = await input.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, remaining)));
                if (read == 0) throw new InvalidDataException("Encrypted archive is truncated.");
                hmac.TransformBlock(buffer, 0, read, buffer, 0); remaining -= read;
            }
            hmac.TransformFinalBlock([], 0, 0);
            var actualMac = hmac.Hash!;
            var storedMac = new byte[32]; await input.ReadExactlyAsync(storedMac);
            if (!CryptographicOperations.FixedTimeEquals(actualMac, storedMac))
                throw new CryptographicException("Archive authentication failed. The password may be incorrect or the file altered.");

            input.Position = 40;
            await using var bounded = new BoundedReadStream(input, payloadLength);
            using var aes = Aes.Create(); aes.KeySize = 256; aes.Mode = CipherMode.CBC; aes.Padding = PaddingMode.PKCS7; aes.Key = keys[..32]; aes.IV = iv;
            await using var output = CreatePrivateFile(target, FileAccess.Write);
            using (var decrypt = new CryptoStream(bounded, aes.CreateDecryptor(), CryptoStreamMode.Read, leaveOpen: true))
                await decrypt.CopyToAsync(output);
        }
        catch { DeleteTemp(target); throw; }
        finally { CryptographicOperations.ZeroMemory(keys); }
    }

    private sealed class HashingWriteStream(Stream inner, HMAC hmac) : Stream
    {
        public override bool CanRead => false; public override bool CanSeek => false; public override bool CanWrite => true;
        public override long Length => inner.Length; public override long Position { get => inner.Position; set => throw new NotSupportedException(); }
        public override void Flush() => inner.Flush(); public override Task FlushAsync(CancellationToken ct) => inner.FlushAsync(ct);
        public override void Write(byte[] buffer, int offset, int count) { hmac.TransformBlock(buffer, offset, count, buffer, offset); inner.Write(buffer, offset, count); }
        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken ct = default)
        {
            var bytes = buffer.ToArray(); hmac.TransformBlock(bytes, 0, bytes.Length, bytes, 0); await inner.WriteAsync(buffer, ct);
        }
        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken ct) { Write(buffer, offset, count); return Task.CompletedTask; }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        protected override void Dispose(bool disposing) { if (disposing) inner.Flush(); base.Dispose(disposing); }
    }

    private sealed class BoundedReadStream(Stream inner, long remaining) : Stream
    {
        private long _remaining = remaining;
        public override bool CanRead => true; public override bool CanSeek => false; public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException(); public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override int Read(byte[] buffer, int offset, int count) { var n = inner.Read(buffer, offset, (int)Math.Min(count, _remaining)); _remaining -= n; return n; }
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default) { var n = await inner.ReadAsync(buffer[..(int)Math.Min(buffer.Length, _remaining)], ct); _remaining -= n; return n; }
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct) => ReadCompatAsync(buffer, offset, count, ct);
        private async Task<int> ReadCompatAsync(byte[] b, int o, int c, CancellationToken ct) => await ReadAsync(b.AsMemory(o, c), ct);
        public override void Flush() { } public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException(); public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed record ArchiveManifest(int FormatVersion, string SchemaMigration, DateTimeOffset CreatedAt, int AccountCount,
        int ProfileCount, int TextureCount, string IncludedData, Dictionary<string, string> TextureFiles);
    private sealed record TargetInspection(int Accounts, int Profiles, int ActiveSessions, int Textures, int Roles,
        List<string> RoleNames, List<string> Conflicts);

    private sealed record AccountSnapshot(string SchemaMigration, List<UserRow> Users, List<RoleRow> Roles, List<ProfileRow> Profiles,
        List<TextureRow> Textures, List<LoginRow> Logins, List<ClaimRow> UserClaims, List<TokenRow> UserTokens,
        List<UserRoleRow> UserRoles, List<RoleClaimRow> RoleClaims);

    private sealed record UserRow(string Id, string? UserName, string? NormalizedUserName, string? Email, string? NormalizedEmail,
        bool EmailConfirmed, string? PasswordHash, string? SecurityStamp, string? ConcurrencyStamp, string? PhoneNumber,
        bool PhoneNumberConfirmed, bool TwoFactorEnabled, DateTimeOffset? LockoutEnd, bool LockoutEnabled, int AccessFailedCount,
        DateTimeOffset RegisteredAt, string? BanReason)
    {
        public static UserRow From(ApplicationUser x) => new(x.Id, x.UserName, x.NormalizedUserName, x.Email, x.NormalizedEmail,
            x.EmailConfirmed, x.PasswordHash, x.SecurityStamp, x.ConcurrencyStamp, x.PhoneNumber, x.PhoneNumberConfirmed,
            x.TwoFactorEnabled, x.LockoutEnd, x.LockoutEnabled, x.AccessFailedCount, x.RegisteredAt, x.BanReason);
        public ApplicationUser ToEntity() => new() { Id = Id, UserName = UserName, NormalizedUserName = NormalizedUserName, Email = Email,
            NormalizedEmail = NormalizedEmail, EmailConfirmed = EmailConfirmed, PasswordHash = PasswordHash, SecurityStamp = SecurityStamp,
            ConcurrencyStamp = ConcurrencyStamp, PhoneNumber = PhoneNumber, PhoneNumberConfirmed = PhoneNumberConfirmed,
            TwoFactorEnabled = TwoFactorEnabled, LockoutEnd = LockoutEnd, LockoutEnabled = LockoutEnabled,
            AccessFailedCount = AccessFailedCount, RegisteredAt = RegisteredAt, BanReason = BanReason };
    }
    private sealed record RoleRow(string Id, string? Name, string? NormalizedName, string? ConcurrencyStamp)
    {
        public static RoleRow From(IdentityRole x) => new(x.Id, x.Name, x.NormalizedName, x.ConcurrencyStamp);
        public IdentityRole ToEntity(string id) => new() { Id = id, Name = Name, NormalizedName = NormalizedName, ConcurrencyStamp = ConcurrencyStamp };
    }
    private sealed record ProfileRow(Guid Id, string UserId, string Name, SkinModel SkinModel, string? SkinHash, string? CapeHash, DateTimeOffset CreatedAt)
    {
        public static ProfileRow From(PlayerProfile x) => new(x.Id, x.UserId, x.Name, x.SkinModel, x.SkinHash, x.CapeHash, x.CreatedAt);
        public static PlayerProfile ToEntity(ProfileRow x) => new() { Id = x.Id, UserId = x.UserId, Name = x.Name, SkinModel = x.SkinModel,
            SkinHash = x.SkinHash, CapeHash = x.CapeHash, CreatedAt = x.CreatedAt };
    }
    private sealed record TextureRow(string Hash, TextureType Type, int Width, int Height, DateTimeOffset UploadedAt)
    {
        public static TextureRow From(Texture x) => new(x.Hash, x.Type, x.Width, x.Height, x.UploadedAt);
        public Texture ToEntity() => new() { Hash = Hash, Type = Type, Width = Width, Height = Height, UploadedAt = UploadedAt };
    }
    private sealed record LoginRow(string LoginProvider, string ProviderKey, string? ProviderDisplayName, string UserId)
    {
        public static LoginRow From(IdentityUserLogin<string> x) => new(x.LoginProvider, x.ProviderKey, x.ProviderDisplayName, x.UserId);
        public IdentityUserLogin<string> ToEntity() => new() { LoginProvider = LoginProvider, ProviderKey = ProviderKey, ProviderDisplayName = ProviderDisplayName, UserId = UserId };
    }
    private sealed record ClaimRow(string UserId, string? ClaimType, string? ClaimValue)
    {
        public static ClaimRow From(IdentityUserClaim<string> x) => new(x.UserId, x.ClaimType, x.ClaimValue);
        public IdentityUserClaim<string> ToEntity() => new() { UserId = UserId, ClaimType = ClaimType, ClaimValue = ClaimValue };
    }
    private sealed record TokenRow(string UserId, string LoginProvider, string Name, string? Value)
    {
        public static TokenRow From(IdentityUserToken<string> x) => new(x.UserId, x.LoginProvider, x.Name, x.Value);
        public IdentityUserToken<string> ToEntity() => new() { UserId = UserId, LoginProvider = LoginProvider, Name = Name, Value = Value };
    }
    private sealed record UserRoleRow(string UserId, string RoleName);
    private sealed record RoleClaimRow(string RoleName, string? ClaimType, string? ClaimValue);
}
