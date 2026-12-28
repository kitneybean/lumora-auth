using System.Net;
using Lumora.Auth.Web;
using Lumora.Auth.Web.Components.Account.Pages;
using Lumora.Auth.Web.Components.Shared;
using Lumora.Auth.Web.Settings;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Lumora.Auth.Tests;

public sealed class RecoveryFeedbackTests
{
    private static async Task<string> Render<T>(string? support = null, Dictionary<string, object?>? parameters = null)
        where T : IComponent
    {
        await using var services = new ServiceCollection().AddLogging()
            .AddSingleton<IOptions<LumoraOptions>>(Options.Create(new LumoraOptions { AccountSupportUrl = support }))
            .BuildServiceProvider();
        await using var renderer = new HtmlRenderer(services, services.GetRequiredService<ILoggerFactory>());
        return await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var page = await renderer.RenderComponentAsync<T>(ParameterView.FromDictionary(parameters ?? new()));
            return WebUtility.HtmlDecode(page.ToHtmlString());
        });
    }

    private static Task<string> Operator(bool configured, AccountMailMonitor monitor) =>
        Render<AccountMailHealth>(parameters: new() { ["Configured"] = configured, ["Latest"] = monitor.Latest });

    [Theory]
    [InlineData(null, false)]
    [InlineData("https://support.example.invalid/help", true)]
    [InlineData("http://support.example.invalid/help", false)]
    [InlineData("https://user@support.example.invalid/help", false)]
    [InlineData("/admin", false)]
    public async Task Public_confirmation_offers_retry_and_only_trusted_public_help(string? support, bool linked)
    {
        var page = await Render<ForgotPasswordConfirmation>(support);
        Assert.Contains("Проверьте почту", page);
        Assert.Contains("Account/ForgotPassword", page);
        Assert.Contains("Account/Login", page);
        Assert.DoesNotContain("мы отправили", page, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("SMTP", page);
        Assert.Equal(linked, page.Contains("Связаться с поддержкой сервера"));
        if (linked) Assert.Contains(support!, page);
        else Assert.Contains("обратитесь к администратору", page);
    }

    [Fact]
    public async Task Missing_settings_do_not_dispatch_or_show_working()
    {
        var monitor = new AccountMailMonitor();
        var called = false;
        var attempt = await monitor.ObserveAsync(false, () => { called = true; return Task.CompletedTask; });
        Assert.False(called);
        Assert.Equal(AccountMailState.NotConfigured, attempt.State);
        Assert.Contains("не отправляются", await Operator(false, monitor));
        Assert.Contains("отправка была отключена", await Operator(true, monitor));
    }

    [Fact]
    public async Task Real_operator_component_distinguishes_unknown_error_acceptance_and_disabled()
    {
        const string recipient = "redacted-recipient@example.invalid";
        var monitor = new AccountMailMonitor();
        Assert.Contains("не наблюдалось", await Operator(true, monitor));
        var fail = await monitor.ObserveAsync(true, () => throw new IOException(recipient));
        Assert.Equal(AccountMailState.Failed, fail.State);
        Assert.DoesNotContain(recipient, fail.ToString());
        var failed = await Operator(true, monitor);
        Assert.Contains("ошибка отправки", failed);
        Assert.DoesNotContain(recipient, failed);
        var accepted = await monitor.ObserveAsync(true, () => Task.CompletedTask);
        Assert.Equal(AccountMailState.AcceptedByRelay, accepted.State);
        Assert.Contains("Доставка в ящик не проверена", await Operator(true, monitor));
        Assert.DoesNotContain("принял письмо", await Operator(false, monitor));
    }
}
