using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Modules.System.Identity.Web.Util;
using OpenIddict.Abstractions;
using OpenIddict.Core;
using OpenIddict.EntityFrameworkCore.Models;

namespace Modules.System.Identity.Infrastructure.Persistence;

/// <summary>
/// Extends only the configured first-party confidential BFF's exact redirect
/// registry with committed workspace registrations. All other clients and
/// explicit callbacks retain the stock OpenIddict validation. No client record,
/// secret, PKCE requirement, consent setting or grant is mutated.
/// </summary>
public sealed class TenantBffApplicationManager(
    IOpenIddictApplicationCache<OpenIddictEntityFrameworkCoreApplication> cache,
    ILogger<TenantBffApplicationManager> logger,
    IOptionsMonitor<OpenIddictCoreOptions> options,
    IOpenIddictApplicationStore<OpenIddictEntityFrameworkCoreApplication> store,
    IConfiguration configuration,
    TenantBffCallbackCatalog catalog)
    : OpenIddictApplicationManager<OpenIddictEntityFrameworkCoreApplication>(cache, logger, options, store)
{
    public override async ValueTask<bool> ValidateRedirectUriAsync(
        OpenIddictEntityFrameworkCoreApplication application, string uri, CancellationToken cancellationToken = default)
    {
        if (configuration.GetValue<bool>("Identity:Bff:Enabled") &&
            string.Equals(await GetClientIdAsync(application, cancellationToken),
                configuration["Identity:Bff:ClientId"]?.Trim(), StringComparison.Ordinal) &&
            await GetClientTypeAsync(application, cancellationToken) == OpenIddictConstants.ClientTypes.Confidential &&
            TenantBffCallbackCatalog.TryGetSlug(uri, configuration, out _))
        {
            // An inactive/unknown workspace must never be accepted even if an old
            // manually configured URI still exists in the client's static list.
            return await catalog.IsRegisteredAsync(uri, cancellationToken);
        }

        return await base.ValidateRedirectUriAsync(application, uri, cancellationToken);
    }
}
