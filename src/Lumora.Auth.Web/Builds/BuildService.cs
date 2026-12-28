using Lumora.Shared.Packs;
using System.Data;
using System.IO.Compression;
using System.Text.Json;
using Lumora.Auth.Core.Builds;
using Lumora.Auth.Core.Entities;
using Lumora.Auth.Data;
using Lumora.Contracts;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;

namespace Lumora.Auth.Web.Builds;

/// <summary>Admin operations on builds and their files. Uses short-lived contexts (safe for Blazor Server).</summary>
public sealed class BuildService(
    IDbContextFactory<LumoraDbContext> dbFactory, BuildFileStore store, TimeProvider time,
    IHttpClientFactory httpFactory, Microsoft.Extensions.Caching.Memory.IMemoryCache cache, Agents.AgentService agents,
    ILogger<BuildService> logger)
{
    private const int MaxImportFiles = 20_000;
    private const long MaxImportEntryBytes = 1024L * 1024 * 1024;
    private const long MaxImportTotalBytes = 2L * 1024 * 1024 * 1024;

    private sealed record StagedFile(string Path, string Sha1, long Size, FileSide? Side, FileInstallMode? Mode);

    public sealed record BuildSummary(
        Guid Id, string Name, string MinecraftVersion, LoaderType Loader, string? LoaderVersion,
        int Revision, bool IsPublished, bool HasUnpublishedChanges, int FileCount, long TotalSize, int ServerCount);

    public sealed record AddResult(int Added, int Updated, IReadOnlyList<string> Skipped);

    public sealed record TestRunSummary(Guid Id, Guid TestServerId, int DraftRevision, bool Passed, DateTimeOffset StartedAt, DateTimeOffset CompletedAt, string Details);
    public sealed record PublishedRevisionSummary(int Revision, DateTimeOffset PublishedAt, string? PublishedBy, bool IsRollback, int? RolledBackFromRevision);

    public async Task<List<PublishedRevisionSummary>> RevisionsAsync(Guid buildId, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        return await db.BuildRevisions.AsNoTracking().Where(r => r.GameBuildId == buildId)
            .OrderByDescending(r => r.Revision).Take(30)
            .Select(r => new PublishedRevisionSummary(r.Revision, r.PublishedAt, r.PublishedBy, r.IsRollback, r.RolledBackFromRevision))
            .ToListAsync(ct);
    }

    public async Task<bool> RecordTestRunAsync(Guid buildId, Guid testServerId, int draftRevision, bool passed, DateTimeOffset startedAt, string details, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var build = await db.Builds.FirstOrDefaultAsync(b => b.Id == buildId, ct)
            ?? throw new InvalidOperationException("Сборка не найдена.");
        var isTestServer = await db.Servers.AnyAsync(s => s.Id == testServerId && s.IsTestInstance && s.GameBuildId == buildId, ct);
        if (!isTestServer)
            throw new InvalidOperationException("Результат можно записать только для тестового сервера этой сборки.");
        var stillCurrent = build.DraftRevision == draftRevision;
        var note = stillCurrent ? details : $"Черновик изменился во время проверки; результат не относится к текущей ревизии. {details}";
        db.BuildTestRuns.Add(new BuildTestRun
        {
            GameBuildId = buildId,
            TestServerId = testServerId,
            DraftRevision = draftRevision,
            Passed = passed && stillCurrent,
            StartedAt = startedAt,
            CompletedAt = time.GetUtcNow(),
            Details = note.Length > 2000 ? note[..2000] : note,
        });
        await db.SaveChangesAsync(ct);
        return passed && stillCurrent;
    }

    public async Task<List<TestRunSummary>> TestRunsAsync(Guid buildId, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        return await db.BuildTestRuns.AsNoTracking().Where(r => r.GameBuildId == buildId)
            .OrderByDescending(r => r.CompletedAt).Take(10)
            .Select(r => new TestRunSummary(r.Id, r.TestServerId, r.DraftRevision, r.Passed, r.StartedAt, r.CompletedAt, r.Details))
            .ToListAsync(ct);
    }

    public async Task<List<BuildSummary>> ListAsync(CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var builds = await db.Builds.AsNoTracking()
            .OrderBy(b => b.Name)
            .Select(b => new
            {
                b.Id, b.Name, b.MinecraftVersion, b.Loader, b.LoaderVersion, b.Revision, b.IsPublished, b.PublishedAt, b.UpdatedAt,
                Files = b.Files.Count, Size = b.Files.Sum(f => (long?)f.Size) ?? 0, Servers = b.Servers.Count,
            })
            .ToListAsync(ct);
        return builds.Select(b => new BuildSummary(b.Id, b.Name, b.MinecraftVersion, b.Loader, b.LoaderVersion, b.Revision,
            b.IsPublished, b.PublishedAt is null || b.UpdatedAt > b.PublishedAt, b.Files, b.Size, b.Servers)).ToList();
    }

    public async Task<GameBuild?> GetAsync(Guid id, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        return await db.Builds.AsNoTracking()
            .Include(b => b.Files.OrderBy(f => f.Path))
            .Include(b => b.Servers.OrderBy(s => s.SortOrder))
            .AsSplitQuery()
            .FirstOrDefaultAsync(b => b.Id == id, ct);
    }

    public async Task<Guid> CreateAsync(string name, string minecraftVersion, LoaderType loader, string? loaderVersion, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var build = new GameBuild
        {
            Name = name.Trim(),
            MinecraftVersion = minecraftVersion.Trim(),
            Loader = loader,
            LoaderVersion = loader == LoaderType.Vanilla ? null : loaderVersion?.Trim(),
            SyncRules = GameBuild.DefaultSyncRules(),
            CreatedAt = time.GetUtcNow(),
            UpdatedAt = time.GetUtcNow(),
        };
        db.Builds.Add(build);
        await db.SaveChangesAsync(ct);
        return build.Id;
    }

    /// <summary>Copies settings (not files) from the edited object.</summary>
    public async Task UpdateSettingsAsync(GameBuild edited, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var build = await db.Builds.FirstAsync(b => b.Id == edited.Id, ct);
        build.Name = edited.Name.Trim();
        build.Description = string.IsNullOrWhiteSpace(edited.Description) ? null : edited.Description.Trim();
        build.MinecraftVersion = edited.MinecraftVersion.Trim();
        build.Loader = edited.Loader;
        build.LoaderVersion = edited.Loader == LoaderType.Vanilla || string.IsNullOrWhiteSpace(edited.LoaderVersion) ? null : edited.LoaderVersion.Trim();
        build.JavaMajorVersion = edited.JavaMajorVersion;
        build.RecommendedMemoryMb = edited.RecommendedMemoryMb;
        build.RequirePassedTestBeforePublish = edited.RequirePassedTestBeforePublish;
        build.JvmArguments = edited.JvmArguments.Select(a => a.Trim()).Where(a => a.Length > 0).ToList();
        build.SyncRules = edited.SyncRules
            .Select(r => new SyncRule { Path = BuildPath.Normalize(r.Path) ?? "", Policy = r.Policy })
            .Where(r => r.Path.Length > 0)
            .DistinctBy(r => r.Path, StringComparer.OrdinalIgnoreCase)
            .ToList();
        build.UpdatedAt = time.GetUtcNow();
        build.DraftRevision++;
        await db.SaveChangesAsync(ct);
        _ = agents.PushBuildAsync(build.Id);
    }

    /// <summary>Stores a single file under <paramref name="path"/> (replacing an existing one).</summary>
    public async Task<AddResult> AddFileAsync(
        Guid buildId, string path, Stream content, CancellationToken ct = default, IProgress<long>? progress = null,
        Guid? operationId = null, long? expectedBytes = null)
    {
        operationId ??= Guid.NewGuid();
        using var operationScope = logger.BeginScope(new Dictionary<string, object> { ["OperationId"] = operationId.Value });
        logger.LogInformation("Uploading one build file for {BuildId}", buildId);
        var normalized = BuildPath.Normalize(path);
        if (normalized is null)
            return new AddResult(0, 0, [path]);
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var otherPaths = await db.BuildFiles.AsNoTracking().Where(file => file.GameBuildId == buildId)
            .Select(file => file.Path).ToListAsync(ct);
        BuildPath.ValidateUniqueFileTree(otherPaths.Where(existing => !string.Equals(existing, normalized, StringComparison.Ordinal))
            .Append(normalized));
        var (sha1, size) = await store.SaveAsync(content, ct, maxBytes: MaxImportEntryBytes,
            progress: progress, expectedBytes: expectedBytes);
        var added = await UpsertAsync(db, buildId, normalized, sha1, size, ct);
        await TouchAsync(db, buildId, ct);
        return added ? new AddResult(1, 0, []) : new AddResult(0, 1, []);
    }

    /// <summary>Unpacks a zip into the build, keeping folder structure (optionally under <paramref name="folder"/>).</summary>
    public async Task<AddResult> AddZipAsync(Guid buildId, Stream zip, string? folder, CancellationToken ct = default)
    {
        var result = await ImportArchiveAsync(buildId, zip, folder, null, ct);
        return new AddResult(result.Added, result.Updated, result.Skipped);
    }

    public sealed record ImportResult(int Added, int Updated, IReadOnlyList<string> Skipped, IReadOnlyList<string> Notes, Guid OperationId);

    /// <summary>
    /// Imports an archive: a Modrinth/Prism <c>.mrpack</c> (versions are taken from it, mods downloaded from Modrinth),
    /// a CurseForge export (versions and overrides), or a plain ZIP of the game folder
    /// (wrapping folders like <c>.minecraft/</c> or <c>overrides/</c> are stripped).
    /// </summary>
    public async Task<ImportResult> ImportArchiveAsync(Guid buildId, Stream zip, string? folder, IProgress<string>? progress,
        CancellationToken ct = default, Guid? operationId = null)
    {
        operationId ??= Guid.NewGuid();
        using var operationScope = logger.BeginScope(new Dictionary<string, object> { ["OperationId"] = operationId.Value });
        logger.LogInformation("Build archive import started for {BuildId}", buildId);
        await using var archive = new ZipArchive(zip, ZipArchiveMode.Read);
        logger.LogInformation("Build archive opened for {BuildId}: {EntryCount} entries", buildId, archive.Entries.Count);
        if (archive.Entries.Count > MaxImportFiles)
            throw new InvalidDataException($"Archive contains more than {MaxImportFiles} entries.");

        var notes = new List<string>();
        var files = new List<(ZipArchiveEntry Entry, string Path, FileSide? Side)>();
        var skipped = new List<string>();
        int added = 0, updated = 0;
        MrpackIndex? mrpackImport = null;
        CurseForgeManifest? curseImport = null;

        var entries = archive.Entries.Where(e => !e.FullName.EndsWith('/')).ToList();
        if (MrpackIndex.Read(archive) is { } mrpack && folder is null)
        {
            mrpackImport = mrpack;
            AddOverrides(entries, "overrides/", null, files);
            AddOverrides(entries, "client-overrides/", FileSide.Client, files);
            AddOverrides(entries, "server-overrides/", FileSide.Server, files);
        }
        else if (CurseForgeManifest.Read(archive) is { } curse && folder is null)
        {
            curseImport = curse;
            AddOverrides(entries, (curse.Overrides ?? "overrides").TrimEnd('/') + "/", null, files);
            if (curse.Files is { Count: > 0 } mods)
                notes.Add($"В экспорте CurseForge моды записаны только номерами ({mods.Count} шт.) — скачать их без ключа CurseForge нельзя. " +
                          "Экспортируйте сборку из CurseForge как «.zip с модами» или из Prism/Modrinth как .mrpack, либо загрузите папку mods отдельно.");
        }
        else
        {
            var prefix = folder is null ? ZipLayout.DetectPrefix(entries.Select(e => e.FullName).ToList()) : "";
            if (prefix.Length > 0)
                notes.Add($"Папка «{prefix.TrimEnd('/')}» в архиве принята за папку игры.");
            foreach (var entry in entries)
            {
                if (!entry.FullName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                    continue;
                var relative = entry.FullName[prefix.Length..];
                var raw = string.IsNullOrWhiteSpace(folder) ? relative : folder.Trim().TrimEnd('/') + "/" + relative;
                files.Add((entry, raw, null));
            }
        }

        EnsureImportBudget(files, mrpackImport?.Files);
        EnsureUniqueImportPaths(files, mrpackImport?.Files);
        var staged = mrpackImport is null
            ? new List<StagedFile>()
            : await DownloadMrpackFilesAsync(mrpackImport, progress, skipped, ct);
        logger.LogInformation("Staged external pack files for {BuildId}: {FileCount}", buildId, staged.Count);

        var i = 0;
        foreach (var (entry, raw, side) in files)
        {
            var path = BuildPath.Normalize(raw);
            if (path is null)
            {
                skipped.Add(entry.FullName);
                continue;
            }
            if (++i % 25 == 0)
                progress?.Report($"Распаковываю файлы: {i} из {files.Count}…");
            await using var stream = await entry.OpenAsync(ct);
            var (sha1, size) = await store.SaveAsync(stream, ct, MaxImportEntryBytes);
            if (size != entry.Length)
                throw new InvalidDataException($"Archive entry '{entry.FullName}' did not match its declared size.");
            staged.Add(new StagedFile(path, sha1, size, side, null));
        }

        await using var db = await dbFactory.CreateDbContextAsync(ct);
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        if (mrpackImport is not null)
            notes.Add(await ApplyVersionsAsync(db, buildId, mrpackImport.Name, mrpackImport.MinecraftVersion, mrpackImport.Loader, ct));
        else if (curseImport is not null)
            notes.Add(await ApplyVersionsAsync(db, buildId, curseImport.Name, curseImport.Minecraft.Version, curseImport.Loader, ct));

        foreach (var file in staged)
        {
            if (await UpsertAsync(db, buildId, file.Path, file.Sha1, file.Size, ct, file.Side, file.Mode))
                added++;
            else
                updated++;
        }
        await TouchAsync(db, buildId, ct, notifyAgents: false);
        await transaction.CommitAsync(ct);
        _ = agents.PushBuildAsync(buildId);
        logger.LogInformation("Build archive import committed for {BuildId}: added={Added}, updated={Updated}, skipped={Skipped}",
            buildId, added, updated, skipped.Count);
        return new ImportResult(added, updated, skipped, notes, operationId.Value);
    }

    private static void EnsureImportBudget(
        IReadOnlyList<(ZipArchiveEntry Entry, string Path, FileSide? Side)> entries,
        IReadOnlyList<MrpackFile>? downloads)
    {
        var downloadFiles = downloads ?? [];
        if (entries.Count + downloadFiles.Count > MaxImportFiles)
            throw new InvalidDataException($"Import contains more than {MaxImportFiles} files.");

        long total = 0;
        foreach (var size in entries.Select(file => file.Entry.Length).Concat(downloadFiles.Select(file => file.FileSize)))
        {
            if (size < 0 || size > MaxImportEntryBytes)
                throw new InvalidDataException($"An imported file exceeds the {MaxImportEntryBytes}-byte per-file limit.");
            if (size > MaxImportTotalBytes - total)
                throw new InvalidDataException($"Import exceeds the {MaxImportTotalBytes}-byte total uncompressed limit.");
            total += size;
        }
    }

    private static void EnsureUniqueImportPaths(
        IReadOnlyList<(ZipArchiveEntry Entry, string Path, FileSide? Side)> entries,
        IReadOnlyList<MrpackFile>? downloads)
    {
        var paths = entries.Select(entry => BuildPath.Normalize(entry.Path))
            .Concat((downloads ?? []).Select(file => BuildPath.Normalize(file.Path)))
            .Where(path => path is not null)
            .ToArray();
        BuildPath.ValidateUniqueFileTree(paths);
    }

    private static void AddOverrides(List<ZipArchiveEntry> entries, string prefix, FileSide? side, List<(ZipArchiveEntry, string, FileSide?)> target)
    {
        foreach (var e in entries.Where(e => e.FullName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)))
            target.Add((e, e.FullName[prefix.Length..], side));
    }

    private static async Task<string> ApplyVersionsAsync(LumoraDbContext db, Guid buildId, string? packName,
        string? minecraft, (LoaderType Loader, string? Version) loader, CancellationToken ct)
    {
        var build = await db.Builds.FirstAsync(b => b.Id == buildId, ct);
        if (minecraft is not null)
            build.MinecraftVersion = minecraft;
        build.Loader = loader.Loader;
        build.LoaderVersion = loader.Version;
        await db.SaveChangesAsync(ct);
        return $"Сборка «{packName}»: Minecraft {build.MinecraftVersion}, {build.Loader} {build.LoaderVersion} — версии взяты из архива."
               + (loader.Loader is LoaderType.Forge or LoaderType.Fabric ? " Внимание: лаунчер пока умеет ставить только NeoForge и Vanilla." : "");
    }

    private async Task<List<StagedFile>> DownloadMrpackFilesAsync(MrpackIndex index,
        IProgress<string>? progress, List<string> skipped, CancellationToken ct)
    {
        var http = httpFactory.CreateClient(nameof(BuildService));
        using var gate = new SemaphoreSlim(6);
        var done = 0;
        var results = await Task.WhenAll(index.Files.Select(async file =>
        {
            await gate.WaitAsync(ct);
            try
            {
                var path = BuildPath.Normalize(file.Path);
                if (path is null)
                    return (Staged: (StagedFile?)null, Error: file.Path);
                if (file.SafeDownloadUrl is not { } url)
                    return (Staged: (StagedFile?)null, Error: $"{file.Path} (нет разрешённой ссылки на скачивание)");
                await using var stream = await http.GetStreamAsync(url, ct);
                var (sha1, size) = await store.SaveAsync(stream, ct, file.FileSize);
                if (size != file.FileSize)
                    return (Staged: (StagedFile?)null, Error: $"{file.Path} (размер не совпал с манифестом)");
                if (file.Hashes is { } hashes && hashes.TryGetValue("sha1", out var expected)
                    && !expected.Equals(sha1, StringComparison.OrdinalIgnoreCase))
                    return (Staged: (StagedFile?)null, Error: $"{file.Path} (контрольная сумма не совпала)");
                progress?.Report($"Скачиваю моды с Modrinth: {Interlocked.Increment(ref done)} из {index.Files.Count}…");
                var mode = file.OptionalOnClient ? FileInstallMode.OptionalOn : (FileInstallMode?)null;
                return (Staged: new StagedFile(path, sha1, size, file.Side, mode), Error: (string?)null);
            }
            catch (HttpRequestException e)
            {
                return (Staged: (StagedFile?)null, Error: $"{file.Path} ({e.Message})");
            }
            finally
            {
                gate.Release();
            }
        }));

        var staged = new List<StagedFile>();
        foreach (var result in results)
        {
            if (result.Staged is not null)
                staged.Add(result.Staged);
            else if (result.Error is not null)
                skipped.Add(result.Error);
        }
        return staged;
    }

    public sealed record ModReport(IReadOnlyList<ModProblem> Problems, IReadOnlyDictionary<string, ModInfo> ModsBySha1, int JarCount);

    /// <summary>Reads mod metadata of every jar in mods/ and reports duplicates and missing dependencies.</summary>
    public async Task<ModReport> AnalyzeModsAsync(Guid buildId, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var jars = await db.BuildFiles.AsNoTracking()
            .Where(f => f.GameBuildId == buildId && f.Path.StartsWith("mods/") && f.Path.EndsWith(".jar") && f.Side != FileSide.Server)
            .Select(f => new { f.Path, f.Sha1 })
            .ToListAsync(ct);

        var infos = new List<(string, JarInfo)>();
        var bySha1 = new Dictionary<string, ModInfo>();
        foreach (var jar in jars)
        {
            var info = await Task.Run(() => cache.GetOrCreate<JarInfo>("modinfo:" + jar.Sha1, entry =>
            {
                entry.SlidingExpiration = TimeSpan.FromHours(6);
                try
                {
                    using var stream = File.OpenRead(store.PathOf(jar.Sha1));
                    return ModMetadata.Read(stream);
                }
                catch (Exception e) when (e is IOException or InvalidDataException)
                {
                    return JarInfo.Empty;
                }
            })!, ct);
            infos.Add((jar.Path, info));
            if (info.Mods.Count > 0)
                bySha1[jar.Sha1] = info.Mods[0];
        }
        return new ModReport(ModCheck.Analyze(infos), bySha1, jars.Count);
    }

    public async Task UpdateFileAsync(Guid fileId, FileSide side, FileInstallMode mode, string? displayName, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var file = await db.BuildFiles.FirstAsync(f => f.Id == fileId, ct);
        file.Side = side;
        file.Mode = mode;
        file.DisplayName = string.IsNullOrWhiteSpace(displayName) ? null : displayName.Trim();
        await TouchAsync(db, file.GameBuildId, ct);
    }

    public async Task DeleteFilesAsync(Guid buildId, IReadOnlyCollection<Guid> fileIds, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        await db.BuildFiles.Where(f => f.GameBuildId == buildId && fileIds.Contains(f.Id)).ExecuteDeleteAsync(ct);
        await TouchAsync(db, buildId, ct);
    }

    /// <summary>Freezes the current state for launchers and bumps the revision.</summary>
    public async Task<int> PublishAsync(Guid buildId, CancellationToken ct = default)
        => await PublishAsync(buildId, null, ct);

    public async Task<int> PublishAsync(Guid buildId, string? publishedBy, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);
        var build = await db.Builds.Include(b => b.Files).FirstAsync(b => b.Id == buildId, ct);
        if (build.RequirePassedTestBeforePublish)
        {
            var verified = await db.BuildTestRuns.AnyAsync(run => run.GameBuildId == buildId
                && run.DraftRevision == build.DraftRevision && run.Passed
                && db.Servers.Any(server => server.Id == run.TestServerId && server.IsTestInstance && server.IsEnabled
                    && server.AgentId != null && server.GameBuildId == buildId), ct);
            if (!verified)
                throw new InvalidOperationException($"Нельзя опубликовать ревизию: сначала успешно проверьте текущий черновик r{build.DraftRevision} на изолированном тестовом сервере.");
        }
        build.Revision++;
        var manifest = ClientManifestOf(build);
        build.PublishedManifestJson = JsonSerializer.Serialize(manifest, LumoraJson.Options);
        build.PublishedServerManifestJson = JsonSerializer.Serialize(ServerManifestOf(build), LumoraJson.Options);
        build.IsPublished = true;
        build.PublishedAt = time.GetUtcNow();
        build.UpdatedAt = build.PublishedAt.Value;
        db.BuildRevisions.Add(new PublishedBuildRevision
        {
            GameBuildId = build.Id,
            Revision = build.Revision,
            ClientManifestJson = build.PublishedManifestJson,
            ServerManifestJson = build.PublishedServerManifestJson,
            PublishedAt = build.PublishedAt.Value,
            PublishedBy = CleanActor(publishedBy),
        });
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        _ = agents.PushBuildAsync(build.Id);
        return build.Revision;
    }

    /// <summary>Restores a prior published snapshot as a new, higher revision, so existing clients resync.</summary>
    public async Task<int> RollbackAsync(Guid buildId, int targetRevision, string? publishedBy, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);
        var build = await db.Builds.FirstOrDefaultAsync(b => b.Id == buildId, ct)
            ?? throw new InvalidOperationException("Сборка не найдена.");
        if (!build.IsPublished)
            throw new InvalidOperationException("Сначала опубликуйте сборку, прежде чем откатывать ревизию.");
        if (targetRevision >= build.Revision)
            throw new InvalidOperationException("Для отката выберите более раннюю опубликованную ревизию.");
        var target = await db.BuildRevisions.AsNoTracking()
            .FirstOrDefaultAsync(r => r.GameBuildId == buildId && r.Revision == targetRevision, ct)
            ?? throw new InvalidOperationException($"История ревизии r{targetRevision} не найдена.");

        build.Revision++;
        var clientManifest = JsonSerializer.Deserialize<BuildManifestDto>(target.ClientManifestJson, LumoraJson.Options)
            ?? throw new InvalidOperationException("Манифест клиентской сборки повреждён.");
        var serverManifest = JsonSerializer.Deserialize<ServerManifestDto>(target.ServerManifestJson, LumoraJson.Options)
            ?? throw new InvalidOperationException("Манифест серверной сборки повреждён.");
        build.PublishedManifestJson = JsonSerializer.Serialize(clientManifest with { Revision = build.Revision }, LumoraJson.Options);
        build.PublishedServerManifestJson = JsonSerializer.Serialize(serverManifest with { Revision = build.Revision }, LumoraJson.Options);
        build.PublishedAt = time.GetUtcNow();
        build.UpdatedAt = build.PublishedAt.Value.AddMilliseconds(1); // Current editor files remain a separate, unpublished draft.
        db.BuildRevisions.Add(new PublishedBuildRevision
        {
            GameBuildId = build.Id,
            Revision = build.Revision,
            ClientManifestJson = build.PublishedManifestJson,
            ServerManifestJson = build.PublishedServerManifestJson,
            PublishedAt = build.PublishedAt.Value,
            PublishedBy = CleanActor(publishedBy),
            IsRollback = true,
            RolledBackFromRevision = targetRevision,
        });
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        _ = agents.PushBuildAsync(build.Id);
        return build.Revision;
    }

    private static string? CleanActor(string? actor) => string.IsNullOrWhiteSpace(actor) ? null : actor.Trim()[..Math.Min(actor.Trim().Length, 256)];

    /// <summary>
    /// What a game server needs from the build: files for both sides and server-only files (optional mods that are
    /// off by default stay out). URLs, server id and authlib-injector are filled in per request.
    /// </summary>
    public static ServerManifestDto ServerManifestOf(GameBuild build, int? revision = null)
    {
        var files = build.Files.Where(f => f.Side != FileSide.Client && f.Mode != FileInstallMode.OptionalOff)
            .OrderBy(f => f.Path)
            .Select(f => new BuildFileDto(f.Path, f.Sha1, f.Size, "", FileInstallMode.Required, f.DisplayName)).ToList();
        BuildPath.ValidateUniqueFileTree(files.Select(file => file.Path));
        return new ServerManifestDto(Guid.Empty, build.Id, build.Name, revision ?? build.Revision,
            build.MinecraftVersion, build.Loader, build.LoaderVersion, build.JavaMajorVersion, build.JvmArguments,
            files, build.SyncRules.Select(r => new SyncRuleDto(r.Path, r.Policy)).ToList(), null, "");
    }

    public static BuildManifestDto ClientManifestOf(GameBuild build, int? revision = null)
    {
        var files = build.Files.Where(f => f.Side != FileSide.Server).OrderBy(f => f.Path)
            .Select(f => new BuildFileDto(f.Path, f.Sha1, f.Size, "", f.Mode, f.DisplayName)).ToList();
        BuildPath.ValidateUniqueFileTree(files.Select(file => file.Path));
        return new BuildManifestDto(build.Id, build.Name, revision ?? build.Revision, build.MinecraftVersion,
            build.Loader, build.LoaderVersion, build.JavaMajorVersion, build.RecommendedMemoryMb, build.JvmArguments,
            files, build.SyncRules.Select(r => new SyncRuleDto(r.Path, r.Policy)).ToList(), []);
    }

    /// <summary>Hides the build (and its servers) from launchers.</summary>
    public async Task UnpublishAsync(Guid buildId, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        await db.Builds.Where(b => b.Id == buildId).ExecuteUpdateAsync(s => s.SetProperty(b => b.IsPublished, false), ct);
    }

    public async Task DeleteAsync(Guid buildId, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var build = await db.Builds.Include(b => b.Servers).FirstOrDefaultAsync(b => b.Id == buildId, ct);
        if (build is null)
            return;
        await db.BuildTestRuns.Where(r => r.GameBuildId == buildId).ExecuteDeleteAsync(ct);
        foreach (var server in build.Servers)
            server.GameBuildId = null;
        db.Builds.Remove(build);
        await db.SaveChangesAsync(ct);
    }

    private static async Task<bool> UpsertAsync(LumoraDbContext db, Guid buildId, string path, string sha1, long size, CancellationToken ct,
        FileSide? side = null, FileInstallMode? mode = null)
    {
        var existing = await db.BuildFiles.FirstOrDefaultAsync(f => f.GameBuildId == buildId && f.Path == path, ct);
        if (existing is not null)
        {
            existing.Sha1 = sha1;
            existing.Size = size;
            await db.SaveChangesAsync(ct);
            return false;
        }
        var (defaultSide, defaultMode) = BuildPath.Defaults(path);
        db.BuildFiles.Add(new BuildFile
        {
            GameBuildId = buildId, Path = path, Sha1 = sha1, Size = size,
            Side = side ?? defaultSide, Mode = mode ?? defaultMode,
        });
        await db.SaveChangesAsync(ct);
        return true;
    }

    private async Task TouchAsync(LumoraDbContext db, Guid buildId, CancellationToken ct, bool notifyAgents = true)
    {
        await db.SaveChangesAsync(ct);
        var now = time.GetUtcNow();
        await db.Builds.Where(b => b.Id == buildId).ExecuteUpdateAsync(s => s
            .SetProperty(b => b.UpdatedAt, now)
            .SetProperty(b => b.DraftRevision, b => b.DraftRevision + 1), ct);
        if (notifyAgents)
            _ = agents.PushBuildAsync(buildId);
    }
}
