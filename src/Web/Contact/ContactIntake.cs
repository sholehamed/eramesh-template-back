using System.Data.Common;
using System.Net;
using System.Text.Json;
using System.Threading.RateLimiting;
using FluentValidation;

namespace Server.Contact;

public sealed class ContactIntake(string domain, Func<ContactSubmission, CancellationToken, Task> store) : IDisposable
{
    private readonly PartitionedRateLimiter<IPAddress> limiter =
        PartitionedRateLimiter.Create<IPAddress, IPAddress>(address =>
            RateLimitPartition.GetFixedWindowLimiter(address, _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = 3,
                Window = TimeSpan.FromMinutes(10),
                QueueLimit = 0
            }));

    public bool Available(HttpRequest request) =>
        request.IsHttps && string.Equals(request.Host.Host, domain, StringComparison.OrdinalIgnoreCase);

    public async Task<IResult> SubmitAsync(HttpContext http)
    {
        var request = http.Request;
        http.Response.Headers.CacheControl = "no-store";
        if (!Available(request)
            || !string.Equals(request.Headers.Origin.ToString(), "https://" + request.Host.Value, StringComparison.OrdinalIgnoreCase)
            || http.Connection.RemoteIpAddress is not { } address)
            return Results.StatusCode(403);

        using var lease = limiter.AttemptAcquire(address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address);
        if (!lease.IsAcquired)
        {
            http.Response.Headers.RetryAfter = "600";
            return Results.StatusCode(429);
        }
        if (!request.HasJsonContentType()) return Results.StatusCode(415);
        if (request.ContentLength is > 16384) return Results.StatusCode(413);
        var ct = http.RequestAborted;
        try
        {
            // Bound streamed bodies too, even if a proxy omitted Content-Length.
            var buffer = new byte[16385];
            var length = 0;
            while (length < buffer.Length)
            {
                var count = await request.Body.ReadAsync(buffer.AsMemory(length), ct);
                if (count == 0) break;
                length += count;
            }
            if (length == buffer.Length) return Results.StatusCode(413);
            var input = JsonSerializer.Deserialize<ContactSubmission>(buffer.AsSpan(0, length), JsonSerializerOptions.Web);
            if (input is null) return Results.BadRequest();
            await store(input, ct);
            return Results.NoContent();
        }
        catch (JsonException) { return Results.BadRequest(); }
        catch (ValidationException) { return Results.BadRequest(); }
        catch (DbException) { return Results.StatusCode(503); }
    }

    public void Dispose() => limiter.Dispose();
}
