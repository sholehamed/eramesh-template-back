using Infrastructure.Shared.Persistence.Contexts;
using Infrastructure.Shared.Persistence.Configurations;
using Microsoft.EntityFrameworkCore;
using Modules.System.FileStorage.Domain.Entities;
using System.Reflection;

namespace Modules.System.FileStorage.Infrastructure.Persistence.Contexts
{
    public class AppDbContext : BaseDbContext
    {
        public DbSet<Media> Media => Set<Media>();
        public DbSet<MediaBinary> MediaBinaries => Set<MediaBinary>();

        public AppDbContext(DbContextOptions<AppDbContext> options) : base(options)
        {
           
        }

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            var assembly = Assembly.GetExecutingAssembly();
            modelBuilder.ApplyConfigurationsFromAssembly(assembly);
            base.OnModelCreating(modelBuilder);
            if (Database.IsNpgsql())
            {
                // SQL Server keeps its existing varbinary and rowversion model.
                modelBuilder.Entity<MediaBinary>().Property(x => x.Data).HasColumnType("bytea");
                PostgreSqlRowVersion.Configure(modelBuilder.Entity<Media>());
                PostgreSqlRowVersion.Configure(modelBuilder.Entity<MediaBinary>());
            }
        }
    }
}
