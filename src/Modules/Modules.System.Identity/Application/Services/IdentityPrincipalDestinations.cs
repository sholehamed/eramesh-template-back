using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using OpenIddict.Abstractions;

namespace Modules.System.Identity.Application.Services;

/// <summary>
/// Applies the same minimal ID-token/access-token claim policy at both the
/// authorization and authorization-code exchange stages.
/// </summary>
public static class IdentityPrincipalDestinations
{
    public const string AccessSessionClaim = "session_version";

    // Access tokens are readable JWTs. Never publish the raw Identity stamp.
    internal static string Fingerprint(string stamp)
        => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(stamp)));

    public static void ApplyAccessSession(ClaimsPrincipal principal)
    {
        var stamp = principal.FindFirst("security_stamp")?.Value;
        principal.SetClaim(AccessSessionClaim,
            string.IsNullOrWhiteSpace(stamp) ? null : Fingerprint(stamp));
        principal.FindFirst(AccessSessionClaim)?.SetDestinations(
            OpenIddictConstants.Destinations.AccessToken);
    }

    public static void Apply(
        ClaimsPrincipal principal,
        IReadOnlyCollection<string> scopes)
    {
        ApplyAccessSession(principal);
        var profileRequested = scopes.Contains(OpenIddictConstants.Scopes.Profile);
        var emailRequested = scopes.Contains(OpenIddictConstants.Scopes.Email);

        foreach (var claim in principal.Claims)
        {
            switch (claim.Type)
            {
                case OpenIddictConstants.Claims.Subject:
                    claim.SetDestinations(
                        OpenIddictConstants.Destinations.AccessToken,
                        OpenIddictConstants.Destinations.IdentityToken);
                    break;

                case OpenIddictConstants.Claims.Username:
                    claim.SetDestinations(profileRequested
                        ? [OpenIddictConstants.Destinations.AccessToken, OpenIddictConstants.Destinations.IdentityToken]
                        : [OpenIddictConstants.Destinations.AccessToken]);
                    break;

                case OpenIddictConstants.Claims.Email:
                    claim.SetDestinations(emailRequested
                        ? [OpenIddictConstants.Destinations.AccessToken, OpenIddictConstants.Destinations.IdentityToken]
                        : [OpenIddictConstants.Destinations.AccessToken]);
                    break;

                case OpenIddictConstants.Claims.GivenName:
                case OpenIddictConstants.Claims.Picture:
                    claim.SetDestinations(profileRequested
                        ? [OpenIddictConstants.Destinations.AccessToken, OpenIddictConstants.Destinations.IdentityToken]
                        : [OpenIddictConstants.Destinations.AccessToken]);
                    break;

                case "auth_time":
                    claim.SetDestinations(OpenIddictConstants.Destinations.IdentityToken);
                    break;

                case OpenIddictConstants.Claims.Role:
                case "tenant_id":
                case "tenant":
                case "permission":
                case "permission_code":
                case "account_type":
                    claim.SetDestinations(OpenIddictConstants.Destinations.AccessToken);
                    break;
            }
        }
    }
}
