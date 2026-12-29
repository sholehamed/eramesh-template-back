using Hangfire;
using Hangfire.States;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Modules.System.FileStorage.Infrastructure.Persistence.Contexts;
using Modules.System.FileStorage.Migrations.PostgreSql;
using Modules.System.FileStorage;
using Infrastructure.Shared.Persistence;
using Xunit;

namespace Foundation.Database.Tests;

public sealed partial class ProviderContractTests
{
    // Public, harmless job: the success state is written by a real worker.
    public static void ExecuteStorageProbe() { }

    [Fact]
    public async Task Media_module_selects_provider_and_executes_persisted_Hangfire_job()
    {
        var database = CreateDisposableDatabase();
        using var connection = database.CreateConnection();
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Database:Provider"] = database.Provider.ToString(),
            ["ConnectionStrings:Application"] = connection.ConnectionString
        }).Build();

        var services = new ServiceCollection();
        services.AddLogging();
        // AddHangfire installs a process-global log provider that captures
        // ILoggerFactory. This fixture has no logging sinks; use the shared
        // non-disposable factory instead of leaving later standalone Migrator
        // tests with a reference to a disposed service container.
        services.AddSingleton<ILoggerFactory>(NullLoggerFactory.Instance);
        services.AddScoped<global::Application.Shared.Abstractions.ICurrentUser>(_ =>
            new SecurityFixtureUser(Guid.Empty, Guid.Empty));
        services.AddMediaStorage(config, typeof(MediaPostgreSqlContextFactory).Assembly.FullName, prepareSchema: true);
        await using var container = services.BuildServiceProvider();
        await using var scope = container.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var previousActivator = JobActivator.Current;
        try
        {
            // The production module's DI selects the exact migration assembly
            // and provider, rather than a second manually configured fixture.
            await db.Database.MigrateAsync();
            Assert.NotEmpty(await db.Database.GetAppliedMigrationsAsync());
            Assert.Empty(await db.Database.GetPendingMigrationsAsync());

            var storage = container.GetRequiredService<JobStorage>();
            Assert.Equal(database.Provider == DatabaseProvider.PostgreSql
                ? "Hangfire.PostgreSql.PostgreSqlStorage"
                : "Hangfire.SqlServer.SqlServerStorage", storage.GetType().FullName);
            var job = new BackgroundJobClient(storage).Create(
                Hangfire.Common.Job.FromExpression(() => ExecuteStorageProbe()), new EnqueuedState());
            Assert.False(string.IsNullOrWhiteSpace(job));
            using (var read = storage.GetConnection())
                Assert.Equal("Enqueued", read.GetStateData(job).Name);

            using (var worker = new BackgroundJobServer(new BackgroundJobServerOptions { WorkerCount = 1 }, storage))
            {
                // Both providers must run the same actual persisted job.
                var deadline = DateTime.UtcNow.AddSeconds(60);
                string? status = null;
                do
                {
                    using var read = storage.GetConnection();
                    status = read.GetStateData(job)?.Name;
                    if (status is "Succeeded" or "Failed") break;
                    await Task.Delay(250);
                } while (DateTime.UtcNow < deadline);
                Assert.Equal("Succeeded", status);
            }
            using var persisted = storage.GetConnection();
            Assert.Equal("Succeeded", persisted.GetStateData(job).Name);
        }
        finally
        {
            // The real worker has already stopped. Do not retain the
            // fixture's disposed service scope in Hangfire's global activator.
            JobActivator.Current = previousActivator;
            db.ChangeTracker.Clear();
            await db.Database.EnsureDeletedAsync();
        }
    }
}
