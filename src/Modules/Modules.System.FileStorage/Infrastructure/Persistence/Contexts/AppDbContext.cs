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
            // The same constraint with provider-appropriate identifier quoting.
            // Legacy rows remain explicitly unassigned; no actor is guessed.
            var ownerKind = Database.IsNpgsql() ? "\"OwnerKind\"" : "[OwnerKind]";
            var ownerUser = Database.IsNpgsql() ? "\"OwnerUserId\"" : "[OwnerUserId]";
            var ownerTenant = Database.IsNpgsql() ? "\"OwnerTenantId\"" : "[OwnerTenantId]";
            const string empty = "'00000000-0000-0000-0000-000000000000'";
            modelBuilder.Entity<Media>().ToTable("Media", table => table.HasCheckConstraint(
                "CK_Media_OwnerScope",
                $"({ownerKind} = 0 AND {ownerUser} IS NULL AND {ownerTenant} IS NULL) OR " +
                $"({ownerKind} = 1 AND {ownerUser} IS NOT NULL AND {ownerUser} <> {empty} AND {ownerTenant} IS NULL) OR " +
                $"({ownerKind} = 2 AND {ownerUser} IS NOT NULL AND {ownerUser} <> {empty} AND " +
                $"{ownerTenant} IS NOT NULL AND {ownerTenant} <> {empty})"));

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
