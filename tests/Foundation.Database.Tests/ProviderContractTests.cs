using Dapper;
using Infrastructure.Shared.Persistence;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Npgsql;
using Xunit;
using Modules.System.FileStorage.Domain.Common;
using Modules.System.FileStorage.Domain.Entities;
using Modules.System.FileStorage.Infrastructure.Persistence.Contexts;
using Modules.System.FileStorage.Migrations.PostgreSql;
using Modules.System.Identity.Domain.Entities;
using Modules.System.Identity.Infrastructure.Persistence.Contexts;
using Modules.System.Identity.Migrations.PostgreSql;

namespace Foundation.Database.Tests;

/// <summary>Same relational assertions on two real providers. Synthetic database only; never use production.</summary>
public sealed class ProviderContractTests
{
    [Fact]
    public async Task Shared_EF_and_Dapper_preserve_query_unique_and_rollback_behavior()
    {
        var database = CreateDisposableDatabase();
        var options = new DbContextOptionsBuilder<ProbeContext>();
        database.ConfigureContext(options, "ProviderProbe", typeof(ProbeContext), typeof(ProbeContext).Assembly.FullName);
        await using var db = new ProbeContext(options.Options);

        try
        {
            // Isolated shared probe model, not application migrations.
            Assert.True(await db.Database.EnsureCreatedAsync());
            var id = Guid.NewGuid();
            db.Rows.Add(new ProbeRow { Id = id, Code = "sample", Amount = 12.34m });
            await db.SaveChangesAsync();
            db.ChangeTracker.Clear();
            Assert.Equal(12.34m, await db.Rows.AsNoTracking().Where(x => x.Code == "sample")
                .Select(x => x.Amount).SingleAsync());

            using var connection = database.CreateConnection();
            Assert.Equal(12.34m, await connection.QuerySingleAsync<decimal>(
                "SELECT amount FROM provider_probe WHERE id = @id", new { id }));

            await using (var transaction = await db.Database.BeginTransactionAsync())
            {
                var row = await db.Rows.SingleAsync(x => x.Id == id);
                row.Amount = 99.99m;
                await db.SaveChangesAsync();
                await transaction.RollbackAsync();
            }
            db.ChangeTracker.Clear();
            Assert.Equal(12.34m, await connection.QuerySingleAsync<decimal>(
                "SELECT amount FROM provider_probe WHERE id = @id", new { id }));

            db.Rows.Add(new ProbeRow { Id = Guid.NewGuid(), Code = "sample", Amount = 1m });
            await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
            db.ChangeTracker.Clear();
            Assert.Equal(1, await db.Rows.CountAsync());
        }
        finally
        {
            db.ChangeTracker.Clear();
            await db.Database.EnsureDeletedAsync();
        }
    }

