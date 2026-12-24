using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Application.Abstractions.Email;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Persistence;
using Persistence.Email;

namespace WebApi.IntegrationTests;

public sealed class ConfirmationEmailPolicyTests
{
    [Fact]
    public void RetryDelay_DoublesUntilCappedAndCountsTheInitialAttempt()
    {
        var policy = new ConfirmationEmailPolicyOptions { MaxAttemptsPerJob = short.MaxValue, JitterPercentage = 0 };
        var failure = ConfirmationEmailDeliveryOutcome.ConnectionFailed;
        Assert.Equal(TimeSpan.FromMinutes(1), ConfirmationEmailRetryPolicy.GetDelay(policy, failure, 1));
        Assert.Equal(TimeSpan.FromMinutes(2), ConfirmationEmailRetryPolicy.GetDelay(policy, failure, 2));
        Assert.Equal(TimeSpan.FromMinutes(4), ConfirmationEmailRetryPolicy.GetDelay(policy, failure, 3));
        Assert.Equal(policy.MaxRetryDelay, ConfirmationEmailRetryPolicy.GetDelay(policy, failure, short.MaxValue - 1));
        Assert.Null(ConfirmationEmailRetryPolicy.GetDelay(policy, failure, short.MaxValue));
    }

    [Fact]
    public void RetryDelay_OnlyAuthorizedRetryableFailuresWithinBudget()
    {
        var policy = new ConfirmationEmailPolicyOptions();
        foreach (var result in Enum.GetValues<ConfirmationEmailDeliveryOutcome>())
        {
            Assert.Null(ConfirmationEmailRetryPolicy.GetDelay(policy, result, 0));
            Assert.Null(ConfirmationEmailRetryPolicy.GetDelay(policy, result, 3));
            var delay = ConfirmationEmailRetryPolicy.GetDelay(policy, result, 1);
            if (result is ConfirmationEmailDeliveryOutcome.TransientFailure or ConfirmationEmailDeliveryOutcome.ConnectionFailed)
                Assert.InRange(delay!.Value, policy.RecipientCooldown, TimeSpan.FromSeconds(72));
            else
                Assert.Null(delay);
        }
    }

    [Fact]
    public void RetryJitter_RespectsExponentialWindowAndMaximum()
    {
        var policy = new ConfirmationEmailPolicyOptions { MaxAttemptsPerJob = 10 };
        var failure = ConfirmationEmailDeliveryOutcome.TransientFailure;
        for (var i = 0; i < 32; i++)
        {
            Assert.InRange(ConfirmationEmailRetryPolicy.GetDelay(policy, failure, 2)!.Value,
                TimeSpan.FromSeconds(96), TimeSpan.FromSeconds(144));
            Assert.InRange(ConfirmationEmailRetryPolicy.GetDelay(policy, failure, 9)!.Value,
                TimeSpan.FromMinutes(12), policy.MaxRetryDelay);
        }
    }

    private static IHost BuildHost(string? key, string? setting = null, string? value = null)
    {
        var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { DisableDefaults = true });
        var config = builder.Configuration;
        config["DbProvider"] = "postgresql";
        config["ConnectionStrings:Database"] = "Host=127.0.0.1;Port=1;Database=unused;Username=unused";
        config["ConfirmationEmailPolicy:RecipientHashKey"] = key;
        if (setting is not null)
            config[$"ConfirmationEmailPolicy:{setting}"] = value;

