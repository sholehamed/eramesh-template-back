using Amazon.Runtime;
using Amazon.S3;
using Amazon.S3.Model;
using Microsoft.Extensions.Configuration;
using Modules.System.FileStorage.Domain.Common;
using Modules.System.FileStorage.Domain.Entities;
using Modules.System.FileStorage.Application.Abstraction.Interfaces;
using System.Buffers;
using System.Net;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using System.Text;

namespace Modules.System.FileStorage.Infrastructure.Persistence.Content;

// Derived only from persisted, trusted owner/media/variant IDs.
internal sealed class MediaObjectAddress
{
    private MediaObjectAddress(string key) => Key = key;
    public string Key { get; }

    public static MediaObjectAddress Create(MediaOwnerScope owner, Guid mediaId, Guid binaryId,
        MediaVariantType variant)
    {
        if (owner.UserId == Guid.Empty || owner.TenantId == Guid.Empty ||
            mediaId == Guid.Empty || binaryId == Guid.Empty || !Enum.IsDefined(variant))
            throw new ArgumentException("Invalid media object identity.");

        var scope = owner.TenantId is Guid tenant ? $"tenant/{tenant:N}" : "system";
        return new MediaObjectAddress($"v1/{scope}/user/{owner.UserId:N}/media/{mediaId:N}/{(int)variant}/{binaryId:N}");
    }

    public bool Matches(string? persistedLocator) =>
        string.Equals(Key, persistedLocator, StringComparison.Ordinal);
}

// Private transport: opened lazily only for an authorized object-backed read
// or an internal reserved write. No automatic provider selection or uploads.
internal sealed class S3MediaObjectStore : IDisposable
{
    private readonly IAmazonS3 _client;
    private readonly string _bucket;
    // Fingerprint detects endpoint/bucket/region changes across retries; no secrets.
    internal string? DestinationFingerprint { get; }
    private const int BufferSize = 64 * 1024;

    internal S3MediaObjectStore(IAmazonS3 client, string bucket, string? destinationFingerprint = null)
    {
        if (!ValidBucket(bucket))
            throw new ArgumentException("Invalid private object bucket.");
        _client = client;
        _bucket = bucket;
        DestinationFingerprint = destinationFingerprint;
    }

    internal static S3MediaObjectStore FromConfiguration(IConfiguration configuration)
    {
        var section = configuration.GetSection("FileStorage:ObjectStorage");
        var endpoint = section["Endpoint"];
        var bucket = section["Bucket"];
        var region = section["Region"];
        var accessKey = section["AccessKey"];
        var secretKey = section["SecretKey"];

        // Explicit operator configuration only; never ambient credentials,
        // credential-bearing URLs, or caller-controlled hosts.
        if (!Uri.TryCreate(endpoint, UriKind.Absolute, out var uri) ||
            uri.Scheme != Uri.UriSchemeHttps || string.IsNullOrEmpty(uri.Host) ||
            uri.UserInfo.Length != 0 || uri.AbsolutePath != "/" ||
            uri.Query.Length != 0 || uri.Fragment.Length != 0 ||
            !ValidBucket(bucket) || region is null ||
            !Regex.IsMatch(region, @"\A[a-z0-9][a-z0-9-]{0,62}\z", RegexOptions.CultureInvariant) ||
            !ValidCredential(accessKey) || !ValidCredential(secretKey))
            throw new InvalidOperationException("Invalid private object storage configuration.");

        var client = new AmazonS3Client(new BasicAWSCredentials(accessKey!, secretKey!), new AmazonS3Config
        {
            ServiceURL = uri.AbsoluteUri,
            AuthenticationRegion = region,
            ForcePathStyle = true,
            MaxErrorRetry = 0
        });
        return new S3MediaObjectStore(client, bucket!, Convert.ToHexString(SHA256.HashData(
            Encoding.UTF8.GetBytes($"{uri.AbsoluteUri}\n{bucket}\n{region}"))));
    }

    private static bool ValidBucket(string? value) => value is not null &&
        Regex.IsMatch(value, @"\A[a-z0-9][a-z0-9-]{1,61}[a-z0-9]\z", RegexOptions.CultureInvariant);

    private static bool ValidCredential(string? value) =>
        !string.IsNullOrWhiteSpace(value) && value.Length <= 1024 &&
        !value.Any(c => char.IsWhiteSpace(c) || char.IsControl(c));

