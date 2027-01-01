using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace Modules.System.Bff;

/// <summary>Host-owned exact registration lookup. The BFF module has no Identity DB dependency.</summary>
public interface IBffTenantCallbackCatalog
{
    Task<bool> IsRegisteredAsync(string callback, CancellationToken ct);
}

internal static class BffCallbackAuthorization
{
    internal static async Task<bool> IsRegisteredAsync(
        HttpContext context, BffOidcSettings settings, string? callback)
    {
        if (string.IsNullOrEmpty(callback))
            return false;

        // Only the actual current request origin can be dynamically registered.
        // The host adapter performs an exact active tenant registry lookup.
        var actual = Microsoft.AspNetCore.Http.Extensions.UriHelper.BuildAbsolute(
            context.Request.Scheme, context.Request.Host, context.Request.PathBase,
            BffDefaults.CallbackPath);
        if (!string.Equals(callback, actual, StringComparison.Ordinal))
            return false;

        if (settings.IsRegisteredRedirectUri(callback))
            return true;

        if (!BffHostContextResolver.TryResolve(context.Request.Host.Host, settings, out var host) ||
            host.LoginContext != "tenant")
            return false;

        var catalog = context.RequestServices.GetService<IBffTenantCallbackCatalog>();
        return catalog is not null &&
            await catalog.IsRegisteredAsync(callback, context.RequestAborted);
    }
}
