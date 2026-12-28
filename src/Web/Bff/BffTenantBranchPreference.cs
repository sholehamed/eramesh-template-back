using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Modules.System.Identity.Web.Util;

namespace Server.Bff;

/// <summary>Protected host-only selection hint, tied to the verified opaque BFF ticket.
/// This is not a second auth session; every read and selection re-evaluates live eligibility.</summary>
public sealed class BffTenantBranchPreference(
    HttpContext context, IDataProtectionProvider protection, Guid actor, Guid tenant, string binding)
    : ITenantBranchPreference
{
    public const string CookieName = "__Host-Foundation.BranchPreference";
    private readonly IDataProtector _protector = protection.CreateProtector("Foundation", "Bff", "BranchPreference", "v1");
    private sealed record Payload(Guid Actor, Guid Tenant, string Binding, string Host, Guid Branch);
    private static CookieOptions Options() => new()
    {
        Path = "/", Secure = true, HttpOnly = true, SameSite = SameSiteMode.Lax, IsEssential = true
    };
    public Guid? Read()
    {
        if (!context.Request.Cookies.TryGetValue(CookieName, out var value) || value.Length > 2048) return null;
        try
        {
            var payload = JsonSerializer.Deserialize<Payload>(_protector.Unprotect(value));
            return payload is not null && payload.Actor == actor && payload.Tenant == tenant &&
                payload.Binding == binding && payload.Host == context.Request.Host.Value &&
                payload.Branch != Guid.Empty ? payload.Branch : null;
        }
        catch (CryptographicException) { return null; }
        catch (JsonException) { return null; }
        catch (FormatException) { return null; }
    }
    public void Write(Guid? branchId)
    {
        if (branchId is null || branchId == Guid.Empty)
        {
            context.Response.Cookies.Delete(CookieName, Options());
            return;
        }
        var payload = new Payload(actor, tenant, binding, context.Request.Host.Value, branchId.Value);
        context.Response.Cookies.Append(CookieName, _protector.Protect(JsonSerializer.Serialize(payload)), Options());
    }
}
