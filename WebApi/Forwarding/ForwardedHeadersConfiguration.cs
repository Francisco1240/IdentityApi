using System.Net;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.Extensions.Options;

namespace WebApi.Forwarding;

public static class ForwardedHeadersConfiguration
{
    public static void AddTrustedForwarding(this IServiceCollection services)
    {
        services.AddOptions<TrustedForwardingOptions>()
            .BindConfiguration("ForwardedHeaders", binder => binder.ErrorOnUnknownConfiguration = true)
            .Validate(settings => settings.IsValid(), "Invalid forwarded header trust settings.")
            .Validate<IConfiguration>((_, config) =>
                !string.Equals(config["ForwardedHeaders_Enabled"], "true", StringComparison.OrdinalIgnoreCase),
                "Disable ASPNETCORE_FORWARDEDHEADERS_ENABLED and configure ForwardedHeaders explicitly.")
            .ValidateOnStart();

        services.AddOptions<ForwardedHeadersOptions>()
            .Configure<IOptions<TrustedForwardingOptions>>((options, settings) =>
            {
                var trust = settings.Value;
                options.ForwardedHeaders = ForwardedHeaders.None;
                if (!trust.Enabled)
                    return;

                options.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
                options.ForwardLimit = trust.ForwardLimit;
                options.KnownProxies.Clear();
                options.KnownIPNetworks.Clear();
                foreach (var address in trust.KnownProxies)
                    options.KnownProxies.Add(IPAddress.Parse(address));
                foreach (var network in trust.KnownIPNetworks)
                    options.KnownIPNetworks.Add(System.Net.IPNetwork.Parse(network));
            });
    }

    public static void UseTrustedForwarding(this WebApplication app)
    {
        if (app.Services.GetRequiredService<IOptions<TrustedForwardingOptions>>().Value.Enabled)
        {
            // Without a transport peer the native middleware cannot check the first hop.
            app.UseWhen(http => http.Connection.RemoteIpAddress is not null,
                branch => branch.UseForwardedHeaders());
        }
    }
}
