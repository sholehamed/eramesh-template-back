using Infrastructure.Shared.Persistence;
using Infrastructure.Shared.Persistence.Interceptors;
using Modules.System.Identity.Infrastructure.Persistence.Interceptors;
using Modules.System.Identity.Web.Util;
using Microsoft.EntityFrameworkCore;
using Modules.System.Identity.Application.Features.Dashboard;
using Modules.System.Identity.Domain.Entities;
using Modules.System.Identity.Infrastructure.Persistence.Contexts;
using Modules.System.Identity.Infrastructure.Persistence;
using Modules.System.Identity.Migrations.PostgreSql;
using Xunit;

namespace Foundation.Database.Tests;

public sealed partial class ProviderContractTests
{
    [Fact]
    public async Task Dashboard_registration_days_cover_midnight_and_empty_days()
    {
        var database = CreateDisposableDatabase();
        var options = new DbContextOptionsBuilder<IdentityDbContext>();
        database.ConfigureContext(options, "Identity", typeof(IdentityDbContext), typeof(IdentityPostgreSqlContextFactory).Assembly.FullName);
        options.UseOpenIddict();
        var tenantContext = new TenantContext();
        await using var db = new IdentityDbContext(options.Options, tenantContext);
        try
        {
            await db.Database.MigrateAsync();
            var now = new DateTime(2026, 12, 30, 21, 0, 0, DateTimeKind.Utc);
            var midnight = now.AddMinutes(-30);
            var times = new[] { midnight.AddDays(-90), midnight.AddDays(-89),
                midnight.AddMinutes(-1), midnight, now, now.AddMinutes(1) };
            for (var i = 0; i < times.Length; i++)
                db.Tenants.Add(new Tenant { Name = $"Trend {i}", Slug = $"trend-{i}", CreatedAt = times[i] });
            await db.SaveChangesAsync();
            var days = await SuperDashboardQueryHandler.RegistrationDaysAsync(
                db.Tenants.Where(t => t.Slug.StartsWith("trend-")).Select(t => t.CreatedAt), now, default);
            Assert.Equal(90, days.Length);
            Assert.Equal(1, days[0].Count);
            Assert.Equal(0, days[1].Count);
            Assert.Equal(1, days[^2].Count);
            Assert.Equal(new TenantRegistrationDay(new DateOnly(2026, 12, 31), 2), days[^1]);
            Assert.Equal(4, days.Sum(d => d.Count));

            var dashboard = await new SuperDashboardQueryHandler(db)
                .Handle(new SuperDashboardQuery(), default);
            Assert.Equal(90, dashboard.UserRegistrations.Count);
            Assert.Equal(90, dashboard.SettledOrdersByDay.Count);
            Assert.Equal(dashboard.TenantRegistrations.Select(d => d.Day),
                dashboard.SettledOrdersByDay.Select(d => d.Day));
        }
        finally
        {
            db.ChangeTracker.Clear();
            await db.Database.EnsureDeletedAsync();
        }
    }
}
