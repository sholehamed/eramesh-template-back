using System.Data.Common;
using Dapper;
using EraMesh.Deployment;
using FluentValidation;
using Infrastructure.Shared.Persistence;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;
using Npgsql;
using Server.Contact;
using Xunit;

namespace Foundation.Database.Tests;

public sealed class ContactInboxTests
{
    [Fact]
    public async Task Migrator_preserves_messages_and_rejects_missing_channels()
    {
        var provider = Enum.Parse<DatabaseProvider>(
            Environment.GetEnvironmentVariable("ERAMESH_PROVIDER_TEST_PROVIDER")
            ?? throw new InvalidOperationException("Provider test configuration required."));
        var source = Environment.GetEnvironmentVariable("ERAMESH_PROVIDER_TEST_CONNECTION")
            ?? throw new InvalidOperationException("Provider test connection required.");
        var pg = provider == DatabaseProvider.PostgreSql;
        var name = "contact_test_" + Guid.NewGuid().ToString("N");
        await using DbConnection admin = pg ? new NpgsqlConnection(source) : new SqlConnection(source);
        await admin.OpenAsync();
        await admin.ExecuteAsync("CREATE DATABASE " + name);
        try
        {
            var target = pg
                ? new NpgsqlConnectionStringBuilder(source) { Database = name, Pooling = false }.ConnectionString
                : new SqlConnectionStringBuilder(source) { InitialCatalog = name, Pooling = false }.ConnectionString;
            var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Database:Provider"] = provider.ToString(),
                ["ConnectionStrings:Application"] = target
            }).Build();
            var database = DatabaseConfiguration.Read(config);
            await using var db = (DbConnection)database.CreateConnection();
            await db.OpenAsync();
            await ContactInboxSchema.ApplyAsync(db, provider, CancellationToken.None);
            var writer = new ContactInboxWriter(database);
            var message = new ContactSubmission(" نمونه ", null, "۰۹۱۲ ۳۴۵ ۶۷۸۹", "پیام 'آزمایشی'");
            await writer.StoreAsync(message, CancellationToken.None);
            await ContactInboxSchema.ApplyAsync(db, provider, CancellationToken.None);
            await Assert.ThrowsAsync<ValidationException>(() =>
                writer.StoreAsync(message with { ContactPhone = null }, CancellationToken.None));
            var body = await db.QuerySingleAsync<string>(
                "SELECT message_body FROM foundation_contact_messages WHERE phone = @phone AND email IS NULL AND received_utc IS NOT NULL",
                new { phone = "09123456789" });
            Assert.Equal(message.ContactMessage, body);
            Assert.Equal(1, await db.QuerySingleAsync<int>("SELECT COUNT(*) FROM foundation_contact_messages"));
        }
        finally
        {
            await admin.ExecuteAsync("DROP DATABASE " + name);
        }
    }
}
