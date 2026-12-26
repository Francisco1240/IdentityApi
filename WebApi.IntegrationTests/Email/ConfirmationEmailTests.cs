using System.Net;
using System.Net.Sockets;
using System.Text;
using Application.Abstractions.Email;
using Outcome = Application.Abstractions.Email.ConfirmationEmailDeliveryOutcome;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using MimeKit;
using Persistence.Identity;
using Serilog;
using Serilog.Formatting.Compact;
using WebApi.Email;

namespace WebApi.IntegrationTests;

public sealed class ConfirmationEmailTests
{
    private const string Recipient = "josé@example.test";
    private const string LocalUrl = "http://localhost:5173/activate";
    private readonly CaptureSink _logs = new();

    private IHost CreateHost(int port, bool production = false, string? setting = null, string? value = null)
    {
        var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings
        {
            DisableDefaults = true,
            EnvironmentName = production ? Environments.Production : Environments.Development
        });
        var config = builder.Configuration;
        config["Email:FromName"] = "IdentityApi";
        config["Email:FromAddress"] = "sender@example.test";
        config["Email:ConfirmationUrl"] = production ? "https://app.example.test/confirm" : LocalUrl;
        config["Smtp:Host"] = "127.0.0.1";
        config["Smtp:Port"] = port.ToString();
        config["Smtp:Security"] = production ? "StartTls" : "None";
        if (setting is not null)
        {
            config[setting] = value;
        }

