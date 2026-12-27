using System.Text.Json;
using Lumora.Auth.Core.Entities;
using Lumora.Auth.Core.Textures;
using Lumora.Auth.Data;
using Lumora.Contracts;
using Lumora.Shared;
using Microsoft.EntityFrameworkCore;

namespace Lumora.Auth.Web.Builds;

/// <summary>Admin operations on game servers.</summary>
public sealed class ServerService(IDbContextFactory<LumoraDbContext> dbFactory, Agents.AgentService agents, Agents.AgentConnectionManager connections)
{
    public async Task<List<GameServer>> ListAsync(CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        return await db.Servers.AsNoTracking().Include(s => s.GameBuild).Include(s => s.Agent)
            .OrderBy(s => s.SortOrder).ThenBy(s => s.Name).ToListAsync(ct);
    }

    /// <summary>Creates or updates a server. Returns an error message or null.</summary>
    public async Task<string?> SaveAsync(GameServer edited, CancellationToken ct = default)
    {
        var name = edited.Name?.Trim() ?? "";
        var address = edited.Address?.Trim().ToLowerInvariant() ?? "";
        if (name.Length == 0)
            return "Укажите название сервера.";
        if (address.Length == 0 || address.Contains(' ') || address.Contains('/') || address.Contains(':'))
            return "Адрес — это домен или IP без порта, например play.example.com (порт задаётся отдельно).";
        if (edited.Port is < 1 or > 65535)
            return "Порт должен быть от 1 до 65535.";

        await using var db = await dbFactory.CreateDbContextAsync(ct);
        if (await db.Servers.AnyAsync(s => s.Id != edited.Id && s.Address == address && s.Port == edited.Port, ct))
            return "Сервер с таким адресом и портом уже есть.";

        var server = await db.Servers.FirstOrDefaultAsync(s => s.Id == edited.Id, ct);
        if (server is null)
        {
            server = new GameServer { Id = edited.Id, Name = name, Address = address };
            db.Servers.Add(server);
        }
        else if (server.IsTestInstance)
            return "Основные параметры тестовой копии нельзя редактировать: удалите её и создайте заново от нужного сервера.";
        server.Name = name;
        server.Description = string.IsNullOrWhiteSpace(edited.Description) ? null : edited.Description.Trim();
        server.Address = address;
        server.Port = edited.Port;
        server.GameBuildId = edited.GameBuildId;
        server.SortOrder = edited.SortOrder;
        server.AddToServerList = edited.AddToServerList;
        server.AutoConnect = edited.AutoConnect;
        server.IsEnabled = edited.IsEnabled;
        server.IconBase64 = edited.IconBase64;
        await db.SaveChangesAsync(ct);
        if (server.AgentId is not null)
            _ = agents.PushConfigAsync(server.Id);
        return null;
    }

    public async Task<string?> DeleteAsync(Guid id, bool deleteFiles = false, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var server = await db.Servers.AsNoTracking().FirstOrDefaultAsync(s => s.Id == id, ct);
        if (server is null)
            return null;
        var agentId = server.AgentId;
        if (server.IsTestInstance || deleteFiles)
        {
            if (agentId is not { } cleanupAgentId)
                return server.IsTestInstance
                    ? "Тестовый сервер не удалён: он не привязан к агенту, поэтому каталог нельзя очистить безопасно."
                    : "Файлы не удалены: сервер не привязан к агенту. Запись сохранена.";
            var removed = await agents.RemoveServerAsync(cleanupAgentId, id, deleteFiles: true, ct);
            if (!removed.Ok)
                return $"Сервер не удалён: {removed.Error} Файлы и мир сохранены.";
        }
        await db.Servers.Where(s => s.Id == id).ExecuteDeleteAsync(ct);
        if (agentId is not null && !server.IsTestInstance)
            _ = agents.PushConfigAsync(id, agentId);
        return null;
    }

