using Modules.System.Identity.Application.Services;
using OpenIddict.Abstractions;
using OpenIddict.Validation;

namespace Modules.System.Identity.Web.Util;

/// <summary>
/// Runs after OpenIddict's cryptographic validation; no stale native access
/// token may become an authenticated API principal after a session epoch change.
/// </summary>
public sealed class NativeAccessSessionValidationHandler(IdentitySessionValidator sessions)
    : IOpenIddictValidationHandler<OpenIddictValidationEvents.ValidateTokenContext>
{
    public async ValueTask HandleAsync(OpenIddictValidationEvents.ValidateTokenContext context)
    {
        if (context.Principal is null ||
            !await sessions.IsAccessTokenCurrentAsync(context.Principal, context.CancellationToken))
        {
            context.Reject(error: OpenIddictConstants.Errors.InvalidToken,
                description: "The session is no longer valid.");
        }
    }
}
