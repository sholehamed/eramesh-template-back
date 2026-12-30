using Application.Shared.Abstractions.Messaging;
using Microsoft.EntityFrameworkCore;
using Modules.System.Identity.Application.Abstractions;
using Modules.System.Identity.Domain.Entities;
using Modules.System.Identity.Infrastructure.Persistence;

namespace Modules.System.Identity.Application.Features.Dashboard;

/// <summary>
/// Platform overview for an authorized SystemAdministrator. Tenant totals
/// exclude the platform's Master Tenant; no tenant-specific membership data
/// or financial/subscription assumptions are inferred.
/// </summary>
public sealed class SuperDashboardQuery : IQuery<SuperDashboardDto>;

public sealed record RecentTenantDto(
    Guid Id,
    string Name,
    string Slug,
    bool IsActive,
    DateTime CreatedAt);

public sealed record TenantRegistrationDay(DateOnly Day, int Count);

public sealed record SuperDashboardDto
{
    public IReadOnlyList<TenantRegistrationDay> TenantRegistrations { get; init; } = [];
    public IReadOnlyList<TenantRegistrationDay> UserRegistrations { get; init; } = [];
    public IReadOnlyList<TenantRegistrationDay> SettledOrdersByDay { get; init; } = [];
    public int TotalTenants { get; init; }
    public int ActiveTenants { get; init; }
    public int InactiveTenants { get; init; }
    public int TotalUsers { get; init; }
    public int ActiveUsers { get; init; }
    public int SystemUsers { get; init; }
    public int TenantUsers { get; init; }
    public int TotalRoles { get; init; }
    public int TotalPermissions { get; init; }
    public int TotalGroups { get; init; }
    public int TotalModules { get; init; }
    /// <summary>Source data counts only; NOT a paid entitlement or banking receipt.</summary>
    public int PublishedPlanVersions { get; init; }
    public int PendingPlanOrders { get; init; }
    public int SettledPlanOrders { get; init; }
    public int ActiveSubscriptionPeriods { get; init; }
    public IReadOnlyList<RecentTenantDto> RecentTenants { get; init; } = [];
}

public sealed class SuperDashboardQueryHandler(IIdentityDbContext db)
    : IQueryHandler<SuperDashboardQuery, SuperDashboardDto>
{
    public async Task<SuperDashboardDto> Handle(
        SuperDashboardQuery request, CancellationToken cancellationToken)
    {
        // This handler is exposed ONLY behind the live SystemAdministrator
        // policy. Normal tenant endpoints must never run cross-tenant queries.
        var tenants = db.Tenants.AsNoTracking()
            .Where(x => x.Id != DefaultSeedData.MasterTenant.Id);
        var users = db.Users.AsNoTracking();
        var roles = db.Roles.IgnoreQueryFilters(["tenant"]).AsNoTracking();

        var totalTenants = await tenants.CountAsync(cancellationToken);
        var activeTenants = await tenants.CountAsync(x => x.IsActive, cancellationToken);
        // The SystemAdministrator policy is the sole caller of this
        // cross-Tenant summary. The ordinary Tenant query filters must not
        // make an operator's commercial overview incomplete.
        var nonMasterOrders = db.TenantPlanOrders.AsNoTracking()
            .IgnoreQueryFilters(["tenant"])
            .Where(x => x.TenantId != DefaultSeedData.MasterTenant.Id);
        var nonMasterPeriods = db.TenantSubscriptions.AsNoTracking()
            .IgnoreQueryFilters(["tenant"])
            .Where(x => x.TenantId != DefaultSeedData.MasterTenant.Id);
        var nowUtc = DateTime.UtcNow;

        var registrations = await RegistrationDaysAsync(tenants.Select(t => t.CreatedAt), nowUtc, cancellationToken);

        return new SuperDashboardDto
        {
            TenantRegistrations = registrations,
            UserRegistrations = await RegistrationDaysAsync(users.Select(u => u.CreatedAt), nowUtc, cancellationToken),
            // Count settlement events, including manual/code settlements. Never infer cash revenue.
            SettledOrdersByDay = await RegistrationDaysAsync(nonMasterOrders
                .Where(o => o.Status == "Settled")
                .Select(o => (DateTime?)o.SettledAtUtc)
                .Where(t => t.HasValue)
                .Select(t => t!.Value), nowUtc, cancellationToken),
            TotalTenants = totalTenants,
            ActiveTenants = activeTenants,
            InactiveTenants = totalTenants - activeTenants,
            TotalUsers = await users.CountAsync(cancellationToken),
            ActiveUsers = await users.CountAsync(x => x.IsActive, cancellationToken),
            SystemUsers = await users.CountAsync(x => x.UserType == UserType.System, cancellationToken),
            TenantUsers = await users.CountAsync(x => x.UserType == UserType.Tenant, cancellationToken),
            TotalRoles = await roles.CountAsync(cancellationToken),
            TotalPermissions = await db.Permissions.AsNoTracking().CountAsync(cancellationToken),
            TotalGroups = await db.Groups.AsNoTracking().CountAsync(cancellationToken),
            TotalModules = await db.Modules.AsNoTracking().CountAsync(cancellationToken),
            PublishedPlanVersions = await db.CatalogPlanVersions.AsNoTracking()
                .CountAsync(x => x.Status == "Published", cancellationToken),
            PendingPlanOrders = await nonMasterOrders
                .CountAsync(x => x.Status == "Pending", cancellationToken),
            SettledPlanOrders = await nonMasterOrders
                .CountAsync(x => x.Status == "Settled", cancellationToken),
            // "Active" here describes the recorded subscription period
            // state, not effective Permission or a commercial Module license.
            ActiveSubscriptionPeriods = await nonMasterPeriods
                .CountAsync(x => x.Status == "Active" &&
                    x.StartsAtUtc <= nowUtc && x.EndsAtUtc > nowUtc,
                    cancellationToken),
            RecentTenants = await tenants
                .OrderByDescending(x => x.CreatedAt)
                .ThenByDescending(x => x.Id)
                .Select(x => new RecentTenantDto(x.Id, x.Name, x.Slug, x.IsActive, x.CreatedAt))
                .Take(6)
                .ToListAsync(cancellationToken),
        };
    }

    // The rolling window uses Tehran civil days (UTC+03:30 since 2023).
    public static async Task<TenantRegistrationDay[]> RegistrationDaysAsync(
        IQueryable<DateTime> timestamps, DateTime nowUtc, CancellationToken cancellationToken)
    {
        const int offsetMinutes = 210;
        const int days = 90;
        var start = nowUtc.AddMinutes(offsetMinutes).Date.AddDays(1 - days);
        var fromUtc = start.AddMinutes(-offsetMinutes);
        var buckets = await timestamps
            .Where(t => t >= fromUtc && t <= nowUtc)
            .GroupBy(t => t.AddMinutes(offsetMinutes).Date)
            .Select(g => new { Day = g.Key, Count = g.Count() })
            .ToListAsync(cancellationToken);
        var counts = buckets.ToDictionary(row => DateOnly.FromDateTime(row.Day), row => row.Count);
        return Enumerable.Range(0, days)
            .Select(i => DateOnly.FromDateTime(start.AddDays(i)))
            .Select(day => new TenantRegistrationDay(day, counts.GetValueOrDefault(day)))
            .ToArray();
    }
}
