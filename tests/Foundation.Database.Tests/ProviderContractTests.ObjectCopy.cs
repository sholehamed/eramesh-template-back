using Amazon.Runtime;
using Amazon.S3;
using Amazon.S3.Model;
using Microsoft.EntityFrameworkCore;
using Infrastructure.Shared.Persistence;
using Modules.System.FileStorage.Application.Abstraction.Interfaces;
using Modules.System.FileStorage.Domain.Common;
using Modules.System.FileStorage.Domain.Entities;
using Modules.System.FileStorage.Infrastructure.Persistence.Content;
using Modules.System.FileStorage.Infrastructure.Persistence.Contexts;
using Modules.System.FileStorage.Migrations.PostgreSql;
using System.Net;
using Xunit;

namespace Foundation.Database.Tests;

public sealed partial class ProviderContractTests
{
    [Fact]
    public async Task Object_copy_reconciles_lost_acknowledgement_and_retains_exact_relational_source()
    {
        var database = CreateDisposableDatabase();
        var options = new DbContextOptionsBuilder<AppDbContext>();
        database.ConfigureContext(options, "mediastorage", typeof(AppDbContext), typeof(MediaPostgreSqlContextFactory).Assembly.FullName);
        await using var db = new AppDbContext(options.Options);
        try
        {
            await db.Database.MigrateAsync();
            var owner = new MediaOwnerScope(Guid.NewGuid(), Guid.NewGuid());
            byte[] data = [1, 2, 3, 255];
            var media = Media.CreateOwned(Guid.NewGuid(), "fixture.bin", "application/octet-stream", data.LongLength,
                MediaType.File, owner.UserId, owner.TenantId);
            var binary = MediaBinary.Create(Guid.Parse("00000000-0000-0000-0000-000000000002"), media.Id, MediaVariantType.Original,
                "fixture.bin", "application/octet-stream", ".bin", data);
            // Same variant, different binary identity: no implicit first-row selection.
            var other = MediaBinary.Create(Guid.Parse("00000000-0000-0000-0000-000000000001"), media.Id, MediaVariantType.Original,
                "other.bin", "application/octet-stream", ".bin", [9, 8, 7, 6]);
            media.AddBinary(other);
            media.AddBinary(binary);
            media.MarkReady(null, null, null);
            db.Media.Add(media);
            await db.SaveChangesAsync();
            db.ChangeTracker.Clear();
            var fingerprint = new string('A', 64);
            var client = new LostAckObjectClient();
            client.BeforePut = async () =>
            {
                await using var independent = new AppDbContext(options.Options);
                var persisted = await independent.Set<MediaObjectWriteIntent>().SingleAsync();
                Assert.Equal(binary.Id, persisted.Id);
                Assert.Null(persisted.VerifiedAtUtc);
            };
            using var store = new S3MediaObjectStore(client, "private-fixtures", fingerprint);
            var copy = new MediaObjectCopyExecutor(db, store);
            Assert.False(await copy.CopyAndVerifyAsync(media.Id, binary.Id,
                new MediaOwnerScope(owner.UserId, Guid.NewGuid())));
            Assert.Equal(0, client.GetCalls);
            await Assert.ThrowsAsync<IOException>(() => copy.CopyAndVerifyAsync(media.Id, binary.Id, owner));
            Assert.Equal(1, client.PutCalls);
            Assert.Null((await db.Set<MediaObjectWriteIntent>().AsNoTracking().SingleAsync()).VerifiedAtUtc);
            Assert.Equal(data, client.Body);
            Assert.Equal(MediaObjectAddress.Create(owner, media.Id, binary.Id, MediaVariantType.Original).Key, client.Key);

            // New context after the remote operation succeeded but its response was lost.
            await using (var restarted = new AppDbContext(options.Options))
            {
                var retry = new MediaObjectCopyExecutor(restarted, store);
                await using (var competing = new AppDbContext(options.Options))
                {
                    var recovered = await Task.WhenAll(
                        retry.CopyAndVerifyAsync(media.Id, binary.Id, owner),
                        new MediaObjectCopyExecutor(competing, store).CopyAndVerifyAsync(media.Id, binary.Id, owner));
                    Assert.All(recovered, value => Assert.True(value));
                }
                Assert.Equal(1, client.PutCalls);
                Assert.Equal(3, client.GetCalls);
                var verified = await restarted.Set<MediaObjectWriteIntent>().AsNoTracking().SingleAsync();
                Assert.NotNull(verified.VerifiedAtUtc);
                Assert.True(verified.VerifiedAtUtc!.Value >= verified.CreatedAtUtc);

                // A fresh worker sees the durable marker but still reads the object,
                // and verification retries never move the original timestamp.
                await using (var again = new AppDbContext(options.Options))
                {
                    Assert.True(await new MediaObjectCopyExecutor(again, store)
                        .CopyAndVerifyAsync(media.Id, binary.Id, owner));
                    Assert.Equal(verified.VerifiedAtUtc,
                        (await again.Set<MediaObjectWriteIntent>().AsNoTracking().SingleAsync()).VerifiedAtUtc);
                }
                Assert.Equal(1, client.PutCalls);
                Assert.Equal(4, client.GetCalls);
                var stored = await restarted.MediaBinaries.AsNoTracking().SingleAsync(b => b.Id == binary.Id);
                Assert.Equal(data, stored.Data);
                Assert.Equal(MediaStorageProvider.Relational, stored.StorageProvider);
                Assert.Null(stored.StorageLocator);

                client.Body = [5, 6, 7, 8];
                await Assert.ThrowsAsync<IOException>(() => retry.CopyAndVerifyAsync(media.Id, binary.Id, owner));
                Assert.Equal(1, client.PutCalls);
                client.Body = data;

                // Hash metadata alone is not proof of the actual relational bytes.
                await restarted.MediaBinaries.Where(b => b.Id == binary.Id)
                    .ExecuteUpdateAsync(setters => setters.SetProperty(b => b.Data, new byte[] { 4, 3, 2, 1 }));
                var calls = client.GetCalls;
                await Assert.ThrowsAsync<IOException>(() => retry.CopyAndVerifyAsync(media.Id, binary.Id, owner));
                Assert.Equal(calls, client.GetCalls);
                Assert.Equal(verified.VerifiedAtUtc,
                    (await restarted.Set<MediaObjectWriteIntent>().AsNoTracking().SingleAsync()).VerifiedAtUtc);

                // Normal first PUT plus successful readback also commits a marker.
                client.Body = null;
                client.LoseAcknowledgement = false;
                client.BeforePut = async () =>
                {
                    await using var independent = new AppDbContext(options.Options);
                    Assert.Null((await independent.Set<MediaObjectWriteIntent>()
                        .SingleAsync(x => x.Id == other.Id)).VerifiedAtUtc);
                };
                Assert.True(await retry.CopyAndVerifyAsync(media.Id, other.Id, owner));
                Assert.Equal(2, client.PutCalls);
                Assert.NotNull((await restarted.Set<MediaObjectWriteIntent>().AsNoTracking()
                    .SingleAsync(x => x.Id == other.Id)).VerifiedAtUtc);
                calls = client.GetCalls;
                await restarted.Media.Where(m => m.Id == media.Id).ExecuteDeleteAsync();
                Assert.False(await retry.CopyAndVerifyAsync(media.Id, binary.Id, owner));
                Assert.Equal(verified.VerifiedAtUtc, (await restarted.Set<MediaObjectWriteIntent>().AsNoTracking()
                    .SingleAsync(x => x.Id == binary.Id)).VerifiedAtUtc);
                Assert.Equal(calls, client.GetCalls);
            }
        }
        finally
        {
            db.ChangeTracker.Clear();
            await db.Database.EnsureDeletedAsync();
        }
    }

