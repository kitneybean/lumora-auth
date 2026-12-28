using System.Security.Cryptography;
using System.Text.Json;
using Lumora.Auth.Tests.Infrastructure;
using Lumora.Auth.Web.Builds;
using Lumora.Contracts;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

if (args.Length != 2)
    throw new ArgumentException("Usage: Lumora.Auth.PackImportAcceptance <mrpack> <lumora-manifest.json>");

var archivePath = Path.GetFullPath(args[0]);
var manifestPath = Path.GetFullPath(args[1]);
await using var archiveHashStream = File.OpenRead(archivePath);
var archiveSha256 = Convert.ToHexStringLower(await SHA256.HashDataAsync(archiveHashStream));
using (var manifest = JsonDocument.Parse(await File.ReadAllTextAsync(manifestPath)))
{
    var expected = manifest.RootElement.GetProperty("sha256").GetString();
    if (!string.Equals(archiveSha256, expected, StringComparison.OrdinalIgnoreCase))
        throw new InvalidDataException("Local archive SHA-256 does not match the Lumora manifest.");
}

var app = new LumoraAppFactory();
await app.InitializeAsync();
try
{
    using var client = app.CreateClient();
    await using var scope = app.Services.CreateAsyncScope();
    var builds = scope.ServiceProvider.GetRequiredService<BuildService>();
    var store = scope.ServiceProvider.GetRequiredService<BuildFileStore>();
    var buildId = await builds.CreateAsync("QA16.26 isolated acceptance", "1.21.1", LoaderType.NeoForge, "21.1.265");
    await using var input = File.OpenRead(archivePath);
    var result = await builds.ImportArchiveAsync(buildId, input, null,
        new Progress<string>(message => Console.WriteLine(message)));
    var build = await builds.GetAsync(buildId) ?? throw new InvalidOperationException("Imported draft was not found.");
    if (build.IsPublished || build.Revision != 0 || build.DraftRevision < 2)
        throw new InvalidOperationException($"Import must remain unpublished (published revision={build.Revision}) and advance the draft revision; actual published={build.IsPublished}, draftRevision={build.DraftRevision}.");
    if (build.MinecraftVersion != "1.21.1" || build.Loader != LoaderType.NeoForge || build.LoaderVersion != "21.1.265")
        throw new InvalidOperationException($"Imported version mismatch: MC={build.MinecraftVersion}, loader={build.Loader}/{build.LoaderVersion}.");
    if (result.Skipped.Count != 0)
        throw new InvalidOperationException("Import skipped files: " + string.Join(", ", result.Skipped.Take(12)));

    foreach (var file in build.Files)
    {
        var path = store.PathOf(file.Sha1);
        if (!File.Exists(path) || new FileInfo(path).Length != file.Size)
            throw new InvalidDataException($"Stored build blob missing or size-mismatched: {file.Path}");
        await using var stored = File.OpenRead(path);
        var actualSha1 = Convert.ToHexStringLower(await SHA1.HashDataAsync(stored));
        if (!string.Equals(actualSha1, file.Sha1, StringComparison.Ordinal))
            throw new InvalidDataException($"Stored build blob hash mismatch: {file.Path}");
    }

    using var lumoraManifest = JsonDocument.Parse(await File.ReadAllTextAsync(manifestPath));
    var serverFiles = lumoraManifest.RootElement.GetProperty("server");
    foreach (var entry in serverFiles.EnumerateObject())
    {
        var size = entry.Value[0].GetInt64();
        var sha1 = entry.Value[1].GetString();
        var imported = build.Files.SingleOrDefault(file => string.Equals(file.Path, entry.Name, StringComparison.OrdinalIgnoreCase));
        if (imported is null || imported.Size != size || imported.Sha1 != sha1)
            throw new InvalidDataException($"Imported draft does not match server manifest entry: {entry.Name}");
    }
    Console.WriteLine($"PASS archiveSha256={archiveSha256} version={build.MinecraftVersion}/{build.LoaderVersion} publishedRevision={build.Revision} draftRevision={build.DraftRevision} imported={result.Added} files={build.Files.Count} serverManifestEntries={serverFiles.EnumerateObject().Count()} skipped={result.Skipped.Count} published={build.IsPublished}");
}
finally
{
    await ((IAsyncLifetime)app).DisposeAsync();
}