        builder.Services.AddPersistence(config).AddScoped<IConfirmationEmailSender, RecordingEmailSender>();
        return builder.Build();
    }

    [Fact]
    public async Task RecipientKey_UsesIdentityNormalizationAndTheSharedSecretAcrossHosts()
    {
        var key = RandomNumberGenerator.GetBytes(32);
        var encoded = Convert.ToBase64String(key);
        using var first = BuildHost(encoded);
        using var second = BuildHost(encoded, "MaxAttemptsPerJob", "4");
        using var other = BuildHost(Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)));
        foreach (var host in new[] { first, second, other })
            await host.StartAsync(TestContext.Current.CancellationToken);

        using var one = first.Services.CreateScope();
        using var two = second.Services.CreateScope();
        using var three = other.Services.CreateScope();
        const string email = "jos\u00e9@example.test";
        var normalized = one.ServiceProvider.GetRequiredService<UserManager<Persistence.Identity.ApplicationUser>>()
            .NormalizeEmail(email)!;
        var expected = HMACSHA256.HashData(key, Encoding.UTF8.GetBytes(normalized));
        var generator = one.ServiceProvider.GetRequiredService<RecipientKeyGenerator>();
        Assert.Equal(expected, generator.Generate(email));
        Assert.Equal(expected, two.ServiceProvider.GetRequiredService<RecipientKeyGenerator>()
            .Generate(" JOSE\u0301@EXAMPLE.TEST "));
        Assert.NotEqual(expected, generator.Generate("other@example.test"));
        Assert.NotEqual(expected, three.ServiceProvider.GetRequiredService<RecipientKeyGenerator>().Generate(email));
        var options = two.ServiceProvider.GetRequiredService<IOptions<ConfirmationEmailPolicyOptions>>().Value;
        Assert.Equal(4, options.MaxAttemptsPerJob);
        Assert.False(JsonSerializer.Serialize(options).Contains(encoded, StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("invalid-base64!")]
    [InlineData("short")]
    public async Task Startup_RejectsInvalidSecretWithoutDisclosingIt(string? key)
    {
        if (key == "short")
            key = Convert.ToBase64String(RandomNumberGenerator.GetBytes(31));
        using var host = BuildHost(key);
        var error = await Assert.ThrowsAsync<OptionsValidationException>(() =>
            host.StartAsync(TestContext.Current.CancellationToken));
        Assert.Equal(typeof(ConfirmationEmailPolicyOptions), error.OptionsType);
        Assert.Contains("RecipientHashKey", Assert.Single(error.Failures));
        if (key is not null)
            Assert.False(error.ToString().Contains(key, StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("MaxAttemptsPerJob", "0")]
    [InlineData("InitialRetryDelay", "00:00:30")]
    [InlineData("MaxRetryDelay", "00:00:30")]
    [InlineData("JitterPercentage", "101")]
    [InlineData("UnknownDeliveryCooldown", "00:00:30")]
    [InlineData("RecipientDailyLimit", "4")]
    [InlineData("GlobalHourlyLimit", "29")]
    [InlineData("GlobalDailyLimit", "299")]
    [InlineData("RecoveryCooldown", "00:00:00")]
    [InlineData("RecoveryDailyLimit", "2")]
    [InlineData("EmailChangeHourlyLimit", "0")]
    [InlineData("MaxActiveJobs", "0")]
    [InlineData("CompletedJobRetentionDays", "0")]
    [InlineData("FailedJobRetentionDays", "0")]
    [InlineData("CompletedJobRetentionDays", "2147483647")]
    [InlineData("AttemptRetentionHours", "2147483647")]
    [InlineData("AttemptRetentionHours", "24")]
    [InlineData("CleanupInterval", "00:00:00")]
    [InlineData("CleanupInterval", "50.00:00:00")]
    [InlineData("CleanupBatchSize", "0")]
    public async Task InvalidPolicy_PreventsStartup(string setting, string value)
    {
        using var host = BuildHost(Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)), setting, value);
        var error = await Assert.ThrowsAsync<OptionsValidationException>(() =>
            host.StartAsync(TestContext.Current.CancellationToken));
        Assert.Equal(typeof(ConfirmationEmailPolicyOptions), error.OptionsType);
        Assert.Equal("Invalid confirmation email policy limits, intervals or retention.", Assert.Single(error.Failures));
    }
}