    /// <summary>Creates an independently stored test copy on the same host's dedicated test agent.</summary>
    public async Task<(GameServer? Server, string? Error)> CreateTestInstanceAsync(Guid sourceId, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var source = await db.Servers.AsNoTracking().Include(s => s.GameBuild).Include(s => s.Agent)
            .FirstOrDefaultAsync(s => s.Id == sourceId, ct);
        if (source is null)
            return (null, "Исходный сервер не найден.");
        if (source.AgentId is null || source.Agent is null || source.GameBuildId is null || source.GameBuild is null)
            return (null, "Для тестовой копии нужен сервер с назначенным агентом и сборкой.");
        if (source.IsTestInstance)
            return (null, "Нельзя создавать тестовую копию из другой тестовой копии.");
        var sourceAgent = source.Agent;
        if (sourceAgent.IsTestAgent)
            return (null, "Тестовую копию можно создать только от production-сервера.");

        if (string.IsNullOrWhiteSpace(sourceAgent.Hostname))
            return (null, "Исходный агент ещё не сообщил имя хоста.");
        var testAgents = await db.Agents.AsNoTracking()
            .Where(a => a.IsTestAgent && !a.IsRevoked && a.Hostname != null
                && a.Hostname.ToLower() == sourceAgent.Hostname.ToLower())
            .ToListAsync(ct);
        if (testAgents.Count != 1)
            return (null, testAgents.Count == 0
                ? "Для этой машины не назначен отдельный Linux-тестовый агент. Назначьте его в «Админка → Агенты»."
                : "Для этой машины назначено несколько тестовых агентов; оставьте один.");
        var testAgent = testAgents[0];
        if (!connections.IsOnline(testAgent.Id))
            return (null, $"Отдельный тестовый агент «{testAgent.Name}» не в сети. Тестовую копию можно создавать, когда агент подключён.");

        var occupiedPorts = await db.Servers.Select(s => s.Port).ToListAsync(ct);
        var port = Enumerable.Range(25000, 7000).FirstOrDefault(p => !occupiedPorts.Contains(p));
        if (port == 0)
            return (null, "Не найден свободный порт в диапазоне 25000–31999.");

        var test = new GameServer
        {
            Name = $"ТЕСТ — {source.Name}",
            Description = "Изолированный тестовый сервер. Видят только игроки из тестового списка.",
            Address = source.Address,
            Port = port,
            GameBuildId = source.GameBuildId,
            IsTestInstance = true,
            TestExpiresAt = DateTimeOffset.UtcNow.AddDays(TestServerLimits.LeaseDays),
            TestWhitelistJson = "[]",
            IsEnabled = true,
            AddToServerList = true,
            AutoConnect = false,
            SortOrder = int.MaxValue,
            AgentId = testAgent.Id,
            MemoryMb = Math.Clamp(Math.Min(source.MemoryMb, 2048), 512, 2048),
            ExtraJvmArgs = source.ExtraJvmArgs,
            AutoStart = false,
            AutoRestart = false,
            BackupsToKeep = 2,
            ServerProperties = TestProperties(source.ServerProperties),
            EulaAcceptedAt = source.EulaAcceptedAt,
            EulaAcceptedBy = source.EulaAcceptedBy,
        };
        db.Servers.Add(test);
        await db.SaveChangesAsync(ct);
        _ = agents.PushConfigAsync(test.Id);
        return (test, null);
    }

    public async Task<(DateTimeOffset? ExpiresAt, string? Error)> ExtendTestLeaseAsync(Guid serverId, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var server = await db.Servers.FirstOrDefaultAsync(item => item.Id == serverId, ct);
        if (server is not { IsTestInstance: true })
            return (null, "Тестовый сервер не найден.");

        server.TestExpiresAt = DateTimeOffset.UtcNow.AddDays(TestServerLimits.LeaseDays);
        await db.SaveChangesAsync(ct);
        _ = agents.PushConfigAsync(server.Id);
        return (server.TestExpiresAt, null);
    }

    private static string TestProperties(string? source)
    {
        var lines = (source ?? "").Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(line => !line.StartsWith("server-ip=", StringComparison.OrdinalIgnoreCase)
                && !line.StartsWith("server-port=", StringComparison.OrdinalIgnoreCase)
                && !line.StartsWith("white-list=", StringComparison.OrdinalIgnoreCase)
                && !line.StartsWith("enforce-whitelist=", StringComparison.OrdinalIgnoreCase))
            .ToList();
        lines.Add("white-list=true");
        lines.Add("enforce-whitelist=true");
        return string.Join(Environment.NewLine, lines);
    }

