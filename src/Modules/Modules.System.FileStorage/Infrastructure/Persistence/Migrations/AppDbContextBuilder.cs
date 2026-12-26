using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;
using Microsoft.Extensions.Configuration;
using Infrastructure.Shared.Persistence;
using Modules.System.FileStorage.Infrastructure.Persistence.Contexts;

namespace Modules.System.FileStorage.Infrastructure.Persistence.Migrations
{
    internal class AppDbContextBuilder : IDesignTimeDbContextFactory<AppDbContext>
    {
        public AppDbContext CreateDbContext(string[] args)
        {
            var configuration = new ConfigurationBuilder().AddEnvironmentVariables().Build();
            var database = DatabaseConfiguration.Read(configuration);
            var opt = new DbContextOptionsBuilder<AppDbContext>();
            database.ConfigureContext(opt, "mediastorage", typeof(AppDbContext));
            return new AppDbContext(opt.Options);
        }
    }
}
