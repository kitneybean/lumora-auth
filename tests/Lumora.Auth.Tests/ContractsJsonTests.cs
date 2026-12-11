using System.Text.Json;
using Lumora.Contracts;

namespace Lumora.Auth.Tests;

public class ContractsJsonTests
{
    [Fact]
    public void Enums_are_serialized_as_camel_case_strings()
    {
        var file = new BuildFileDto("mods/a.jar", "abc", 1, "https://x/files/abc", FileInstallMode.OptionalOn, null);

        var json = JsonSerializer.Serialize(file, LumoraJson.Options);

        Assert.Contains("\"mode\":\"optionalOn\"", json);
        Assert.Equal(file, JsonSerializer.Deserialize<BuildFileDto>(json, LumoraJson.Options));
    }

    [Fact]
    public void Server_status_roundtrips_operation_id_and_reads_older_payloads()
    {
        var operationId = Guid.NewGuid();
        var report = new ServerStatusReportDto(Guid.NewGuid(), ManagedServerState.Stopped, null, null,
            null, null, [], 0, 0, 0, null, "failed", operationId);

        var json = JsonSerializer.Serialize(report, LumoraJson.Options);
        Assert.Equal(operationId, JsonSerializer.Deserialize<ServerStatusReportDto>(json, LumoraJson.Options)!.OperationId);

        using var document = JsonDocument.Parse(json);
        var oldPayload = new Dictionary<string, JsonElement>();
        foreach (var property in document.RootElement.EnumerateObject())
            if (property.Name != "operationId")
                oldPayload[property.Name] = property.Value.Clone();

        var oldJson = JsonSerializer.Serialize(oldPayload, LumoraJson.Options);
        Assert.Null(JsonSerializer.Deserialize<ServerStatusReportDto>(oldJson, LumoraJson.Options)!.OperationId);
    }
}
