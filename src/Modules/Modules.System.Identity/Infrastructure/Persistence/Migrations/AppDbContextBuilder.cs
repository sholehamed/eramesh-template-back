using Microsoft.EntityFrameworkCore.Design;
using Microsoft.Extensions.Configuration;
using Infrastructure.Shared.Persistence;
using Modules.System.Identity.Infrastructure.Persistence.Contexts;

namespace Modules.System.Identity.Infrastructure.Persistence.Migrations
{
    internal class AppDbContextBuilder : IDesignTimeDbContextFactory<IdentityDbContext>
    {
        public IdentityDbContext CreateDbContext(string[] args)
        {
            var configuration = new ConfigurationBuilder().AddEnvironmentVariables().Build();
            var database = DatabaseConfiguration.Read(configuration);
            var opt = new DbContextOptionsBuilder<IdentityDbContext>();
            database.ConfigureContext(opt, "Identity", typeof(IdentityDbContext));
            opt.UseOpenIddict();
            return new IdentityDbContext(opt.Options, new TenantContext());
        }
    }
}
