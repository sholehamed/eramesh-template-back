using Microsoft.Extensions.Configuration;

namespace Web.Shared.Util;

/// <summary>
/// Canonical host route prefix for all system, tenant and public API endpoints.
/// OpenIddict and the browser already use /api; divergent prefixes silently
/// split the API and authentication surface.
/// </summary>
public static class ApiRoutePrefix
{
    public const string Canonical = "api/";

    public static string Resolve(IConfiguration configuration)
    {
        var configured = configuration["BackendPrefix"];
        return configured switch
        {
            null or "api" or "api/" or "/api" or "/api/" => Canonical,
            _ => throw new InvalidOperationException(
                "BackendPrefix must be api/ (the same-origin API contract).")
        };
    }
}