    private sealed class LostAckObjectClient() : AmazonS3Client(new BasicAWSCredentials("fixture", "fixture"),
        new AmazonS3Config { ServiceURL = "https://storage.invalid", ForcePathStyle = true, AuthenticationRegion = "us-east-1" })
    {
        public int PutCalls { get; private set; }
        private int getCalls;
        public int GetCalls => Volatile.Read(ref getCalls);
        public string? Key { get; private set; }
        public byte[]? Body { get; set; }
        public Func<Task>? BeforePut { get; set; }
        public bool LoseAcknowledgement { get; set; } = true;

        public override async Task<PutObjectResponse> PutObjectAsync(PutObjectRequest request, CancellationToken cancellationToken = default)
        {
            PutCalls++;
            Assert.Equal("*", request.IfNoneMatch);
            if (BeforePut is not null)
                await BeforePut();
            using var buffer = new MemoryStream();
            await request.InputStream.CopyToAsync(buffer, cancellationToken);
            Key = request.Key;
            Body = buffer.ToArray();
            if (LoseAcknowledgement)
                throw new IOException("Fixture: acknowledgement lost after persistence.");
            return new PutObjectResponse { HttpStatusCode = HttpStatusCode.OK };
        }

        public override Task<GetObjectResponse> GetObjectAsync(GetObjectRequest request, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref getCalls);
            if (Body is null)
                return Task.FromException<GetObjectResponse>(new AmazonS3Exception("Fixture key absent")
                    { StatusCode = HttpStatusCode.NotFound, ErrorCode = "NoSuchKey" });
            Assert.Equal(Key, request.Key);
            return Task.FromResult(new GetObjectResponse
            {
                HttpStatusCode = HttpStatusCode.OK, ContentLength = Body.LongLength,
                ResponseStream = new MemoryStream(Body)
            });
        }
    }
}
