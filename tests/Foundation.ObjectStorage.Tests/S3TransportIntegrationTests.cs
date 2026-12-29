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

namespace Foundation.ObjectStorage.Tests;

public sealed class S3TransportIntegrationTests
{
    [Fact]
    public async Task Private_tls_store_roundtrips_and_rejects_replacement_wrong_scope_and_corruption()
    {
        // This suite is explicitly invoked by the disposable CI service job.
        // Never skip on absent configuration or allow a production endpoint.
        var endpoint = Required("ERAMESH_S3_TEST_ENDPOINT");
        Assert.True(Uri.TryCreate(endpoint, UriKind.Absolute, out var uri) &&
            uri.Scheme == "https" && uri.Host == "127.0.0.1" &&
            uri.AbsolutePath == "/" && uri.Query.Length == 0 &&
            uri.Fragment.Length == 0 && uri.UserInfo.Length == 0 && !uri.IsDefaultPort,
            "The fixture must use a dedicated HTTPS loopback listener.");
        var accessKey = Required("ERAMESH_S3_TEST_ACCESS_KEY");
        var secretKey = Required("ERAMESH_S3_TEST_SECRET_KEY");
        var bucket = $"eramesh-ci-{Guid.NewGuid():N}";
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var ct = deadline.Token;
        IConfiguration Config(string secret) => new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?>
            {
                ["FileStorage:ObjectStorage:Endpoint"] = endpoint,
                ["FileStorage:ObjectStorage:Bucket"] = bucket,
                ["FileStorage:ObjectStorage:Region"] = "us-east-1",
                ["FileStorage:ObjectStorage:AccessKey"] = accessKey,
                ["FileStorage:ObjectStorage:SecretKey"] = secret
            }).Build();

        // Only the isolated fixture uses administrator access for provisioning.
        // The application transport itself never creates a bucket or grants access.
        using (var provision = new AmazonS3Client(new BasicAWSCredentials(accessKey, secretKey),
            new AmazonS3Config { ServiceURL = endpoint, AuthenticationRegion = "us-east-1", ForcePathStyle = true, MaxErrorRetry = 0 }))
            await provision.PutBucketAsync(new PutBucketRequest { BucketName = bucket }, ct);

        var owner = new MediaOwnerScope(Guid.NewGuid(), Guid.NewGuid());
        var media = Guid.NewGuid();
        var binary = Guid.NewGuid();
        var address = MediaObjectAddress.Create(owner, media, binary, MediaVariantType.Original);
        var bytes = RandomNumberGenerator.GetBytes(256 * 1024 + 19);
        var hash = Convert.ToHexString(SHA256.HashData(bytes));
        using (var writer = S3MediaObjectStore.FromConfiguration(Config(secretKey)))
        using (var source = new MemoryStream(bytes, writable: false))
        {
            Assert.False(await writer.TryConfirmAsync(address, bytes.LongLength, hash, ct));
            await writer.PutVerifiedAsync(address, source, bytes.LongLength, hash, ct);
            Assert.True(source.CanRead);
        }

        // Separate client: proves the bytes are persisted in the service, not a local fake.
        using var reader = S3MediaObjectStore.FromConfiguration(Config(secretKey));
        Assert.True(await reader.TryConfirmAsync(address, bytes.LongLength, hash, ct));
        using var downloaded = new MemoryStream();
        await reader.CopyVerifiedAsync(address, downloaded, bytes.LongLength, hash, ct);
        Assert.Equal(bytes, downloaded.ToArray());

        var replacement = (byte[])bytes.Clone();
        replacement[0] ^= 0xff;
        var replacementHash = Convert.ToHexString(SHA256.HashData(replacement));
        using (var source = new MemoryStream(replacement, writable: false))
        {
            var conflict = await Assert.ThrowsAnyAsync<AmazonS3Exception>(() =>
                reader.PutVerifiedAsync(address, source, replacement.LongLength, replacementHash, ct));
            Assert.Equal(HttpStatusCode.PreconditionFailed, conflict.StatusCode);
        }
        using (var unchanged = new MemoryStream())
        {
            await reader.CopyVerifiedAsync(address, unchanged, bytes.LongLength, hash, ct);
            Assert.Equal(bytes, unchanged.ToArray());
        }

        // The SDK raises specialized subclasses (e.g. NoSuchKeyException).
        // Accept its exception hierarchy but continue asserting the HTTP status.
        // No fallback across owner/variant keys or to unverified bytes.
        var other = MediaObjectAddress.Create(new MediaOwnerScope(owner.UserId, Guid.NewGuid()),
            media, binary, MediaVariantType.Original);
        var missing = await Assert.ThrowsAnyAsync<AmazonS3Exception>(() =>
            reader.CopyVerifiedAsync(other, Stream.Null, bytes.LongLength, hash, ct));
        Assert.Contains(missing.StatusCode, new[] { HttpStatusCode.NotFound, HttpStatusCode.Forbidden });
        await Assert.ThrowsAsync<IOException>(() =>
            reader.CopyVerifiedAsync(address, Stream.Null, bytes.LongLength, replacementHash, ct));
        await Assert.ThrowsAsync<IOException>(() =>
            reader.TryConfirmAsync(address, bytes.LongLength, replacementHash, ct));
        await Assert.ThrowsAsync<IOException>(() =>
            reader.CopyVerifiedAsync(address, Stream.Null, bytes.LongLength + 1, hash, ct));

        using (var deniedClient = S3MediaObjectStore.FromConfiguration(Config("incorrect-fixture-secret")))
        {
            var denied = await Assert.ThrowsAnyAsync<AmazonS3Exception>(() =>
                deniedClient.CopyVerifiedAsync(address, Stream.Null, bytes.LongLength, hash, ct));
            Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
            await Assert.ThrowsAnyAsync<AmazonS3Exception>(() =>
                deniedClient.TryConfirmAsync(address, bytes.LongLength, hash, ct));
        }
        using (var anonymous = new HttpClient())
        using (var response = await anonymous.GetAsync(new Uri(uri!, $"{bucket}/{address.Key}"),
            HttpCompletionOption.ResponseHeadersRead, ct))
            Assert.Contains(response.StatusCode, new[] { HttpStatusCode.Forbidden, HttpStatusCode.NotFound });
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            reader.CopyVerifiedAsync(address, Stream.Null, bytes.LongLength, hash, cancelled.Token));

        // Fixture-only exact-key deletion and explicit absence confirmation.
        await reader.DeleteAndConfirmAbsentAsync(address, ct);
        Assert.False(await reader.TryConfirmAsync(address, bytes.LongLength, hash, ct));
        await reader.DeleteAndConfirmAbsentAsync(address, ct);
        // The orphan executor owns terminal lifecycle checks; this isolated
        // transport test proves interoperability, not production deletion policy.
    }

    private static string Required(string name) =>
        Environment.GetEnvironmentVariable(name) is { Length: > 0 } value
            ? value
            : throw new InvalidOperationException($"Missing disposable fixture setting: {name}");
}
