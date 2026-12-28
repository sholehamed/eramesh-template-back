using System.Data;
using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;
using Modules.System.Identity.Application.Abstractions;
using Modules.System.Identity.Domain.Entities;
using Modules.System.Identity.Infrastructure.Persistence.Contexts;
using Modules.System.Identity.Web.Endpoints;

namespace Modules.System.Identity.Web.Util;

public sealed class BusinessProfileValidationException(string message) : Exception(message);
public sealed class BusinessProfileConflictException : Exception;

public static class TenantBusinessProfileWriter
{
    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    public sealed record UpdateRequest(string? DisplayName, string? City, string? Address, string? Phone, string? ExpectedVersion);
    public sealed record Profile(Guid TenantId, string DisplayName, string City, string Address, string? Phone, string Version);

    public static Task<bool> CanWriteAsync(ITenantContext current, IdentityDbContext db, CancellationToken ct)
        => TenantWorkspacePermissionEvaluator.CanManageRegisteredOwnerActionAsync(current, db,
            TenantWorkspacePermissionCatalog.BusinessUpdate, "tenant.workspace.business.update", ct, requiredRead: null);

    private static Profile View(BusinessProfile p) => new(p.TenantId, p.DisplayName, p.City, p.Address, p.Phone,
        p.RowVersion is { Length: 8 } ? Convert.ToBase64String(p.RowVersion) : "");

    public static async Task<Profile?> ReadAsync(ITenantContext current, IdentityDbContext db, CancellationToken ct)
    {
        if (!await CanWriteAsync(current, db, ct)) throw new UnauthorizedAccessException();
        var profile = await db.BusinessProfiles.AsNoTracking()
            .SingleOrDefaultAsync(p => p.TenantId == current.ActiveTenantId!.Value, ct);
        return profile is null ? null : View(profile);
    }

    public static async Task<Profile?> UpdateAsync(ITenantContext current, IdentityDbContext db,
        UpdateRequest? request, CancellationToken ct)
    {
        if (!await CanWriteAsync(current, db, ct)) throw new UnauthorizedAccessException();
        var name = request?.DisplayName?.Trim() ?? "";
        var city = request?.City?.Trim() ?? "";
        var address = request?.Address?.Trim() ?? "";
        var phone = request?.Phone?.Trim() ?? "";
        if (name.Length is < 1 or > 120 || city.Length is < 1 or > 80 ||
            address.Length is < 1 or > 400 || phone.Length > 20 ||
            new[] { name, city, address, phone }.Any(s => s.Any(char.IsControl)))
            throw new BusinessProfileValidationException("Invalid business profile fields.");
        byte[] version;
        try { version = Convert.FromBase64String(request?.ExpectedVersion ?? ""); }
        catch (FormatException) { throw new BusinessProfileValidationException("Invalid profile version."); }
        if (version.Length != 8) throw new BusinessProfileValidationException("Invalid profile version.");

        return await db.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
        {
            await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);
            if (!await CanWriteAsync(current, db, ct)) throw new UnauthorizedAccessException();
            var tenant = current.ActiveTenantId!.Value;
            var profile = await db.BusinessProfiles.SingleOrDefaultAsync(p => p.TenantId == tenant, ct);
            if (profile is null) return (Profile?)null;
            await db.Entry(profile).ReloadAsync(ct);
            if (db.Entry(profile).State == EntityState.Detached || profile.TenantId != tenant) return null;
            if (profile.RowVersion is null || !profile.RowVersion.SequenceEqual(version))
                throw new BusinessProfileConflictException();
            profile.DisplayName = name;
            profile.City = city;
            profile.Address = address;
            profile.Phone = phone.Length == 0 ? null : phone;
            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
            return View(profile);
        });
    }
}