    /// <summary>
    /// Saves how the agent runs the server. Accepting the EULA is recorded once with the admin name.
    /// Returns an error message or null.
    /// </summary>
    public async Task<string?> SaveManagementAsync(GameServer edited, bool acceptEula, string? actor, string? testWhitelistNames = null, CancellationToken ct = default)
    {
        if (edited.MemoryMb is < 512 or > 262144)
            return "Память: от 512 МБ до 256 ГБ.";
        if (edited.BackupsToKeep is < 1 or > 100)
            return "Хранить бэкапов: от 1 до 100.";
        Agents.AgentService.ParseTimes(edited.RestartTimes, out var timeError);
        if (timeError is not null)
            return "Перезапуск: " + timeError;
        Agents.AgentService.ParseTimes(edited.BackupTimes, out timeError);
        if (timeError is not null)
            return "Бэкапы: " + timeError;
        Agents.AgentService.ParseProperties(edited.ServerProperties, out var propError);
        if (propError is not null)
            return "server.properties: " + propError;
        foreach (var arg in Agents.AgentService.SplitLines(edited.ExtraJvmArgs))
        {
            if (!arg.StartsWith('-') || arg.StartsWith("-javaagent", StringComparison.OrdinalIgnoreCase)
                || arg.StartsWith("-Xmx", StringComparison.Ordinal) || arg.Contains('\0'))
                return $"Аргумент JVM «{arg}» не подходит: по одному в строке, начинается с «-»; -Xmx и -javaagent сайт задаёт сам.";
        }

        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var server = await db.Servers.FirstOrDefaultAsync(s => s.Id == edited.Id, ct);
        if (server is null)
            return "Сервер не найден.";
        if (server.IsTestInstance)
        {
            edited.MemoryMb = Math.Min(edited.MemoryMb, 2048);
            edited.AgentId = server.AgentId;
            edited.AutoStart = false;
            edited.AutoRestart = false;
            edited.ServerProperties = TestProperties(edited.ServerProperties);
            var names = (testWhitelistNames ?? "").Split([',', ';', '\n', '\r'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            if (names.Any(name => name.Length is < 3 or > 16 || name.Any(c => !(char.IsAsciiLetterOrDigit(c) || c == '_'))))
                return "В тестовый список можно добавить только ники игроков Lumora длиной 3–16 символов.";
            var profiles = await db.Profiles.AsNoTracking().Where(p => names.Contains(p.Name))
                .Select(p => new TestWhitelistProfileDto(p.Id, p.Name)).ToListAsync(ct);
            if (profiles.Count != names.Length)
            {
                var known = profiles.Select(p => p.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
                return "Не найдены профили Lumora: " + string.Join(", ", names.Where(name => !known.Contains(name))) + ".";
            }
            server.TestWhitelistJson = JsonSerializer.Serialize(profiles, LumoraJson.Options);
        }
        if (edited.AgentId is { } agentId)
        {
            var agent = await db.Agents.AsNoTracking().FirstOrDefaultAsync(a => a.Id == agentId && !a.IsRevoked, ct);
            if (agent is null)
                return "Агент не найден или отозван.";
            if (agent.IsTestAgent != server.IsTestInstance)
                return server.IsTestInstance
                    ? "Тестовый сервер можно назначить только отдельному тестовому агенту."
                    : "Тестовый агент принимает только изолированные тестовые серверы.";
        }

        var previousAgent = server.AgentId;
        server.AgentId = edited.AgentId;
        server.MemoryMb = edited.MemoryMb;
        server.ExtraJvmArgs = Blank(edited.ExtraJvmArgs);
        server.AutoStart = edited.AutoStart;
        server.AutoRestart = edited.AutoRestart;
        server.RestartTimes = Blank(string.Join(", ", Agents.AgentService.ParseTimes(edited.RestartTimes, out _)));
        server.BackupTimes = Blank(string.Join(", ", Agents.AgentService.ParseTimes(edited.BackupTimes, out _)));
        server.BackupsToKeep = edited.BackupsToKeep;
        server.ServerProperties = Blank(edited.ServerProperties);
        if (acceptEula && server.EulaAcceptedAt is null)
        {
            server.EulaAcceptedAt = DateTimeOffset.UtcNow;
            server.EulaAcceptedBy = actor;
        }
        await db.SaveChangesAsync(ct);
        _ = agents.PushConfigAsync(server.Id, previousAgent);
        return null;
    }

    private static string? Blank(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();

    /// <summary>Converts an uploaded picture to the 64×64 base64 PNG Minecraft uses.</summary>
    public static string MakeIcon(byte[] picture) => Convert.ToBase64String(ServerIcon.Process(picture));
}
