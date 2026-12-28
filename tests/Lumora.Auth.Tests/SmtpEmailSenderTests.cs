using System.Net;
using System.Net.Sockets;
using System.Text;
using Lumora.Auth.Core.Entities;
using Lumora.Auth.Web;
using Lumora.Auth.Web.Settings;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MimeKit;

namespace Lumora.Auth.Tests;

public sealed class SmtpEmailSenderTests
{
    [Fact]
    public async Task Test_message_is_accepted_by_an_isolated_loopback_smtp_receiver()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var receivedMessage = ReceiveOneMessageAsync(listener);

        var site = new SiteSettingsService(
            null!,
            new EphemeralDataProtectionProvider(),
            Options.Create(new LumoraOptions()),
            Options.Create(new IdentityOptions()));
        using var loggerFactory = LoggerFactory.Create(_ => { });
        var sender = new SmtpEmailSender(site, loggerFactory.CreateLogger<SmtpEmailSender>());
        var settings = new SiteSettings
        {
            ServerName = "Loopback QA",
            SmtpHost = IPAddress.Loopback.ToString(),
            SmtpPort = port,
            SmtpSecurity = SmtpSecurity.None,
            MailFromAddress = "noreply@lumora.test",
        };

        await sender.SendTestAsync(settings, null, "qa@lumora.test");
        var wireMessage = await receivedMessage.WaitAsync(TimeSpan.FromSeconds(5));
        using var messageStream = new MemoryStream(Encoding.ASCII.GetBytes(wireMessage));
        var message = MimeMessage.Load(messageStream);

        Assert.Equal("noreply@lumora.test", message.From.Mailboxes.Single().Address);
        Assert.Equal("qa@lumora.test", message.To.Mailboxes.Single().Address);
        Assert.Equal("Проверка почты Loopback QA", message.Subject);
        Assert.Contains("Письма о регистрации и сбросе пароля будут приходить так же.", message.TextBody);
    }

    private static async Task<string> ReceiveOneMessageAsync(TcpListener listener)
    {
        using var client = await listener.AcceptTcpClientAsync();
        await using var stream = client.GetStream();
        using var reader = new StreamReader(stream, Encoding.ASCII, leaveOpen: true);
        await using var writer = new StreamWriter(stream, Encoding.ASCII, leaveOpen: true)
        {
            NewLine = "\r\n",
            AutoFlush = true,
        };

        await writer.WriteLineAsync("220 lumora-test ESMTP ready");
        var data = new StringBuilder();
        while (await reader.ReadLineAsync() is { } line)
        {
            if (line.StartsWith("EHLO ", StringComparison.OrdinalIgnoreCase))
            {
                await writer.WriteLineAsync("250-lumora-test");
                await writer.WriteLineAsync("250 SIZE 1048576");
            }
            else if (line.StartsWith("MAIL FROM:", StringComparison.OrdinalIgnoreCase)
                || line.StartsWith("RCPT TO:", StringComparison.OrdinalIgnoreCase)
                || line.Equals("RSET", StringComparison.OrdinalIgnoreCase))
            {
                await writer.WriteLineAsync("250 accepted");
            }
            else if (line.Equals("DATA", StringComparison.OrdinalIgnoreCase))
            {
                await writer.WriteLineAsync("354 send message");
                while (await reader.ReadLineAsync() is { } messageLine && messageLine != ".")
                    data.AppendLine(messageLine.StartsWith("..", StringComparison.Ordinal) ? messageLine[1..] : messageLine);
                await writer.WriteLineAsync("250 queued");
            }
            else if (line.Equals("QUIT", StringComparison.OrdinalIgnoreCase))
            {
                await writer.WriteLineAsync("221 closing connection");
                return data.ToString();
            }
            else
            {
                await writer.WriteLineAsync("250 accepted");
            }
        }

        throw new IOException("SMTP client disconnected before QUIT.");
    }
}
