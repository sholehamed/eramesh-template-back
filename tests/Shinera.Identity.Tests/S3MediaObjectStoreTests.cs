using Amazon.Runtime;
using Amazon.S3;
using Amazon.S3.Model;
using Microsoft.Extensions.Configuration;
using Modules.System.FileStorage.Application.Abstraction.Interfaces;
using Modules.System.FileStorage.Domain.Common;
using Modules.System.FileStorage.Domain.Entities;
using Modules.System.FileStorage.Infrastructure.Persistence.Content;
using System.Net;
using System.Security.Cryptography;
using Xunit;

namespace Shinera.Identity.Tests;

public sealed class S3MediaObjectStoreTests
{
    private static readonly byte[] Bytes = [0, 7, 199, 255];
    private static string Hash => Convert.ToHexString(SHA256.HashData(Bytes));
    private static MediaObjectAddress Address() => MediaObjectAddress.Create(
        new MediaOwnerScope(Guid.NewGuid(), Guid.NewGuid()), Guid.NewGuid(), Guid.NewGuid(), MediaVariantType.Original);

    [Fact]
    public void Keys_are_exact_owner_and_variant_bound_and_configuration_fails_closed()
    {
        var user = Guid.NewGuid();
        var tenant = Guid.NewGuid();
        var media = Guid.NewGuid();
        var binary = Guid.NewGuid();
        var address = MediaObjectAddress.Create(new MediaOwnerScope(user, tenant), media, binary, MediaVariantType.Original);
        Assert.True(address.Matches($"v1/tenant/{tenant:N}/user/{user:N}/media/{media:N}/1/{binary:N}"));
        Assert.False(address.Matches(address.Key + "/"));
        Assert.False(address.Matches(MediaObjectAddress.Create(new MediaOwnerScope(user, null),
            media, binary, MediaVariantType.Original).Key));
        Assert.False(address.Matches(MediaObjectAddress.Create(new MediaOwnerScope(user, tenant),
            media, binary, MediaVariantType.Thumbnail).Key));
        Assert.Throws<ArgumentException>(() => MediaObjectAddress.Create(new MediaOwnerScope(Guid.Empty, tenant),
            media, binary, MediaVariantType.Original));
        foreach (var endpoint in new[] { "http://storage.invalid", "https://user:pass@storage.invalid",
            "https://storage.invalid/path", "https://storage.invalid/?token=test", "https://storage.invalid/#fragment" })
            Assert.Throws<InvalidOperationException>(() => S3MediaObjectStore.FromConfiguration(Config(endpoint)));
        Assert.Throws<InvalidOperationException>(() => S3MediaObjectStore.FromConfiguration(new ConfigurationBuilder().Build()));
        using var accepted = S3MediaObjectStore.FromConfiguration(Config("https://storage.invalid"));
    }

    [Fact]
    public async Task Conditional_put_checks_checksum_reads_back_and_does_not_close_source()
    {
        var client = new ScriptedClient();
        using var store = new S3MediaObjectStore(client, "private-fixtures");
        var address = Address();
        using var source = new MemoryStream(Bytes);
        await store.PutVerifiedAsync(address, source, Bytes.LongLength, Hash);
        Assert.True(source.CanRead);
        Assert.Equal(1, client.PutCalls);
        Assert.Equal(1, client.GetCalls);
        Assert.Equal("*", client.Put!.IfNoneMatch);
        Assert.Equal("private-fixtures", client.Put.BucketName);
        Assert.Equal(address.Key, client.Put.Key);
        Assert.Equal(Convert.ToBase64String(SHA256.HashData(Bytes)), client.Put.ChecksumSHA256);
        Assert.Equal(address.Key, client.Get!.Key);
        using var output = new MemoryStream();
        await store.CopyVerifiedAsync(address, output, Bytes.LongLength, Hash);
        Assert.Equal(Bytes, output.ToArray());

        source.Position = 0;
        client.PutStatus = HttpStatusCode.PreconditionFailed;
        await Assert.ThrowsAsync<IOException>(() => store.PutVerifiedAsync(address, source, Bytes.LongLength, Hash));
        Assert.Equal(2, client.GetCalls);
        source.Position = 0;
        client.PutException = new AmazonS3Exception("fixture conflict") { StatusCode = HttpStatusCode.PreconditionFailed };
        await Assert.ThrowsAsync<AmazonS3Exception>(() => store.PutVerifiedAsync(address, source, Bytes.LongLength, Hash));
        Assert.Equal(2, client.GetCalls);
    }

