using Infrastructure.Shared.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;
using Microsoft.Extensions.Configuration;
using Modules.System.FileStorage.Infrastructure.Persistence.Contexts;

namespace Modules.System.FileStorage.Migrations.PostgreSql;

/// <summary>EF tooling only; never start the Web host or use the SQL Server migration assembly.</summary>
public sealed class MediaPostgreSqlContextFactory : IDesignTimeDbContextFactory<AppDbContext>
{
    public AppDbContext CreateDbContext(string[] args)
    {
        var configuration = new ConfigurationBuilder().AddEnvironmentVariables().Build();
        var database = DatabaseConfiguration.Read(configuration);
        if (database.Provider != DatabaseProvider.PostgreSql)
            throw new InvalidOperationException("Set Database__Provider=PostgreSql for this migrations assembly.");

        var options = new DbContextOptionsBuilder<AppDbContext>();
        database.ConfigureContext(options, "mediastorage", typeof(AppDbContext), typeof(MediaPostgreSqlContextFactory).Assembly.FullName);
        return new AppDbContext(options.Options);
    }
}