        builder.Services.AddSerilog(logger => logger.WriteTo.Sink(_logs), preserveStaticLogger: true);
        builder.Services.AddConfirmationEmail(config, builder.Environment);
        return builder.Build();
    }

    [Theory]
    [InlineData(true, "Smtp:Security", "StartTlsWhenAvailable")]
    [InlineData(true, "Smtp:Security", "None")]
    [InlineData(true, "Email:ConfirmationUrl", "http://app.example.test/confirm")]
    [InlineData(true, "Email:ConfirmationUrl", "https://user@host.test/confirm#other")]
    [InlineData(true, "Smtp:Username", "missing-password")]
    [InlineData(true, "ConfirmationEmailWorker:PollingInterval", "00:00:00")]
    [InlineData(true, "ConfirmationEmailWorker:LeaseDuration", "00:00:40")]
    [InlineData(true, "ConfirmationEmailWorker:LeaseDuration", "00:10:01")]
    [InlineData(true, "ConfirmationEmailWorker:ErrorDelay", "00:00:00")]
    [InlineData(true, "Smtp:Timeout", "00:00:31")]
    [InlineData(false, "Smtp:Host", "external.example.test")]
    public async Task UnsafeSettings_PreventStartup(bool production, string key, string value)
    {
        var staticLogger = Log.Logger;
        using (var host = CreateHost(1025, production, key, value))
        {
            Assert.Same(staticLogger, Log.Logger);
            var error = await Assert.ThrowsAsync<OptionsValidationException>(() =>
                host.StartAsync(TestContext.Current.CancellationToken));
            var expected = key.Split(':')[0] switch
            {
                "Email" => typeof(EmailOptions),
                "Smtp" => typeof(SmtpOptions),
                "ConfirmationEmailWorker" => typeof(ConfirmationEmailWorkerOptions),
                _ => throw new ArgumentOutOfRangeException(nameof(key))
            };
            Assert.Equal(expected, error.OptionsType);
            Assert.Single(error.Failures);
        }

        Assert.Same(staticLogger, Log.Logger);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SubmittedMessage_DistinguishesLostReplyFromFailedQuit(bool acknowledge)
    {
        await using var factory = new ApiFactory();
        using var identityScope = factory.Services.CreateScope();
        var users = identityScope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        var user = new ApplicationUser { SecurityStamp = Guid.NewGuid().ToString() };
        var token = await users.GenerateEmailConfirmationTokenAsync(user);
        var code = WebEncoders.Base64UrlEncode(Encoding.UTF8.GetBytes(token));

        using var server = new TcpListener(IPAddress.Loopback, 0);
        server.Start();
        using var host = CreateHost(((IPEndPoint)server.LocalEndpoint).Port);
        using var scope = host.Services.CreateScope();
        var sender = scope.ServiceProvider.GetRequiredService<IConfirmationEmailSender>();
        using var guard = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        guard.CancelAfter(TimeSpan.FromSeconds(15));

        var receipt = ReceiveMessageAsync(server, acknowledge, guard.Token);
        var result = await sender.SendAsync(Recipient, user.Id, code, guard.Token);
        Assert.Equal(acknowledge ? Outcome.Accepted : Outcome.DeliveryUnknown, result);
        using var message = await receipt;
        Assert.Equal(Recipient, Assert.Single(message.To.Mailboxes).Address);
        Assert.Equal("sender@example.test", Assert.Single(message.From.Mailboxes).Address);
        Assert.Empty(message.Cc);
        Assert.Empty(message.Bcc);
        var expected = $"{LocalUrl}#userId={user.Id:D}&code={code}";
        Assert.True(message.TextBody?.Contains(expected, StringComparison.Ordinal));
        Assert.True(WebUtility.HtmlDecode(message.HtmlBody)?.Contains($"href=\"{expected}\"", StringComparison.Ordinal));
        AssertSafeLogs(Recipient, token, code);
    }

    [Fact]
    public async Task RecoveryMail_UsesConfiguredIssuer_AndKeepsPrivateCodeOutOfUrls()
    {
        using var server = new TcpListener(IPAddress.Loopback, 0);
        server.Start();
        using var host = CreateHost(((IPEndPoint)server.LocalEndpoint).Port,
            setting: "OAuth:Issuer", value: "https://issuer.example.test");
        using var scope = host.Services.CreateScope();
        using var guard = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        guard.CancelAfter(TimeSpan.FromSeconds(15));
        var receipt = ReceiveMessageAsync(server, true, guard.Token);
        var code = WebEncoders.Base64UrlEncode(System.Security.Cryptography.RandomNumberGenerator.GetBytes(1200));
        var sender = scope.ServiceProvider.GetRequiredService<IConfirmationEmailSender>();
        Assert.Equal(Outcome.Accepted, await sender.SendAsync(Recipient, Guid.NewGuid(), code, guard.Token,
            EmailPurpose.PasswordRecovery));
        using var message = await receipt;
        Assert.Contains("https://issuer.example.test/account/reset-password ", message.TextBody);
        Assert.Contains(code, message.TextBody);
        Assert.DoesNotContain("#", message.TextBody);
        AssertSafeLogs(Recipient, code);
    }

    // Drop the connection either before acknowledging DATA or after receiving QUIT.
    private static async Task<MimeMessage> ReceiveMessageAsync(TcpListener server, bool acknowledge, CancellationToken cancellation)
    {
        using var client = await server.AcceptTcpClientAsync(cancellation);
        using var stream = client.GetStream();
        using var reader = new StreamReader(stream, Encoding.UTF8, leaveOpen: true);
        using var writer = new StreamWriter(stream, new UTF8Encoding(false), leaveOpen: true)
        {
            AutoFlush = true, NewLine = "\r\n"
        };

        await writer.WriteLineAsync("220 localhost");
        Assert.StartsWith("EHLO ", await reader.ReadLineAsync(cancellation));
        await writer.WriteLineAsync("250-localhost\r\n250-8BITMIME\r\n250 SMTPUTF8");
        var from = await reader.ReadLineAsync(cancellation);
        Assert.Contains("SMTPUTF8", from);
        await writer.WriteLineAsync("250 OK");
        Assert.Equal($"RCPT TO:<{Recipient}>", await reader.ReadLineAsync(cancellation));
        await writer.WriteLineAsync("250 OK");
        Assert.Equal("DATA", await reader.ReadLineAsync(cancellation));
        await writer.WriteLineAsync("354 Send message");

        var data = new StringBuilder();
        while (await reader.ReadLineAsync(cancellation) is { } line && line != ".")
        {
            data.Append(line.StartsWith("..", StringComparison.Ordinal) ? line[1..] : line).Append("\r\n");
        }

        if (acknowledge)
        {
            await writer.WriteLineAsync("250 Accepted");
            Assert.Equal("QUIT", await reader.ReadLineAsync(cancellation));
        }
        using var buffer = new MemoryStream(Encoding.UTF8.GetBytes(data.ToString()));
        return await MimeMessage.LoadAsync(buffer, cancellation);
    }

    [Fact]
    public async Task RequiredTls_StopsBeforeSendingDataAndKeepsServerReplyPrivate()
    {
        using var server = new TcpListener(IPAddress.Loopback, 0);
        server.Start();
        using var host = CreateHost(((IPEndPoint)server.LocalEndpoint).Port, production: true);
        using var scope = host.Services.CreateScope();
        var sender = scope.ServiceProvider.GetRequiredService<IConfirmationEmailSender>();
        using var guard = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        guard.CancelAfter(TimeSpan.FromSeconds(10));
        const string recipient = "user@example.test";
        var sending = sender.SendAsync(recipient, Guid.NewGuid(), "test-only-code", guard.Token);

        using var client = await server.AcceptTcpClientAsync(guard.Token);
        using var stream = client.GetStream();
        using var reader = new StreamReader(stream);
        await stream.WriteAsync("220 localhost\r\n"u8.ToArray(), guard.Token);
        Assert.StartsWith("EHLO ", await reader.ReadLineAsync(guard.Token));
        await stream.WriteAsync("250 private-server-message\r\n"u8.ToArray(), guard.Token);

        Assert.Equal(Outcome.PermanentFailure, await sending);
        Assert.Null(await reader.ReadLineAsync(guard.Token));
        AssertSafeLogs("private-server-message", recipient, "test-only-code");
    }

    [Theory]
    [InlineData(450, Outcome.TransientFailure)]
    [InlineData(550, Outcome.PermanentFailure)]
    public async Task RejectedRecipient_DoesNotExposeServerDiagnostics(int status, Outcome outcome)
    {
        using var server = new TcpListener(IPAddress.Loopback, 0);
        server.Start();
        using var host = CreateHost(((IPEndPoint)server.LocalEndpoint).Port);
        using var scope = host.Services.CreateScope();
        var sender = scope.ServiceProvider.GetRequiredService<IConfirmationEmailSender>();
        using var guard = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        guard.CancelAfter(TimeSpan.FromSeconds(10));
        var sending = sender.SendAsync(Recipient, Guid.NewGuid(), "test-only-code", guard.Token);

        using var client = await server.AcceptTcpClientAsync(guard.Token);
        using var stream = client.GetStream();
        using var reader = new StreamReader(stream);
        await stream.WriteAsync("220 localhost\r\n"u8.ToArray(), guard.Token);
        Assert.StartsWith("EHLO ", await reader.ReadLineAsync(guard.Token));
        await stream.WriteAsync("250-localhost\r\n250-8BITMIME\r\n250 SMTPUTF8\r\n"u8.ToArray(), guard.Token);
        Assert.StartsWith("MAIL FROM:", await reader.ReadLineAsync(guard.Token));
        await stream.WriteAsync("250 OK\r\n"u8.ToArray(), guard.Token);
        Assert.StartsWith("RCPT TO:", await reader.ReadLineAsync(guard.Token));
        var rejection = Encoding.UTF8.GetBytes($"{status} private-server-message {Recipient} test-only-code\r\n");
        await stream.WriteAsync(rejection, guard.Token);
        // MailKit resets the transaction after a recipient rejection.
        if (await reader.ReadLineAsync(guard.Token) == "RSET")
        {
            await stream.WriteAsync("250 OK\r\n"u8.ToArray(), guard.Token);
        }

        Assert.Equal(outcome, await sending);
        Assert.Contains(_logs.Events, e => e.RenderMessage().Contains(outcome.ToString(), StringComparison.Ordinal));
        AssertSafeLogs("private-server-message", Recipient, "test-only-code");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task StalledServer_DistinguishesCancellationFromTimeout(bool cancel)
    {
        using var server = new TcpListener(IPAddress.Loopback, 0);
        server.Start();
        using var host = CreateHost(((IPEndPoint)server.LocalEndpoint).Port, setting: "Smtp:Timeout", value: "00:00:01");
        using var scope = host.Services.CreateScope();
        var sender = scope.ServiceProvider.GetRequiredService<IConfirmationEmailSender>();
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var sending = sender.SendAsync(Recipient, Guid.NewGuid(), "test-only-code", caller.Token);
        using var client = await server.AcceptTcpClientAsync(TestContext.Current.CancellationToken);

        if (cancel)
        {
            await caller.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                sending.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
        }
        else
        {
            var result = await sending.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            Assert.Equal(Outcome.ConnectionFailed, result);
            AssertSafeLogs(Recipient, "test-only-code");
        }
    }

    [Fact]
    public async Task InvalidRecipientOrCode_NeverConnects()
    {
        using var server = new TcpListener(IPAddress.Loopback, 0);
        server.Start();
        using var host = CreateHost(((IPEndPoint)server.LocalEndpoint).Port);
        using var scope = host.Services.CreateScope();
        var sender = scope.ServiceProvider.GetRequiredService<IConfirmationEmailSender>();
        foreach (var (address, code) in new[]
        {
            ("one@example.test,other@example.test", "test"),
            ("one@example.test\r\nBcc: other@example.test", "test"),
            (Recipient, "abc&other=inject")
        })
        {
            var result = await sender.SendAsync(address, Guid.NewGuid(), code, TestContext.Current.CancellationToken);
            Assert.Equal(Outcome.PermanentFailure, result);
        }
        Assert.False(server.Pending());
    }

    private void AssertSafeLogs(params string[] sensitive)
    {
        using var output = new StringWriter();
        var formatter = new CompactJsonFormatter();
        foreach (var log in _logs.Events)
        {
            formatter.Format(log, output);
        }
        var text = output.ToString();
        foreach (var value in sensitive)
        {
            Assert.False(text.Contains(value, StringComparison.Ordinal));
        }
    }
}