    [Fact]
    public async Task Bad_source_missing_corrupt_truncated_and_cancelled_content_fail()
    {
        var client = new ScriptedClient();
        using var store = new S3MediaObjectStore(client, "private-fixtures");
        var address = Address();
        using var source = new MemoryStream(new byte[] { 1, 2, 3, 4 });
        await Assert.ThrowsAsync<IOException>(() => store.PutVerifiedAsync(address, source, Bytes.LongLength, Hash));
        Assert.Equal(0, client.PutCalls);
        using var valid = new MemoryStream(Bytes);
        client.Body = [1, 2, 3, 4];
        await Assert.ThrowsAsync<IOException>(() => store.PutVerifiedAsync(address, valid, Bytes.LongLength, Hash));
        Assert.Equal(1, client.GetCalls);
        client.Body = [0, 7, 199];
        client.DeclaredLength = 4;
        await Assert.ThrowsAsync<IOException>(() => store.CopyVerifiedAsync(address, Stream.Null, 4, Hash));
        client.Body = [0, 7, 199, 255, 0];
        await Assert.ThrowsAsync<IOException>(() => store.CopyVerifiedAsync(address, Stream.Null, 4, Hash));
        client.GetStatus = HttpStatusCode.NotFound;
        await Assert.ThrowsAsync<IOException>(() => store.CopyVerifiedAsync(address, Stream.Null, 4, Hash));
        var calls = client.GetCalls;
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            store.CopyVerifiedAsync(address, Stream.Null, 4, Hash, cancelled.Token));
        Assert.Equal(calls, client.GetCalls);
    }

    [Fact]
    public async Task Reconcile_allows_only_explicit_missing_key_and_rejects_other_failures()
    {
        var client = new ScriptedClient();
        using var store = new S3MediaObjectStore(client, "private-fixtures");
        var address = Address();
        Assert.True(await store.TryConfirmAsync(address, Bytes.LongLength, Hash));
        client.GetException = new AmazonS3Exception("Missing key") { StatusCode = HttpStatusCode.NotFound, ErrorCode = "NoSuchKey" };
        Assert.False(await store.TryConfirmAsync(address, Bytes.LongLength, Hash));
        client.GetException = new AmazonS3Exception("Missing bucket") { StatusCode = HttpStatusCode.NotFound, ErrorCode = "NoSuchBucket" };
        await Assert.ThrowsAsync<AmazonS3Exception>(() => store.TryConfirmAsync(address, Bytes.LongLength, Hash));
        client.GetException = new AmazonS3Exception("Access denied") { StatusCode = HttpStatusCode.Forbidden, ErrorCode = "AccessDenied" };
        await Assert.ThrowsAsync<AmazonS3Exception>(() => store.TryConfirmAsync(address, Bytes.LongLength, Hash));
        Assert.Equal(0, client.PutCalls);
    }

    private static IConfiguration Config(string endpoint) => new ConfigurationBuilder().AddInMemoryCollection(
        new Dictionary<string, string?>
        {
            ["FileStorage:ObjectStorage:Endpoint"] = endpoint,
            ["FileStorage:ObjectStorage:Bucket"] = "private-fixtures",
            ["FileStorage:ObjectStorage:Region"] = "us-east-1",
            ["FileStorage:ObjectStorage:AccessKey"] = "fixture-access",
            ["FileStorage:ObjectStorage:SecretKey"] = "fixture-secret"
        }).Build();

    // SDK request-shape/integrity tests; not an S3 interoperability test.
    private sealed class ScriptedClient() : AmazonS3Client(new BasicAWSCredentials("fixture", "fixture"),
        new AmazonS3Config { ServiceURL = "https://storage.invalid", ForcePathStyle = true, AuthenticationRegion = "us-east-1" })
    {
        public int PutCalls { get; private set; }
        public int GetCalls { get; private set; }
        public PutObjectRequest? Put { get; private set; }
        public GetObjectRequest? Get { get; private set; }
        public AmazonS3Exception? PutException { get; set; }
        public AmazonS3Exception? GetException { get; set; }
        public HttpStatusCode PutStatus { get; set; } = HttpStatusCode.OK;
        public HttpStatusCode GetStatus { get; set; } = HttpStatusCode.OK;
        public byte[] Body { get; set; } = Bytes;
        public long? DeclaredLength { get; set; }

        public override Task<PutObjectResponse> PutObjectAsync(PutObjectRequest request, CancellationToken cancellationToken = default)
        {
            PutCalls++;
            Put = request;
            if (PutException is not null)
                return Task.FromException<PutObjectResponse>(PutException);
            return Task.FromResult(new PutObjectResponse { HttpStatusCode = PutStatus });
        }

        public override Task<GetObjectResponse> GetObjectAsync(GetObjectRequest request, CancellationToken cancellationToken = default)
        {
            GetCalls++;
            Get = request;
            if (GetException is not null)
                return Task.FromException<GetObjectResponse>(GetException);
            return Task.FromResult(new GetObjectResponse
            {
                HttpStatusCode = GetStatus,
                ContentLength = DeclaredLength ?? Body.LongLength,
                ResponseStream = new MemoryStream(Body)
            });
        }
    }
}
