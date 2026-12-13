using Lumora.Auth.Tests.Infrastructure;

namespace Lumora.Auth.Tests;

[Collection(AppCollection.Name)]
public sealed class ErrorPageTests(LumoraAppFactory app)
{
    [Fact]
    public async Task Error_page_is_localized_and_does_not_show_development_details()
    {
        using var client = app.CreateClient();
        using var response = await client.GetAsync("/Error");
        var html = await response.Content.ReadAsStringAsync();

        Assert.Equal(System.Net.HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("Внутренняя ошибка", html);
        Assert.Contains("Код обращения:", html);
        Assert.Contains("На главную", html);
        Assert.DoesNotContain("Development Mode", html);
        Assert.DoesNotContain("An error occurred while processing your request.", html);
    }

    [Fact]
    public async Task Unhandled_exception_returns_500_with_safe_error_page()
    {
        using var client = app.CreateClient();
        using var response = await client.GetAsync("/__test/error");
        var html = await response.Content.ReadAsStringAsync();

        Assert.Equal(System.Net.HttpStatusCode.InternalServerError, response.StatusCode);
        Assert.Contains("Внутренняя ошибка", html);
        Assert.Contains("Код обращения:", html);
        Assert.DoesNotContain("Sensitive test exception marker", html);
        Assert.DoesNotContain("Development Mode", html);
    }
}
