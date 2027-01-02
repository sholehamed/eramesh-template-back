using Web.Shared.Util;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Server.Deployment;
using Infrastructure.Shared.Persistence;
using Modules.System.FileStorage;
using Modules.System.FileStorage.Infrastructure.Jobs;
using Modules.System.Bff;
using Server.Bff;
using Server.Media;
using Server.Contact;
using Modules.System.FileStorage.Application.Abstraction.Interfaces;
using Modules.System.Identity.Application.Abstractions;
using Modules.System.Observability;
using Modules.System.Identity;
using Modules.System.Identity.Migrations.PostgreSql;
using Modules.System.FileStorage.Migrations.PostgreSql;
using Scalar.AspNetCore;
using Scalar.ClientGeneration;

namespace Server
{
    public static class DependencyInjections
    {
        public static void RegisterServices(this WebApplicationBuilder builder)
        {
            // Validate route contract before registering services or initializing storage.
            _ = ApiRoutePrefix.Resolve(builder.Configuration);
            builder.Services.AddSingleton(ReverseProxyConfiguration.Read(builder.Configuration));
            var product = ProductConfiguration.Read(builder.Configuration, builder.Environment.IsDevelopment());
            // Normalize an explicitly supplied legacy domain for all existing consumers.
            // Never enable a missing host policy from presentation-only dev defaults.
            if (builder.Configuration["Tenant:WorkspaceBaseDomain"] is not null)
                builder.Configuration["Tenant:WorkspaceBaseDomain"] = product.WorkspaceBaseDomain;
            builder.Services.AddSingleton(product);
            // Both providers are composed below. Deployed hosts start only
            // after read-only migration/seed/job/session checks.
            var contactDatabase = DatabaseConfiguration.Read(builder.Configuration);
            builder.Services.AddSingleton<IContactInboxReader>(new ContactInboxReader(contactDatabase));
            if (builder.Configuration.GetValue<bool>("Contact:Enabled"))
            {
                if (string.IsNullOrWhiteSpace(builder.Configuration["Tenant:WorkspaceBaseDomain"]))
                    throw new InvalidOperationException("Contact requires an explicit platform domain.");
                builder.Services.AddSingleton(_ => new ContactIntake(product.WorkspaceBaseDomain,
                    new ContactInboxWriter(contactDatabase).StoreAsync));
            }

            // FR-18B: isolated, opt-in telemetry; no Identity or Tenant DB writes.
            builder.Services.AddFoundationObservability(builder.Configuration, builder.Environment);
            builder.Services.AddOpenApi();
            builder.Services.AddHealthChecks()
                .AddCheck<DeploymentReadinessHealthCheck>("deployment-storage",
                    failureStatus: HealthStatus.Unhealthy, tags: ["ready"],
                    timeout: TimeSpan.FromSeconds(5));
            builder.Services.AddAntiforgery();
            builder.Services.AddMediaStorage(builder.Configuration,
                typeof(MediaPostgreSqlContextFactory).Assembly.FullName,
                prepareSchema: builder.Environment.IsDevelopment());
            builder.Services.AddIdentityModule(builder.Configuration, builder.Environment,
                typeof(IdentityPostgreSqlContextFactory).Assembly.FullName);
            builder.Services.AddScoped<IMediaOwnerContext, IdentityMediaOwnerContext>();
            builder.Services.AddScoped<IUserAvatarMediaReader, IdentityUserAvatarMediaReader>();
            builder.Services.AddScoped<ISystemSelfAvatarReader, IdentityUserAvatarMediaReader>();
            builder.Services.AddScoped<IUserAvatarMediaWriter, IdentityUserAvatarMediaWriter>();
            builder.Services.AddScoped<ISystemSelfAvatarWriter, IdentityUserAvatarMediaWriter>();
            builder.Services.AddSingleton<AvatarUploadLimiter>();
            builder.Services.AddScoped<IUserAvatarUploadAdmission, IdentityAvatarUploadAdmission>();
            builder.Services.AddScoped<AvatarRetentionCleanup>();
            builder.Services.AddScoped<AvatarRetentionCheckpoint>();
            builder.Services.AddScoped<AvatarRetentionJob>();
            builder.Services.AddConfiguredBffAtomicTicketStore(builder.Configuration);
            builder.Services.AddBffAuthentication(builder.Configuration, builder.Environment);
            if (builder.Configuration.GetValue<bool>("Identity:Bff:Enabled"))
                builder.Services.AddBffIdentitySessionValidation();
            builder.Services.AddScalarClientGeneration();

            // Salon Modules


            var explicitOrigins = new HashSet<string>(
                (builder.Configuration["Cors"] ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries),
                StringComparer.OrdinalIgnoreCase);
            var workspaceDomain = product.WorkspaceBaseDomain;
            builder.Services.AddCors(options =>
            {
                options.AddPolicy("Cors", policy =>
                {
                    policy
                        .SetIsOriginAllowed(origin =>
                        {
                            if (explicitOrigins.Contains(origin)) return true;
                            // Dev Angular subdomains (e.g. salon.shinera.localhost:4200)
                            // must reach the local backend HTTPS port. In production
                            // use same-origin /api proxy; never wildcard arbitrary origins.
                            if (!builder.Environment.IsDevelopment() ||
                                !Uri.TryCreate(origin, UriKind.Absolute, out var uri) ||
                                (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
                                return false;
                            var host = uri.Host.ToLowerInvariant();
                            var suffix = "." + workspaceDomain;
                            var slug = host.EndsWith(suffix, StringComparison.Ordinal)
                                ? host[..^suffix.Length]
                                : "";
                            return host == workspaceDomain ||
                                (slug.Length > 0 && !slug.Contains('.') &&
                                 slug.All(c => char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c) || c == '-'));
                        })
                        .AllowAnyHeader()
                        .AllowAnyMethod();
                });
            });
        }
        public static void MapContactEndpoints(WebApplication app)
        {
            if (app.Services.GetService<ContactIntake>() is { } intake)
                app.MapPost("/api/public/contact", (Func<HttpContext, Task<IResult>>)intake.SubmitAsync)
                    .AllowAnonymous().WithName("SubmitPublicContact")
                    .Accepts<ContactSubmission>("application/json")
                    .Produces(204).Produces(400).Produces(403).Produces(413)
                    .Produces(415).Produces(429).Produces(503);
            app.MapGet("/api/public/contact/available", (HttpContext http) =>
            {
                http.Response.Headers.CacheControl = "no-store";
                return TypedResults.Ok(http.RequestServices.GetService<ContactIntake>()?.Available(http.Request) == true);
            }).AllowAnonymous().WithName("PublicContactAvailability");
        }

        public static void RegisterApps(this WebApplication app, IConfiguration configuration)
        {
            app.UseForwardedHeaders(app.Services.GetRequiredService<ForwardedHeadersOptions>());

            // Runs around the existing HTTP pipeline: correlation only.
            // Does not change authentication, authorization or CSRF order.
            app.UseFoundationTelemetry();

            app.UseCors("Cors");
            app.UseMediaStorage(configuration);

            // FR-12G: exact Tenant workspace Cookie bridge remains off by
            // default. Production requires a separate explicit pilot approval,
            // not a change of environment or a fallback to native bearer auth.
            if (configuration.GetValue<bool>("Identity:Bff:TenantWorkspaceCookieBridge:Enabled"))
            {
                if (!configuration.GetValue<bool>("Identity:Bff:Enabled"))
                    throw new InvalidOperationException(
                        "Tenant workspace BFF Cookie bridge requires an enabled BFF.");

                if (app.Environment.IsProduction() &&
                    !configuration.GetValue<bool>("Identity:Bff:TenantWorkspaceCookieBridge:AllowProductionPilot"))
                    throw new InvalidOperationException(
                        "Tenant workspace BFF Cookie bridge requires explicit Production pilot approval.");

                // Production BFF registration and startup already require
                // the reviewed relational atomic store, certificates, keyring
                // and schema; neither this switch nor the bridge bypass them.
                app.UseMiddleware<BffTenantWorkspaceCookieBridgeMiddleware>();
            }

            app.UseIdentityModule(configuration);
            if (!app.Environment.IsDevelopment())
                BffStorageSchema.VerifyConfiguredAsync(configuration).GetAwaiter().GetResult();
            // Registration is an explicit opt-in after storage/startup checks.
            AvatarRetentionJob.RegisterIfEnabled(app.Services, configuration);
            MediaObjectOrphanJob.RegisterIfEnabled(app.Services, configuration);
            app.MapBffEndpoints(configuration);
            app.MapProductConfiguration();
            TenantBrandEndpoints.Map(app);
            MapContactEndpoints(app);
            // Operational probes are deliberately outside the product API/permission
            // registry. Expose only status; use the internal container HTTP port.
            app.MapHealthChecks("/health/live", new HealthCheckOptions
            {
                Predicate = _ => false,
                AllowCachingResponses = false
            }).AllowAnonymous().ExcludeFromDescription();
            app.MapHealthChecks("/health/ready", new HealthCheckOptions
            {
                Predicate = check => check.Tags.Contains("ready"),
                AllowCachingResponses = false
            }).AllowAnonymous().ExcludeFromDescription();

            // Salon Modules
          

            app.UseAntiforgery();
            if (app.Environment.IsDevelopment())
            {
                app.MapOpenApi();
                app.MapScalarClientGenerationAssets();
                app.MapScalarWithClientGeneration("apis");
            }

        }
    }
}
