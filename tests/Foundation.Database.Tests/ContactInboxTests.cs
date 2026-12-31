using System.Data.Common;
using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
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
    private static async Task<WebApplication> StartPublicApiAsync(ContactInboxWriter? writer)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        if (writer is not null)
            builder.Services.AddSingleton(_ => new ContactIntake("example.test", writer.StoreAsync));
        var app = builder.Build();
        app.Use(async (http, next) =>
        {
            http.Connection.RemoteIpAddress = IPAddress.Loopback;
            await next(http);
        });
        global::Server.DependencyInjections.MapContactEndpoints(app);
        await app.StartAsync();
        return app;
    }

    [Fact]
    public async Task Disabled_intake_has_no_public_write_route()
    {
        await using var app = await StartPublicApiAsync(null);
        using var client = app.GetTestClient();
        client.BaseAddress = new Uri("https://example.test");
        client.DefaultRequestHeaders.Add("Origin", "https://example.test");
        Assert.False(await client.GetFromJsonAsync<bool>("/api/public/contact/available"));
        using var response = await client.PostAsJsonAsync("/api/public/contact", new { });
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    private static async Task VerifySubmissionAsync(ContactInboxWriter writer, ContactInboxReader inbox)
    {
        await using var app = await StartPublicApiAsync(writer);
        using var client = app.GetTestClient();
        client.BaseAddress = new Uri("https://example.test");
        const string endpoint = "/api/public/contact";
        var payload = new { contactName = " نمونه ", contactEmail = "user@example.test",
            contactPhone = "۰۹۱۲ ۳۴۵ ۶۷۸۹", contactMessage = " پیام فارسی\nخط دوم " };

        using var availability = await client.GetAsync(endpoint + "/available");
        Assert.True(await availability.Content.ReadFromJsonAsync<bool>());
        Assert.True(availability.Headers.CacheControl?.NoStore == true);
        Assert.False(await client.GetFromJsonAsync<bool>("https://tenant.example.test/api/public/contact/available"));

        client.DefaultRequestHeaders.Add("Origin", "https://tenant.example.test");
        using var denied = await client.PostAsJsonAsync(endpoint, payload);
        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
        client.DefaultRequestHeaders.Remove("Origin");
        client.DefaultRequestHeaders.Add("Origin", "https://example.test");
        using var invalid = await client.PostAsJsonAsync(endpoint, new { contactName = "نمونه", contactMessage = "پیام" });
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        Assert.Empty((await inbox.ListAsync(25, null, CancellationToken.None)).Items);

        using var accepted = await client.PostAsJsonAsync(endpoint, payload);
        Assert.Equal(HttpStatusCode.NoContent, accepted.StatusCode);
        Assert.Empty(await accepted.Content.ReadAsByteArrayAsync());
        using var secondInvalid = await client.PostAsJsonAsync(endpoint, new { });
        Assert.Equal(HttpStatusCode.BadRequest, secondInvalid.StatusCode);
        using var limited = await client.PostAsJsonAsync(endpoint, payload);
        Assert.Equal(HttpStatusCode.TooManyRequests, limited.StatusCode);
        Assert.NotNull(limited.Headers.RetryAfter);

        var summary = Assert.Single((await inbox.ListAsync(25, null, CancellationToken.None)).Items);
        Assert.Equal("نمونه", summary.SenderName);
        var details = await inbox.FindAsync(summary.Id, CancellationToken.None);
        Assert.NotNull(details);
        Assert.Equal(payload.contactEmail, details.Email);
        Assert.Equal("09123456789", details.Phone);
        Assert.Equal(payload.contactMessage.Trim(), details.Message);
    }

    [Fact]
    public Task Public_submission_reaches_the_inbox_once() =>
        WithInboxAsync((writer, inbox, _) => VerifySubmissionAsync(writer, inbox));

    [Fact]
    public Task Migrator_preserves_messages_and_rejects_missing_channels() =>
        WithInboxAsync(async (writer, inbox, db) =>
        {
            var provider = db is NpgsqlConnection ? DatabaseProvider.PostgreSql : DatabaseProvider.SqlServer;
            Assert.Empty((await inbox.ListAsync(10, null, CancellationToken.None)).Items);
            Assert.Null(await inbox.FindAsync(Guid.NewGuid(), CancellationToken.None));
            await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => inbox.ListAsync(101, null, CancellationToken.None));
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

            var original = Assert.Single((await inbox.ListAsync(1, null, CancellationToken.None)).Items);
            var detail = await inbox.FindAsync(original.Id, CancellationToken.None);
            Assert.NotNull(detail);
            Assert.Equal("نمونه", detail.SenderName);
            Assert.Equal("09123456789", detail.Phone);
            Assert.Null(detail.Email);
            Assert.Equal(message.ContactMessage, detail.Message);
            await writer.StoreAsync(message with { ContactName = "دوم" }, CancellationToken.None);
            await db.ExecuteAsync("UPDATE foundation_contact_messages SET received_utc = @stamp",
                new { stamp = DateTime.UtcNow.Date });
            var first = await inbox.ListAsync(1, null, CancellationToken.None);
            Assert.NotNull(first.Next);
            Assert.Equal(DateTimeKind.Utc, first.Next.ReceivedUtc.Kind);
            var second = await inbox.ListAsync(1, first.Next, CancellationToken.None);
            Assert.Null(second.Next);
            Assert.NotEqual(Assert.Single(first.Items).Id, Assert.Single(second.Items).Id);
        });

    private static async Task WithInboxAsync(Func<ContactInboxWriter, ContactInboxReader, DbConnection, Task> test)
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
            var inbox = new ContactInboxReader(database);
            await test(new ContactInboxWriter(database), inbox, db);
        }
        finally
        {
            await admin.ExecuteAsync("DROP DATABASE " + name);
        }
    }
}
