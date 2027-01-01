using Modules.System.Bff;
using Modules.System.Identity.Web.Util;

namespace Server.Bff;

public sealed class IdentityBffTenantCallbackCatalog(TenantBffCallbackCatalog catalog)
    : IBffTenantCallbackCatalog
{
    public Task<bool> IsRegisteredAsync(string callback, CancellationToken ct)
        => catalog.IsRegisteredAsync(callback, ct);
}
