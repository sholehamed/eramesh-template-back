using System.Net;
using Microsoft.AspNetCore.HttpOverrides;

namespace Server.Deployment;

/// <summary>Trust only the immediate, explicitly approved reverse proxy peer.</summary>
public static class ReverseProxyConfiguration
{
    public static ForwardedHeadersOptions Read(IConfiguration configuration)
    {
        // The ASP.NET Core convenience switch may install a separate middleware
        // that accepts headers from arbitrary peers. Never combine it with this policy.
        if (IsEnabled(configuration["FORWARDEDHEADERS_ENABLED"]) ||
            IsEnabled(configuration["ASPNETCORE_FORWARDEDHEADERS_ENABLED"]) ||
            IsEnabled(Environment.GetEnvironmentVariable("ASPNETCORE_FORWARDEDHEADERS_ENABLED")))
            throw new InvalidOperationException(
                "Disable ASPNETCORE_FORWARDEDHEADERS_ENABLED; use ReverseProxy:KnownProxies.");

        var options = new ForwardedHeadersOptions
        {
            ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto,
            ForwardLimit = 1
        };
        // Preserve the framework's loopback defaults for local deployments.
        // Never clear both trust lists or accept X-Forwarded-Host/Prefix.
        var proxies = configuration.GetSection("ReverseProxy:KnownProxies");
        if (proxies.Value is not null)
            throw InvalidProxyConfiguration();

        foreach (var entry in proxies.GetChildren())
        {
            if (!IPAddress.TryParse(entry.Value, out var address) ||
                address.Equals(IPAddress.Any) || address.Equals(IPAddress.IPv6Any) ||
                (address.IsIPv4MappedToIPv6 && address.MapToIPv4().Equals(IPAddress.Any)))
                throw InvalidProxyConfiguration();

            if (!options.KnownProxies.Contains(address))
                options.KnownProxies.Add(address);
        }

        return options;
    }

    private static bool IsEnabled(string? value) =>
        string.Equals(value, "true", StringComparison.OrdinalIgnoreCase);

    private static InvalidOperationException InvalidProxyConfiguration() =>
        new("ReverseProxy:KnownProxies must be an array of exact, non-wildcard IP addresses.");
}