    // Caller provides exclusively owned, seekable, bounded bytes/private spool.
    // Conflict or ambiguous response is NOT success; reconcile durable intent.
    public async Task PutVerifiedAsync(MediaObjectAddress address, Stream source,
        long expectedLength, string expectedSha256, CancellationToken cancellationToken = default)
    {
        var hash = ParseHash(expectedLength, expectedSha256);
        cancellationToken.ThrowIfCancellationRequested();
        if (!source.CanRead || !source.CanSeek || source.Position != 0 || source.Length != expectedLength)
            throw new ArgumentException("Object source does not match expected length.");

        await VerifyAndCopyAsync(source, Stream.Null, expectedLength, hash, cancellationToken);
        source.Position = 0;

        var response = await _client.PutObjectAsync(new PutObjectRequest
        {
            BucketName = _bucket,
            Key = address.Key,
            InputStream = source,
            AutoCloseStream = false,
            AutoResetStreamPosition = true,
            ContentType = "application/octet-stream",
            IfNoneMatch = "*",
            ChecksumSHA256 = Convert.ToBase64String(hash)
        }, cancellationToken);
        if (response.HttpStatusCode != HttpStatusCode.OK)
            throw new IOException("Object write was not confirmed.");

        // Do not publish a locator based solely on a successful PUT or ETag.
        await CopyVerifiedAsync(address, Stream.Null, expectedLength, expectedSha256, cancellationToken);
    }

    // Only an explicit missing key permits a new conditional PUT. All other
    // failures (including access denied, missing bucket and corrupt bytes) stop.
    internal async Task<bool> TryConfirmAsync(MediaObjectAddress address, long expectedLength,
        string expectedSha256, CancellationToken cancellationToken = default)
    {
        try
        {
            await CopyVerifiedAsync(address, Stream.Null, expectedLength, expectedSha256, cancellationToken);
            return true;
        }
        catch (AmazonS3Exception ex) when (ex.StatusCode == HttpStatusCode.NotFound && ex.ErrorCode == "NoSuchKey")
        {
            return false;
        }
    }

    // Destination MUST be a private spool (or Stream.Null), not HTTP response.
    // Caller discards it on every failure, publishing only verified content.
    public async Task CopyVerifiedAsync(MediaObjectAddress address, Stream destination,
        long expectedLength, string expectedSha256, CancellationToken cancellationToken = default)
    {
        var hash = ParseHash(expectedLength, expectedSha256);
        cancellationToken.ThrowIfCancellationRequested();
        if (!destination.CanWrite)
            throw new ArgumentException("Object destination is not writable.");

        using var response = await _client.GetObjectAsync(new GetObjectRequest
        {
            BucketName = _bucket,
            Key = address.Key
        }, cancellationToken);
        if (response.HttpStatusCode != HttpStatusCode.OK || response.ContentLength != expectedLength ||
            response.ResponseStream is null)
            throw new IOException("Object response does not match expected length.");

        await VerifyAndCopyAsync(response.ResponseStream, destination, expectedLength, hash, cancellationToken);
    }

    // Only the terminal orphan executor calls this; no caller-supplied key.
    // Success requires an explicit NoSuchKey, not merely a DELETE response.
    // Versioned buckets may retain historical versions; this only proves the
    // current key absent and does not claim physical quota reclamation.
    internal async Task DeleteAndConfirmAbsentAsync(MediaObjectAddress address, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var deleted = await _client.DeleteObjectAsync(new DeleteObjectRequest
        {
            BucketName = _bucket, Key = address.Key
        }, ct);
        if (deleted.HttpStatusCode is not (HttpStatusCode.NoContent or HttpStatusCode.OK))
            throw new IOException("Object deletion was not confirmed.");

        try
        {
            using var response = await _client.GetObjectAsync(new GetObjectRequest
            {
                BucketName = _bucket, Key = address.Key
            }, ct);
        }
        catch (AmazonS3Exception ex) when (ex.StatusCode == HttpStatusCode.NotFound && ex.ErrorCode == "NoSuchKey")
        {
            return;
        }
        throw new IOException("Object key absence was not confirmed.");
    }

    private static byte[] ParseHash(long length, string sha256)
    {
        if (length <= 0 || sha256 is null || sha256.Length != 64 || !sha256.All(Uri.IsHexDigit))
            throw new ArgumentException("Invalid object length or checksum.");
        return Convert.FromHexString(sha256);
    }

    private static async Task VerifyAndCopyAsync(Stream source, Stream destination, long expectedLength,
        byte[] expectedHash, CancellationToken cancellationToken)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = ArrayPool<byte>.Shared.Rent(BufferSize);
        try
        {
            long remaining = expectedLength;
            while (remaining > 0)
            {
                var count = await source.ReadAsync(buffer.AsMemory(0, (int)Math.Min(BufferSize, remaining)), cancellationToken);
                if (count == 0)
                    throw new IOException("Object content is truncated.");
                hash.AppendData(buffer, 0, count);
                await destination.WriteAsync(buffer.AsMemory(0, count), cancellationToken);
                remaining -= count;
            }
            if (await source.ReadAsync(buffer.AsMemory(0, 1), cancellationToken) != 0 ||
                !CryptographicOperations.FixedTimeEquals(hash.GetHashAndReset(), expectedHash))
                throw new IOException("Object content integrity check failed.");
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer, clearArray: true);
        }
    }

    public void Dispose() => _client.Dispose();
}
