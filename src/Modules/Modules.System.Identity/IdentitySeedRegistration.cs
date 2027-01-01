using Application.Shared;
using Infrastructure.Shared;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Modules.System.Identity.Application.Abstractions;
using Modules.System.Identity.Application.Mapping;
using Modules.System.Identity.Domain.Entities;
using Modules.System.Identity.Infrastructure.Persistence;
using Modules.System.Identity.Infrastructure.Persistence.Contexts;
using Modules.System.Identity.Infrastructure.Persistence.Interceptors;
using Modules.System.Identity.Web.Util;
using OpenIddict.EntityFrameworkCore.Models;

namespace Modules.System.Identity;

/// <summary>Shared persistence/seed composition, without HTTP authentication or token signing.</summary>
public static class IdentitySeedRegistration
{
    public static IServiceCollection AddIdentitySeedServices(this IServiceCollection services,
        IConfiguration configuration, string? postgreSqlMigrationsAssembly = null)
    {
        services.AddSingleton<IPasswordHasher<User>, PasswordHasher<User>>();
        services.AddScoped<ITenantContext, TenantContext>();
        services.AddScoped<TrustedTenantWriteScope>();
        services.AddScoped<TenantSaveChangesInterceptor>();
        services.AddBaseInfrastructureServices<IdentityDbContext>(configuration, "Identity", (sp, options) =>
        {
            options.AddInterceptors(sp.GetRequiredService<TenantSaveChangesInterceptor>());
            options.UseOpenIddict();
        }, postgreSqlMigrationsAssembly);
        services.AddScoped<IIdentityDbContext>(sp => sp.GetRequiredService<IdentityDbContext>());
        services.AddCustomCqrs<AppMappingProfile>(typeof(IdentityDbContext).Assembly);
        services.AddScoped<TenantBffCallbackCatalog>();
        services.AddOpenIddict().AddCore(options =>
        {
            options.UseEntityFrameworkCore().UseDbContext<IdentityDbContext>();
            if (configuration.GetValue<bool>("Identity:Bff:Enabled"))
                options.ReplaceApplicationManager<OpenIddictEntityFrameworkCoreApplication, TenantBffApplicationManager>();
        });
        services.AddScoped<DefaultIdentitySeedContributor>();
        services.AddScoped<ISeedContributor>(sp => sp.GetRequiredService<DefaultIdentitySeedContributor>());
        return services;
    }
}
