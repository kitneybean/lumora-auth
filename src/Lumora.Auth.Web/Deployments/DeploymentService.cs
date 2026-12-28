using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Lumora.Auth.Web.Settings;
using Microsoft.Extensions.Options;

namespace Lumora.Auth.Web.Deployments;

/// <summary>Dispatches only the repository's allowlisted deployment workflow with an immutable image digest.</summary>
public sealed partial class DeploymentService(
    IHttpClientFactory clients,
    SiteSettingsService settings,
    IOptions<LumoraOptions> options,
    ILogger<DeploymentService> logger)
{
    private const string Workflow = "deploy-candidate.yml";
    private const string Event = "workflow_dispatch";
    private const long MaxWorkflowRunsResponseBytes = 4L * 1024 * 1024;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public sealed record WorkflowRun(long Id, string Title, string Status, string? Conclusion, string Url, DateTimeOffset CreatedAt);
    public sealed record DispatchResult(bool Ok, string Message, string? Url = null, Guid? OperationId = null);
    public sealed record ProductionImageState(string Status, string? CurrentDigest, string? LastSuccessfulDigest);
    private sealed record WorkflowRunsResponse([property: JsonPropertyName("workflow_runs")] List<GitHubWorkflowRun> Runs);
    private sealed record GitHubWorkflowRun(long Id, [property: JsonPropertyName("display_title")] string DisplayTitle,
        string Status, string? Conclusion, [property: JsonPropertyName("html_url")] string HtmlUrl,
        [property: JsonPropertyName("created_at")] DateTimeOffset CreatedAt);

    public static ProductionImageState ProductionImage(IEnumerable<WorkflowRun> runs)
    {
        var productionRuns = runs.Where(run => run.Title.StartsWith("Deploy production ", StringComparison.Ordinal))
            .OrderByDescending(run => run.CreatedAt).ToList();
        if (productionRuns.Count == 0)
            return new ProductionImageState("неизвестно: нет истории production deploy", null, null);

        var latest = productionRuns[0];
        var lastSuccessful = productionRuns.FirstOrDefault(run => run.Status == "completed" && run.Conclusion == "success");
        var lastSuccessfulDigest = lastSuccessful is null ? null : ParseProductionDigest(lastSuccessful.Title);
        if (latest.Status != "completed" || latest.Conclusion != "success")
            return new ProductionImageState($"не подтверждён: последний rollout {latest.Status}{(latest.Conclusion is null ? "" : $" / {latest.Conclusion}")}", null, lastSuccessfulDigest);

        var currentDigest = ParseProductionDigest(latest.Title);
        return currentDigest is null
            ? new ProductionImageState("неизвестно: не удалось прочитать digest запуска", null, lastSuccessfulDigest)
            : new ProductionImageState("подтверждён последним успешным rollout", currentDigest, currentDigest);
    }

    private static string? ParseProductionDigest(string title)
    {
        var match = ProductionRunTitlePattern().Match(title);
        return match.Success ? match.Groups["digest"].Value : null;
    }

    public async Task<(IReadOnlyList<WorkflowRun> Runs, string? Error)> RecentRunsAsync(CancellationToken ct = default)
    {
        var token = settings.GitHubActionsToken(settings.Current);
        if (string.IsNullOrWhiteSpace(token)) return ([], "Сначала настройте токен GitHub Actions.");
        try
        {
            using var client = CreateClient(token);
            var repo = Repository();
            using var response = await client.GetAsync($"repos/{repo}/actions/workflows/{Workflow}/runs?event={Event}&per_page=100", ct);
            if (!response.IsSuccessStatusCode)
                return ([], response.StatusCode is System.Net.HttpStatusCode.Unauthorized or System.Net.HttpStatusCode.Forbidden
                    ? "GitHub отклонил токен: проверьте доступ Actions read/write к этому репозиторию."
                    : "GitHub не вернул историю deployment workflow.");
            var payload = await ReadJsonLimitedAsync<WorkflowRunsResponse>(response.Content, MaxWorkflowRunsResponseBytes, ct);
            // Return a wider gate window than the UI renders. A few unrelated deploy attempts must not
            // hide a still-valid successful staging run for the digest being promoted.
            return ((IReadOnlyList<WorkflowRun>)(payload?.Runs ?? []).Take(100).Select(run => new WorkflowRun(
                run.Id, run.DisplayTitle, run.Status, run.Conclusion, run.HtmlUrl, run.CreatedAt)).ToArray(), null);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception e) when (e is HttpRequestException or OperationCanceledException or JsonException or InvalidDataException)
        {
            logger.LogWarning(e, "Could not retrieve deployment workflow runs");
            return ([], "Не удалось связаться с GitHub Actions.");
        }
    }

    public async Task<DispatchResult> DispatchAsync(string target, string imageDigest, string? actor, CancellationToken ct = default)
    {
        var operationId = Guid.NewGuid();
        using var scope = logger.BeginScope(new Dictionary<string, object> { ["OperationId"] = operationId });
        if (target is not ("staging" or "production"))
            return new DispatchResult(false, "Разрешены только staging и production.", OperationId: operationId);
        if (!DigestPattern().IsMatch(imageDigest ?? ""))
            return new DispatchResult(false, "Укажите digest образа ghcr.io/kitneybean/lumora-auth@sha256:<64 hex>.", OperationId: operationId);
        if (target == "production")
        {
            var (runs, error) = await RecentRunsAsync(ct);
            if (error is not null) return new DispatchResult(false, error, OperationId: operationId);
            var staged = runs.Any(run => run.Title.StartsWith($"Deploy staging {imageDigest} op:", StringComparison.Ordinal)
                && run.Status == "completed" && run.Conclusion == "success");
            if (!staged)
                return new DispatchResult(false, "Сначала успешно разверните этот же digest в staging.", OperationId: operationId);
        }

        var token = settings.GitHubActionsToken(settings.Current);
        if (string.IsNullOrWhiteSpace(token))
            return new DispatchResult(false, "Сначала настройте токен GitHub Actions.", OperationId: operationId);
        try
        {
            using var client = CreateClient(token);
            var repo = Repository();
            using var response = await client.PostAsJsonAsync($"repos/{repo}/actions/workflows/{Workflow}/dispatches",
                new { @ref = "main", inputs = new { target, image_digest = imageDigest, operation_id = operationId.ToString("N") } }, Json, ct);
            if (!response.IsSuccessStatusCode)
            {
                logger.LogWarning("GitHub refused deployment dispatch: {StatusCode}; target={Target}; actor={Actor}; op={OperationId}",
                    (int)response.StatusCode, target, actor, operationId);
                return new DispatchResult(false, response.StatusCode is System.Net.HttpStatusCode.Unauthorized or System.Net.HttpStatusCode.Forbidden
                    ? "GitHub отклонил запрос. Проверьте Actions write для fine-grained token."
                    : "GitHub не принял deployment job. Проверьте workflow и branch main.", OperationId: operationId);
            }
            logger.LogInformation("Dispatched deployment {Target} for {ImageDigest}; actor={Actor}; op={OperationId}",
                target, imageDigest, actor, operationId);
            return new DispatchResult(true, $"Запуск {target} передан GitHub Actions.",
                $"https://github.com/{repo}/actions/workflows/{Workflow}", operationId);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception e) when (e is HttpRequestException or OperationCanceledException)
        {
            logger.LogError(e, "Deployment dispatch failed; target={Target}; op={OperationId}", target, operationId);
            return new DispatchResult(false, "Не удалось связаться с GitHub Actions.", OperationId: operationId);
        }
    }

    private HttpClient CreateClient(string token)
    {
        var client = clients.CreateClient(nameof(DeploymentService));
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    internal static async Task<T?> ReadJsonLimitedAsync<T>(HttpContent content, long maxBytes, CancellationToken ct)
    {
        if (maxBytes < 0)
            throw new ArgumentOutOfRangeException(nameof(maxBytes));
        if (content.Headers.ContentLength is { } length && length > maxBytes)
            throw new InvalidDataException($"GitHub response exceeds the {maxBytes}-byte limit.");

        await using var input = await content.ReadAsStreamAsync(ct);
        using var buffer = new MemoryStream();
        var chunk = new byte[81920];
        int read;
        while ((read = await input.ReadAsync(chunk, ct)) > 0)
        {
            if (read > maxBytes - buffer.Length)
                throw new InvalidDataException($"GitHub response exceeds the {maxBytes}-byte limit.");
            await buffer.WriteAsync(chunk.AsMemory(0, read), ct);
        }

        buffer.Position = 0;
        return await JsonSerializer.DeserializeAsync<T>(buffer, Json, ct);
    }

    private string Repository()
    {
        var repo = options.Value.DeploymentRepository.Trim();
        if (!RepositoryPattern().IsMatch(repo)) throw new InvalidOperationException("Deployment repository configuration is invalid.");
        return repo;
    }

    [GeneratedRegex("^ghcr\\.io/kitneybean/lumora-auth@sha256:[0-9a-f]{64}$", RegexOptions.CultureInvariant)]
    private static partial Regex DigestPattern();

    [GeneratedRegex("^Deploy production (?<digest>ghcr\\.io/kitneybean/lumora-auth@sha256:[0-9a-f]{64}) op:[0-9a-f]{32}$", RegexOptions.CultureInvariant)]
    private static partial Regex ProductionRunTitlePattern();

    [GeneratedRegex("^[A-Za-z0-9_.-]+/[A-Za-z0-9_.-]+$", RegexOptions.CultureInvariant)]
    private static partial Regex RepositoryPattern();
}
