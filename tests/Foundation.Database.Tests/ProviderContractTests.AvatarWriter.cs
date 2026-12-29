using Application.Shared.Exceptions;
using Microsoft.EntityFrameworkCore;
using Modules.System.FileStorage.Application.Abstraction.Interfaces;
using Modules.System.FileStorage.Domain.Common;
using Modules.System.FileStorage.Infrastructure.MediaProcessing;
using Modules.System.FileStorage.Infrastructure.Persistence.Contexts;
using Modules.System.FileStorage.Infrastructure.Persistence.Repositories;
using Modules.System.FileStorage.Migrations.PostgreSql;
using Server.Media;
using SkiaSharp;
using Xunit;

namespace Foundation.Database.Tests;

public sealed partial class ProviderContractTests
{
    [Fact]
    public async Task Avatar_writer_validates_raster_and_persists_only_complete_owned_variants()
    {
        var database = CreateDisposableDatabase();
        var options = new DbContextOptionsBuilder<AppDbContext>();
        database.ConfigureContext(options, "mediastorage", typeof(AppDbContext),
            typeof(MediaPostgreSqlContextFactory).Assembly.FullName);
        await using var db = new AppDbContext(options.Options);
        try
        {
            await db.Database.MigrateAsync();
            var actor = Guid.NewGuid();
            var tenant = Guid.NewGuid();
            var scope = new AvatarTestOwnerContext();
            var repository = new MediaRepository(db);
            var writer = new AvatarMediaWriter(new AvatarMediaStore(db, scope), scope);
            var png = CreateAvatarFixture(640, 480, SKEncodedImageFormat.Png);
            await Assert.ThrowsAsync<ForbiddenAccessException>(() => writer.CreateAsync(png, "image/png"));
            scope.Write = new MediaOwnerScope(actor, null);
            await Assert.ThrowsAsync<ForbiddenAccessException>(() => writer.CreateAsync(png, "image/png"));
            scope.Write = new MediaOwnerScope(actor, tenant);

            // Two independently encoded, full 32x32 red/blue WebP frames.
            var animatedWebp = Convert.FromBase64String(
                "UklGRoQAAABXRUJQVlA4WAoAAAACAAAAHwAAHwAAQU5JTQYAAAAAAAAAAABBTk1GKAAAAAAAAAAAAB8AAB8AAGQAAAJWUDhMDwAAAC8fwAcABxD9j/4HIqL/AQBBTk1GKAAAAAAAAAAAAB8AAB8AAGQAAABWUDhMDwAAAC8fwAcABxDR//4HIqL/AQA=");
            using (var animatedData = SKData.CreateCopy(animatedWebp))
            using (var animatedCodec = SKCodec.Create(animatedData))
            {
                Assert.NotNull(animatedCodec);
                Assert.Equal(2, animatedCodec!.FrameCount);
            }
            foreach (var (data, mime) in new (byte[], string?)[]
            {
                ([], "image/png"),
                (new byte[AvatarMediaLimits.MaxInputBytes + 1], "image/png"),
                ([1, 2, 3], "image/png"),
                (png, "image/jpeg"),
                (png, null),
                (animatedWebp, "image/webp"),
                (png[..(png.Length / 2)], "image/png"),
                (CreateAvatarFixture(8, 8, SKEncodedImageFormat.Png), "image/png"),
                (CreateAvatarFixture(AvatarMediaLimits.MaxDimension + 1, 16, SKEncodedImageFormat.Png), "image/png")
            })
                await Assert.ThrowsAsync<AvatarImageRejectedException>(() => writer.CreateAsync(data, mime));

            using (var cancellation = new CancellationTokenSource())
            {
                cancellation.Cancel();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                    writer.CreateAsync(png, "image/png", cancellation.Token));
            }
            Assert.Empty(await db.Media.AsNoTracking().ToListAsync());
            Assert.Empty(await db.MediaBinaries.AsNoTracking().ToListAsync());

            foreach (var (data, mime, extension) in new[]
            {
                (png, "image/png", ".png"),
                (CreateAvatarFixture(64, 64, SKEncodedImageFormat.Jpeg), "image/jpeg", ".jpg"),
                (CreateAvatarFixture(64, 64, SKEncodedImageFormat.Webp), "image/webp", ".webp")
            })
            {
                var id = await writer.CreateAsync(data, mime);
                db.ChangeTracker.Clear();
                var stored = await db.Media.AsNoTracking().Include(x => x.Binaries).SingleAsync(x => x.Id == id);
                Assert.True(stored.IsOwnedBy(actor, tenant));
                Assert.Equal(MediaPurpose.ProfileAvatar, stored.Purpose);
                Assert.Null(stored.AvatarReleasedAtUtc);
                Assert.Equal(MediaProcessingStatus.Ready, stored.ProcessingStatus);
                Assert.NotNull(stored.ProcessedAt);
                Assert.Equal(3, stored.Binaries.Count);
                var original = Assert.Single(stored.Binaries, x => x.VariantType == MediaVariantType.Original);
                Assert.Equal(mime, original.ContentType);
                Assert.Equal("avatar" + extension, original.FileName);
                Assert.Equal(data, original.Data);
                foreach (var variant in stored.Binaries.Where(x => x.VariantType != MediaVariantType.Original))
                {
                    Assert.Equal("image/webp", variant.ContentType);
                    using var decoded = SKBitmap.Decode(variant.Data);
                    Assert.NotNull(decoded);
                    if (variant.VariantType == MediaVariantType.Thumbnail)
                    {
                        Assert.InRange(decoded!.Width, 1, 320);
                        Assert.InRange(decoded.Height, 1, 320);
                    }
                }
                var reader = new IdentityUserAvatarMediaReader(repository);
                var preview = await reader.OpenThumbnailAsync(id, actor, tenant, default);
                Assert.NotNull(preview);
                await using (var stream = preview!.Content)
                {
                    using var output = new MemoryStream();
                    await stream.CopyToAsync(output);
                    Assert.Equal(Assert.Single(stored.Binaries, x => x.VariantType == MediaVariantType.Thumbnail).Data, output.ToArray());
                }
                Assert.Null(await reader.OpenThumbnailAsync(id, Guid.NewGuid(), tenant, default));
            }
            Assert.Equal(3, await db.Media.CountAsync());
            Assert.Equal(9, await db.MediaBinaries.CountAsync());
        }
        finally
        {
            db.ChangeTracker.Clear();
            await db.Database.EnsureDeletedAsync();
        }
    }

    private static byte[] CreateAvatarFixture(int width, int height, SKEncodedImageFormat format)
    {
        using var bitmap = new SKBitmap(width, height);
        bitmap.Erase(SKColors.CornflowerBlue);
        using var image = SKImage.FromBitmap(bitmap);
        using var data = image.Encode(format, 90);
        return data.ToArray();
    }

    private sealed class AvatarTestOwnerContext : IMediaOwnerContext
    {
        public MediaOwnerScope? Write { get; set; }
        public MediaOwnerScope? GetReadOwner() => Write;
        public MediaOwnerScope? GetWriteOwner() => Write;
    }
}