    [Fact]
    public async Task FileStorage_preserves_binary_data_and_rejects_stale_concurrency_token()
    {
        var database = CreateDisposableDatabase();
        var options = new DbContextOptionsBuilder<AppDbContext>();
        database.ConfigureContext(options, "mediastorage", typeof(AppDbContext), typeof(MediaPostgreSqlContextFactory).Assembly.FullName);

        await using var db = new AppDbContext(options.Options);
        try
        {
            // Apply the committed provider-specific migrations, never EnsureCreated for the module.
            await db.Database.MigrateAsync();
            await db.Database.MigrateAsync();
            Assert.NotEmpty(await db.Database.GetAppliedMigrationsAsync());
            Assert.Empty(await db.Database.GetPendingMigrationsAsync());
            var id = Guid.NewGuid();
            var bytes = new byte[] { 0, 1, 200, 255 };
            var media = Media.Create(id, "fixture.bin", "application/octet-stream", bytes.Length, MediaType.File);
            media.AddBinary(MediaBinary.Create(Guid.NewGuid(), id, MediaVariantType.Original,
                "fixture.bin", "application/octet-stream", ".bin", bytes));
            db.Media.Add(media);
            await db.SaveChangesAsync();
            Assert.Equal(8, media.RowVersion.Length);
            var original = media.RowVersion.ToArray();
            Assert.Equal(bytes, await db.MediaBinaries.AsNoTracking().Where(x => x.MediaId == id)
                .Select(x => x.Data).SingleAsync());

            await using var rival = new AppDbContext(options.Options);
            var stale = await rival.Media.SingleAsync(x => x.Id == id);
            media.MarkProcessing();
            await db.SaveChangesAsync();
            Assert.False(original.SequenceEqual(media.RowVersion));
            stale.MarkFailed("stale");
            await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => rival.SaveChangesAsync());
        }
        finally
        {
            db.ChangeTracker.Clear();
            await db.Database.EnsureDeletedAsync();
        }
    }

    [Fact]
    public async Task Identity_model_preserves_filtered_unique_main_branch_and_tenant_read_scope()
    {
        var database = CreateDisposableDatabase();
        var options = new DbContextOptionsBuilder<IdentityDbContext>();
        database.ConfigureContext(options, "Identity", typeof(IdentityDbContext), typeof(IdentityPostgreSqlContextFactory).Assembly.FullName);
        options.UseOpenIddict();
        var tenantContext = new TenantContext();
        await using var db = new IdentityDbContext(options.Options, tenantContext);

        try
        {
            // Candidate relational model only, not the migration-only SQL objects.
            Assert.True(await db.Database.EnsureCreatedAsync());
            var first = new Tenant { Name = "First", Slug = "first", CreatedAt = DateTime.UtcNow };
            var second = new Tenant { Name = "Second", Slug = "second", CreatedAt = DateTime.UtcNow };
            db.Tenants.AddRange(first, second);
            await db.SaveChangesAsync();

            Branch BranchFor(Guid tenant, string name, bool main) => new()
            {
                TenantId = tenant, Name = name, City = "Test", Address = "Test",
                IsMain = main, CreatedAt = DateTime.UtcNow
            };

            db.Branches.AddRange(BranchFor(first.Id, "Main", true), BranchFor(first.Id, "Other 1", false),
                BranchFor(first.Id, "Other 2", false), BranchFor(second.Id, "Main", true));
            await db.SaveChangesAsync();
            db.ChangeTracker.Clear();
            tenantContext.InitializeTenant(Guid.NewGuid(), first.Id, [first.Id], [first.Id], first.Id);
            Assert.Equal(3, await db.Branches.CountAsync());
            Assert.All(await db.Branches.AsNoTracking().ToListAsync(), branch => Assert.Equal(first.Id, branch.TenantId));

            db.Branches.Add(BranchFor(first.Id, "Duplicate Main", true));
            await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
            db.ChangeTracker.Clear();
            Assert.Equal(3, await db.Branches.CountAsync());
        }
        finally
        {
            db.ChangeTracker.Clear();
            await db.Database.EnsureDeletedAsync();
        }
    }

    private static DatabaseConfiguration CreateDisposableDatabase()
    {
        var provider = Environment.GetEnvironmentVariable("ERAMESH_PROVIDER_TEST_PROVIDER");
        var raw = Environment.GetEnvironmentVariable("ERAMESH_PROVIDER_TEST_CONNECTION");
        if (string.IsNullOrWhiteSpace(raw) || provider is not ("SqlServer" or "PostgreSql"))
            throw new InvalidOperationException("Set the disposable provider test connection and provider.");

        var catalog = "eramesh_provider_" + Guid.NewGuid().ToString("N");
        string connectionString;
        if (provider == "SqlServer")
        {
            var sql = new SqlConnectionStringBuilder(raw);
            if (sql.DataSource is not ("127.0.0.1,1433" or "localhost,1433") ||
                !sql.InitialCatalog.Equals("master", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("SQL Server probe requires disposable loopback master.");
            sql.InitialCatalog = catalog;
            connectionString = sql.ConnectionString;
        }
        else
        {
            var pg = new NpgsqlConnectionStringBuilder(raw);
            if (pg.Host is not ("127.0.0.1" or "localhost") || pg.Port != 5432 || pg.Database != "postgres")
                throw new InvalidOperationException("PostgreSQL probe requires disposable loopback postgres.");
            pg.Database = catalog;
            connectionString = pg.ConnectionString;
        }

        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Database:Provider"] = provider,
            ["ConnectionStrings:Application"] = connectionString
        }).Build();
        return DatabaseConfiguration.Read(config);
    }

    private sealed class ProbeRow
    {
        public Guid Id { get; set; }
        public string Code { get; set; } = "";
        public decimal Amount { get; set; }
    }

    private sealed class ProbeContext(DbContextOptions<ProbeContext> options) : DbContext(options)
    {
        public DbSet<ProbeRow> Rows => Set<ProbeRow>();
        protected override void OnModelCreating(ModelBuilder builder)
        {
            var row = builder.Entity<ProbeRow>();
            row.ToTable("provider_probe");
            row.HasKey(x => x.Id);
            row.Property(x => x.Id).HasColumnName("id").ValueGeneratedNever();
            row.Property(x => x.Code).HasColumnName("code").HasMaxLength(40).IsRequired();
            row.HasIndex(x => x.Code).IsUnique();
            row.Property(x => x.Amount).HasColumnName("amount").HasPrecision(18, 2);
        }
    }
}
