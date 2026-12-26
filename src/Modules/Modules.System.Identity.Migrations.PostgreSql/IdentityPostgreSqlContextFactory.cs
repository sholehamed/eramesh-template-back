using Infrastructure.Shared.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;
using Microsoft.Extensions.Configuration;
using Modules.System.Identity.Infrastructure.Persistence.Contexts;

namespace Modules.System.Identity.Migrations.PostgreSql;

public sealed class IdentityPostgreSqlContextFactory : IDesignTimeDbContextFactory<IdentityDbContext>
{
    public IdentityDbContext CreateDbContext(string[] args)
    {
        var configuration = new ConfigurationBuilder().AddEnvironmentVariables().Build();
        var database = DatabaseConfiguration.Read(configuration);
        if (database.Provider != DatabaseProvider.PostgreSql)
            throw new InvalidOperationException("Set Database__Provider=PostgreSql for this migrations assembly.");
        var options = new DbContextOptionsBuilder<IdentityDbContext>();
        database.ConfigureContext(options, "Identity", typeof(IdentityDbContext), typeof(IdentityPostgreSqlContextFactory).Assembly.FullName);
        options.UseOpenIddict();
        return new IdentityDbContext(options.Options, new TenantContext());
    }
}
