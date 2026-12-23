using System.Net;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using WebApi.Forwarding;

namespace WebApi.IntegrationTests;

public sealed class ForwardedHeadersTests
{
    private const string Proxy = "192.0.2.10";
    private const string Client = "198.51.100.1";
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData("Enabled", "true")]
    [InlineData("ForwardLimit", "0")]
    [InlineData("ForwardLimit", "-1")]
    [InlineData("KnownProxies:0", "localhost")]
    [InlineData("KnownProxies:0", "127.1")]
    [InlineData("KnownProxies:0", "0.0.0.0")]
    [InlineData("KnownProxies:0", "::")]
    [InlineData("KnownIPNetworks:0", "192.0.2.0/33")]
    [InlineData("KnownIPNetworks:0", "0.0.0.0/0")]
    [InlineData("KnownIPNetworks:0", "::/0")]
    [InlineData("KnownIPNetworks:0", "::ffff:0:0/96")]
    public async Task InvalidTrustSettingsPreventStartup(string key, string value)
    {
        var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { DisableDefaults = true });
        builder.Configuration["ForwardedHeaders:" + key] = value;
        builder.Services.AddTrustedForwarding();
        using var host = builder.Build();
        var error = await Assert.ThrowsAsync<OptionsValidationException>(() => host.StartAsync(Token));
        Assert.Equal(typeof(TrustedForwardingOptions), error.OptionsType);
        Assert.Equal("Invalid forwarded header trust settings.", Assert.Single(error.Failures));
    }

    [Fact]
    public async Task AutomaticActivationIsRejectedEvenWhenForwardingIsDisabled()
    {
        var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { DisableDefaults = true });
        builder.Configuration["ForwardedHeaders_Enabled"] = "true";
        builder.Services.AddTrustedForwarding();
        using var host = builder.Build();
        var error = await Assert.ThrowsAsync<OptionsValidationException>(() => host.StartAsync(Token));
        Assert.Equal(typeof(TrustedForwardingOptions), error.OptionsType);
        Assert.Contains("ASPNETCORE_FORWARDEDHEADERS_ENABLED", Assert.Single(error.Failures));
    }

    private static WebApplicationFactory<Program> Trusted(ApiFactory factory, int limit = 1) =>
        factory.WithWebHostBuilder(builder =>
        {
            builder.UseSetting("ForwardedHeaders:Enabled", "true");
            builder.UseSetting("ForwardedHeaders:KnownProxies:0", Proxy);
            builder.UseSetting("ForwardedHeaders:KnownIPNetworks:0", "2001:db8:1::/64");
            builder.UseSetting("ForwardedHeaders:ForwardLimit", limit.ToString());
            builder.UseSetting("RateLimiting:Register:PermitLimit", "1");
            builder.UseSetting("HTTPS_PORT", "443");
        });

    private static Task<HttpContext> Send(TestServer server, string? peer, string forwarded,
        string path = "/health/live", string proto = "https") =>
        server.SendAsync(http =>
        {
            http.Connection.RemoteIpAddress = peer is null ? null : IPAddress.Parse(peer);
            http.Request.Scheme = "http";
            http.Request.Host = new HostString("localhost");
            http.Request.Path = path;
            http.Request.Headers["X-Forwarded-For"] = forwarded;
            http.Request.Headers["X-Forwarded-Proto"] = proto;
            http.Request.Headers["X-Forwarded-Host"] = "untrusted.example";
            http.Request.Headers["X-Forwarded-Prefix"] = "/untrusted";
            if (path.StartsWith("/api/", StringComparison.Ordinal))
            {
                http.Request.Method = "POST";
                http.Request.ContentType = "application/json";
                http.Request.ContentLength = 0;
            }
        }, Token);

    [Theory]
    [InlineData("192.0.2.11")]
    [InlineData("127.0.0.1")]
    [InlineData("::1")]
    [InlineData("2001:db8:2::1")]
    [InlineData(null)]
    public async Task UntrustedOrMissingPeerCannotChangeAddressOrBypassHttps(string? peer)
    {
        await using var factory = new ApiFactory();
        await using var host = Trusted(factory);
        var response = await Send(host.Server, peer, Client);
        Assert.Equal(peer, response.Connection.RemoteIpAddress?.ToString());
        Assert.Equal(307, response.Response.StatusCode);
        Assert.Equal("https://localhost/health/live", response.Response.Headers.Location.ToString());
    }

    [Theory]
    [InlineData(1, "2001:db8:1::1", "198.51.100.1, 192.0.2.10", Proxy)]
    [InlineData(2, "2001:db8:1::1", "198.51.100.1, 192.0.2.10", Client)]
    [InlineData(2, Proxy, "203.0.113.9, 198.51.100.1", Client)]
    [InlineData(1, "::ffff:192.0.2.10", "[2001:db8:2::1]:1234", "2001:db8:2::1")]
    public async Task OnlyTrustedHopsMayForwardAddressAndScheme(int limit, string peer, string chain, string expected)
    {
        await using var factory = new ApiFactory();
        await using var host = Trusted(factory, limit);
        var response = await Send(host.Server, peer, chain, proto: "https, https");
        Assert.Equal(expected, response.Connection.RemoteIpAddress?.ToString());
        Assert.Equal("localhost", response.Request.Host.Host);
        Assert.False(response.Request.PathBase.HasValue);
        Assert.Equal(200, response.Response.StatusCode);
    }

    [Fact]
    public async Task MalformedNearestHopCannotExposeAnEarlierAddress()
    {
        await using var factory = new ApiFactory();
        await using var host = Trusted(factory, 2);
        var response = await Send(host.Server, Proxy, "198.51.100.1, malformed");
        Assert.Equal(Proxy, response.Connection.RemoteIpAddress?.ToString());
    }

    [Fact]
    public async Task ForwardingIsOptInEvenForConfiguredNetworks()
    {
        await using var factory = new ApiFactory();
        await using var disabled = factory.WithWebHostBuilder(builder =>
            builder.UseSetting("ForwardedHeaders:KnownIPNetworks:0", "192.0.2.0/24"));
        var direct = await Send(disabled.Server, Proxy, Client);
        Assert.Equal(Proxy, direct.Connection.RemoteIpAddress?.ToString());
        Assert.Equal("http", direct.Request.Scheme);

        await using var enabled = disabled.WithWebHostBuilder(builder =>
            builder.UseSetting("ForwardedHeaders:Enabled", "true"));
        var forwarded = await Send(enabled.Server, Proxy, Client);
        Assert.Equal(Client, forwarded.Connection.RemoteIpAddress?.ToString());
        Assert.Equal("https", forwarded.Request.Scheme);
    }

    [Fact]
    public async Task ForwardedClientsHaveSeparateQuotasAndHealthChecksRemainAvailable()
    {
        await using var factory = new ApiFactory();
        await using var host = Trusted(factory);
        const string register = "/api/users/register";
        Assert.Equal(400, (await Send(host.Server, Proxy, Client, register)).Response.StatusCode);
        var blocked = await Send(host.Server, Proxy, "::ffff:198.51.100.1", register);
        Assert.Equal(429, blocked.Response.StatusCode);
        Assert.Contains("no-store", blocked.Response.Headers.CacheControl.ToString());
        Assert.NotEmpty(blocked.Response.Headers.RetryAfter.ToString());
        Assert.Equal(400, (await Send(host.Server, Proxy, "198.51.100.2", register)).Response.StatusCode);
        Assert.Equal(200, (await Send(host.Server, Proxy, Client)).Response.StatusCode);
        Assert.Equal(200, (await Send(host.Server, Proxy, Client, "/health/ready")).Response.StatusCode);
    }
}
