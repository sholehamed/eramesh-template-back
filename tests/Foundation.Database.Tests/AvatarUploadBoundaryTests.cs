using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Modules.System.FileStorage.Application.Abstraction.Interfaces;
using Modules.System.Identity.Application.Abstractions;
using Modules.System.Identity.Web.Util;
using Server.Media;
using Xunit;

namespace Foundation.Database.Tests;

public sealed class AvatarUploadBoundaryTests
{
    private static readonly string Version = Convert.ToBase64String(new byte[8]);

    [Fact]
    public async Task Raw_body_reader_rejects_bad_metadata_and_lengths_without_unbounded_reads()
    {
        const int cap = 4;
        foreach (var mime in new[] { "image/svg+xml", "application/json", "multipart/form-data", "image/png; x=y", "" })
        {
            var ctx = Request([1, 2], 2, mime);
            Assert.Equal(415, (await TenantAvatarUploadReader.ReadAsync(ctx.Request, cap, default)).StatusCode);
            Assert.Equal(0, ctx.Request.Body.Position);
        }
        foreach (var version in new[] { "", "*", "W/\"AAAAAAAAAAA=\"", "\"AAAAAAAAAAB=\"", "\"bad\"", "\"AAAAAAAAAAA=\",\"AAAAAAAAAAA=\"" })
        {
            var ctx = Request([1], 1);
            ctx.Request.Headers["If-Match"] = version;
            Assert.Equal(400, (await TenantAvatarUploadReader.ReadAsync(ctx.Request, cap, default)).StatusCode);
            Assert.Equal(0, ctx.Request.Body.Position);
        }
        var encoded = Request([1], 1);
        encoded.Request.Headers["Content-Encoding"] = "gzip";
        Assert.Equal(415, (await TenantAvatarUploadReader.ReadAsync(encoded.Request, cap, default)).StatusCode);
        Assert.Equal(0, encoded.Request.Body.Position);
        var oversized = Request([], cap + 1);
        Assert.Equal(413, (await TenantAvatarUploadReader.ReadAsync(oversized.Request, cap, default)).StatusCode);
        Assert.Equal(0, oversized.Request.Body.Position);

        var chunked = Request([1, 2, 3, 4, 5, 6, 7], null);
        Assert.Equal(413, (await TenantAvatarUploadReader.ReadAsync(chunked.Request, cap, default)).StatusCode);
        Assert.Equal(cap + 1, chunked.Request.Body.Position);
        foreach (var ctx in new[] { Request([], null), Request([1], 0), Request([1], 2), Request([1, 2], 1) })
            Assert.Equal(400, (await TenantAvatarUploadReader.ReadAsync(ctx.Request, cap, default)).StatusCode);

        foreach (long? size in new long?[] { cap, null })
        {
            var ctx = Request([1, 2, 3, 4], size, "IMAGE/PNG");
            var feature = new SizeFeature { MaxRequestBodySize = 1000 };
            ctx.Features.Set<IHttpMaxRequestBodySizeFeature>(feature);
            var result = await TenantAvatarUploadReader.ReadAsync(ctx.Request, cap, default);
            Assert.Equal(200, result.StatusCode);
            Assert.Equal(new byte[] { 1, 2, 3, 4 }, result.Bytes);
            Assert.Equal("image/png", result.ContentType);
            Assert.Equal(Version, result.ExpectedVersion);
            Assert.Equal((long)cap, feature.MaxRequestBodySize);
        }
        var tighter = Request([1], 1);
        var existingLimit = new SizeFeature { MaxRequestBodySize = 2 };
        tighter.Features.Set<IHttpMaxRequestBodySizeFeature>(existingLimit);
        Assert.Equal(200, (await TenantAvatarUploadReader.ReadAsync(tighter.Request, cap, default)).StatusCode);
        Assert.Equal(2L, existingLimit.MaxRequestBodySize);
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            TenantAvatarUploadReader.ReadAsync(Request([1], 1).Request, cap, cancelled.Token));
    }

    [Fact]
    public void Admission_is_trusted_tenant_scoped_and_holds_process_capacity_until_disposed()
    {
        using var limiter = new AvatarUploadLimiter();
        var owner = new OwnerContext();
        var admission = new IdentityAvatarUploadAdmission(owner, limiter);
        Assert.Equal(AvatarMediaLimits.MaxInputBytes, admission.MaxInputBytes);
        Assert.Equal(AvatarUploadAdmissionStatus.Denied, admission.TryAcquire().Status);
        owner.Write = new(Guid.NewGuid(), null);
        Assert.Equal(AvatarUploadAdmissionStatus.Denied, admission.TryAcquire().Status);
        owner.Write = new(Guid.Empty, Guid.NewGuid());
        Assert.Equal(AvatarUploadAdmissionStatus.Denied, admission.TryAcquire().Status);

        var tenant = Guid.NewGuid();
        var user = Guid.NewGuid();
        owner.Write = new(user, tenant);
        using (var first = admission.TryAcquire())
        {
            Assert.Equal(AvatarUploadAdmissionStatus.Granted, first.Status);
            owner.Write = new(Guid.NewGuid(), Guid.NewGuid());
            using var second = admission.TryAcquire();
            Assert.Equal(AvatarUploadAdmissionStatus.Granted, second.Status);
            owner.Write = new(Guid.NewGuid(), tenant);
            Assert.Equal(AvatarUploadAdmissionStatus.Limited, admission.TryAcquire().Status);
        }

        // Completed, cancelled or invalid operations all release concurrency;
        // their frequency permits remain consumed.
        owner.Write = new(user, tenant);
        for (var i = 1; i < AvatarUploadLimiter.AttemptsPerUser; i++)
        {
            using var attempt = admission.TryAcquire();
            Assert.Equal(AvatarUploadAdmissionStatus.Granted, attempt.Status);
        }
        Assert.Equal(AvatarUploadAdmissionStatus.Limited, admission.TryAcquire().Status);
        for (var i = AvatarUploadLimiter.AttemptsPerUser; i < AvatarUploadLimiter.AttemptsPerTenant; i++)
        {
            owner.Write = new(Guid.NewGuid(), tenant);
            using var attempt = admission.TryAcquire();
            Assert.Equal(AvatarUploadAdmissionStatus.Granted, attempt.Status);
        }
        owner.Write = new(Guid.NewGuid(), tenant);
        Assert.Equal(AvatarUploadAdmissionStatus.Limited, admission.TryAcquire().Status);
        owner.Write = new(user, Guid.NewGuid());
        using var independent = admission.TryAcquire();
        Assert.Equal(AvatarUploadAdmissionStatus.Granted, independent.Status);
    }

    private static DefaultHttpContext Request(byte[] bytes, long? length, string mime = "image/png")
    {
        var ctx = new DefaultHttpContext();
        ctx.Request.Body = new MemoryStream(bytes);
        ctx.Request.ContentLength = length;
        ctx.Request.ContentType = mime;
        ctx.Request.Headers["If-Match"] = "\"" + Version + "\"";
        return ctx;
    }

    private sealed class OwnerContext : IMediaOwnerContext
    {
        public MediaOwnerScope? Write { get; set; }
        public MediaOwnerScope? GetReadOwner() => Write;
        public MediaOwnerScope? GetWriteOwner() => Write;
    }
    private sealed class SizeFeature : IHttpMaxRequestBodySizeFeature
    {
        public bool IsReadOnly => false;
        public long? MaxRequestBodySize { get; set; }
    }
}
