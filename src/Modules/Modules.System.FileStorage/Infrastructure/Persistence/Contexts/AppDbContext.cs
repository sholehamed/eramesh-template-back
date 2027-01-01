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
                $"{ownerTenant} IS NOT NULL AND {ownerTenant} <> {empty}) OR " +
                $"({ownerKind} = 3 AND {ownerUser} IS NULL AND {ownerTenant} IS NOT NULL AND {ownerTenant} <> {empty})"));

            // No filename-based classification. A release marker can exist only on
            // a dedicated tenant-owned, fully processed avatar, never general media.
            string Q(string name) => Database.IsNpgsql() ? $"\"{name}\"" : $"[{name}]";
            var purpose = Q("Purpose");
            var released = Q("AvatarReleasedAtUtc");
            var mediaType = Q("MediaType");
            var status = Q("ProcessingStatus");
            var created = Q("CreatedAt");
            modelBuilder.Entity<Media>().ToTable("Media", table => table.HasCheckConstraint(
                "CK_Media_AvatarPurpose",
                $"({purpose} = 0 AND {ownerKind} <> 3 AND {released} IS NULL) OR " +
                $"({purpose} = 1 AND {ownerKind} = 2 AND {mediaType} = 1 AND {status} = 2 AND " +
                $"({released} IS NULL OR {released} >= {created})) OR " +
                $"({purpose} IN (2, 3) AND {ownerKind} = 3 AND {mediaType} = 1 AND {status} = 2 AND {released} IS NULL)"));
            modelBuilder.Entity<Media>().HasIndex(x => new { x.OwnerTenantId, x.Purpose })
                .HasDatabaseName("IX_Media_TenantBrandSlot").IsUnique().HasFilter($"{ownerKind} = 3");

            // Object-backed reads require a retained relational copy for now.
            // Shape only: the reader additionally requires a verified journal,
            // canonical locator and actual remote content verification.
            var length = Database.IsNpgsql() ? "octet_length" : "DATALENGTH";
            modelBuilder.Entity<MediaBinary>().ToTable("MediaBinary", table => table.HasCheckConstraint(
                "CK_MediaBinary_RelationalStorage",
                $"({Q("StorageProvider")} = 0 AND {Q("StorageLocator")} IS NULL) OR " +
                $"({Q("StorageProvider")} = 1 AND {Q("StorageLocator")} IS NOT NULL AND {Q("StorageLocator")} <> '' AND " +
                $"{Q("ContentSha256")} IS NOT NULL AND {Q("ContentSha256")} <> '' AND " +
                $"{Q("FileSize")} > 0 AND {Q("FileSize")} <= 16777216 AND {length}({Q("Data")}) = {Q("FileSize")})"));

            // Write-ahead identity is durable even if the source disappears.
            // Verification is a first readback fact, not an external publication flag.
            modelBuilder.Entity<MediaObjectWriteIntent>().ToTable("MediaObjectWriteIntent", table =>
                table.HasCheckConstraint("CK_MediaObjectWriteIntent_Shape",
                    $"{Q("Id")} <> {empty} AND {Q("MediaId")} <> {empty} AND {Q("OwnerUserId")} <> {empty} AND " +
                    $"({Q("OwnerTenantId")} IS NULL OR {Q("OwnerTenantId")} <> {empty}) AND " +
                    $"{Q("VariantType")} IN (1, 2, 3) AND {Q("ContentLength")} > 0 AND " +
                    $"{Q("StorageLocator")} <> '' AND {Q("ContentSha256")} <> '' AND {Q("DestinationFingerprint")} <> '' AND " +
                    $"({Q("VerifiedAtUtc")} IS NULL OR {Q("VerifiedAtUtc")} >= {Q("CreatedAtUtc")}) AND " +
                    $"({Q("OrphanedAtUtc")} IS NULL OR ({Q("OrphanedAtUtc")} >= {Q("CreatedAtUtc")} AND " +
                    $"({Q("VerifiedAtUtc")} IS NULL OR {Q("VerifiedAtUtc")} <= {Q("OrphanedAtUtc")})))"));

            if (Database.IsNpgsql())
            {
                // SQL Server keeps its existing varbinary and rowversion model.
                modelBuilder.Entity<MediaBinary>().Property(x => x.Data).HasColumnType("bytea");
                PostgreSqlRowVersion.Configure(modelBuilder.Entity<Media>());
                PostgreSqlRowVersion.Configure(modelBuilder.Entity<MediaBinary>());
                PostgreSqlRowVersion.Configure(modelBuilder.Entity<MediaObjectWriteIntent>());
            }
        }
    }
}
