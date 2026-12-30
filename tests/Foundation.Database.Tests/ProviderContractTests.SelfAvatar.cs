using Application.Shared.Exceptions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Modules.System.Identity.Web.Endpoints;
using Modules.System.FileStorage.Application.Abstraction.Interfaces;
using System.Data.Common;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using Infrastructure.Shared.Persistence.Interceptors;
using Microsoft.EntityFrameworkCore;
using Modules.System.FileStorage.Infrastructure.MediaProcessing;
using Modules.System.FileStorage.Infrastructure.Persistence.Contexts;
using Modules.System.FileStorage.Infrastructure.Persistence.Repositories;
using Modules.System.FileStorage.Migrations.PostgreSql;
using Modules.System.Identity.Application.Abstractions;
using Modules.System.Identity.Domain.Entities;
using Modules.System.Identity.Infrastructure.Persistence.Contexts;
using Modules.System.Identity.Infrastructure.Persistence.Interceptors;
using Modules.System.Identity.Migrations.PostgreSql;
using Modules.System.Identity.Web.Util;
using OpenIddict.Abstractions;
using Server.Media;
using SkiaSharp;
using Xunit;

namespace Foundation.Database.Tests;

public sealed partial class ProviderContractTests
{
    [Fact]
    public async Task Self_avatar_binding_checks_live_scope_version_and_preserves_previous_on_failure()
    {
        var identityDatabase = CreateDisposableDatabase();
        var mediaDatabase = CreateDisposableDatabase();
        var identityOptions = new DbContextOptionsBuilder<IdentityDbContext>();
        identityDatabase.ConfigureContext(identityOptions, "Identity", typeof(IdentityDbContext),
            typeof(IdentityPostgreSqlContextFactory).Assembly.FullName);
        identityOptions.UseOpenIddict();
        var tenant = new Tenant(Guid.NewGuid(), null, "Avatar workspace", "avatar-own", "avatar-own.test") { IsActive = true };
        var other = new Tenant(Guid.NewGuid(), null, "Other workspace", "avatar-other", "avatar-other.test") { IsActive = true };
        var actor = new User(Guid.NewGuid(), tenant.Id, "avatar.member", null, "Test", "Member", UserType.Tenant)
        { NormalizedUserName = "AVATAR.MEMBER", PasswordHash = "fixture" };
        var foreign = new User(Guid.NewGuid(), other.Id, "avatar.foreign", null, "Test", "Foreign", UserType.Tenant)
        { NormalizedUserName = "AVATAR.FOREIGN", PasswordHash = "fixture" };
        identityOptions.AddInterceptors(new AuditableEntityInterceptor(new SecurityFixtureUser(actor.Id, tenant.Id)));
        var mediaOptions = new DbContextOptionsBuilder<AppDbContext>();
        mediaDatabase.ConfigureContext(mediaOptions, "mediastorage", typeof(AppDbContext),
            typeof(MediaPostgreSqlContextFactory).Assembly.FullName);
        await using var setup = new IdentityDbContext(identityOptions.Options, new TenantContext());
        await using var mediaDb = new AppDbContext(mediaOptions.Options);
        try
        {
            await setup.Database.MigrateAsync();
            await mediaDb.Database.MigrateAsync();
            setup.Tenants.AddRange(tenant, other);
            setup.Users.AddRange(actor, foreign);
            await setup.SaveChangesAsync();
            setup.ChangeTracker.Clear();

            var current = new TenantContext();
            void ResetScope() => current.InitializeTenant(actor.Id, tenant.Id, [tenant.Id], [tenant.Id], tenant.Id);
            ResetScope();
            var trusted = new TrustedTenantWriteScope(Microsoft.Extensions.Logging.Abstractions.NullLogger<TrustedTenantWriteScope>.Instance);
            var scopedOptions = new DbContextOptionsBuilder<IdentityDbContext>(identityOptions.Options)
                .AddInterceptors(new TenantSaveChangesInterceptor(current, trusted));
            await using var db = new IdentityDbContext(scopedOptions.Options, current);
            var owners = new IdentityMediaOwnerContext(current);
            var repository = new MediaRepository(mediaDb);
            var releases = new AvatarRetentionReleaseWriter(mediaDb, owners);
            IdentityUserAvatarMediaWriter Bridge(IdentityDbContext identity) =>
                new(new AvatarMediaWriter(new AvatarMediaStore(mediaDb, owners), owners), owners, releases, identity,
                    NullLogger<IdentityUserAvatarMediaWriter>.Instance);
            var bridge = Bridge(db);
            ISystemSelfAvatarWriter systemWriter = bridge;
            await Assert.ThrowsAsync<ForbiddenAccessException>(() =>
                systemWriter.PrepareSystemAsync(actor.Id, Array.Empty<byte>(), "image/png", default));
            Assert.False(await systemWriter.ReleaseSystemAsync(actor.Id, Guid.NewGuid(), default));
            var writer = new ObservedAvatarPreparation(bridge);
            var png = CreateAvatarFixture(64, 64, SKEncodedImageFormat.Png);
            Task<TenantSelfProfileWriter.AvatarBinding?> Read() =>
                TenantSelfProfileWriter.ReadAvatarBindingAsync(current, db, default);
            Task<TenantSelfProfileWriter.AvatarBinding?> Replace(string? version, byte[] input) =>
                TenantSelfProfileWriter.ReplaceAvatarAsync(current, db, writer, input, "image/png", version, default);
            Task<Guid?> Persisted() => setup.Users.AsNoTracking().Where(u => u.Id == actor.Id)
                .Select(u => u.ImageId).SingleAsync();
            async Task ChangeAccount(Action<User> change, Guid? id = null)
            {
                await using var independent = new IdentityDbContext(identityOptions.Options, new TenantContext());
                var target = id ?? actor.Id;
                var row = await independent.Users.SingleAsync(u => u.Id == target);
                change(row);
                await independent.SaveChangesAsync();
            }

            Task<DateTime?> Released(Guid id) => mediaDb.Media.AsNoTracking().Where(m => m.Id == id)
                .Select(m => m.AvatarReleasedAtUtc).SingleAsync();

            var before = Assert.IsType<TenantSelfProfileWriter.AvatarBinding>(await Read());
            Assert.True(before.Profile.CanEdit);
            Assert.Null(before.MediaId);
            Assert.Equal(actor.Id, before.Profile.Id);
            await Assert.ThrowsAsync<ForbiddenAccessException>(() =>
                bridge.PrepareAsync(foreign.Id, other.Id, png, "image/png", default));
            await Assert.ThrowsAsync<TenantMemberProfileValidationException>(() => Replace("invalid", png));
            current.InitializeTenant(actor.Id, tenant.Id, [tenant.Id], [], tenant.Id);
            Assert.False((await Read())!.Profile.CanEdit);
            Assert.Null(await Replace(before.Profile.Version, png));
            current.InitializeTenant(actor.Id, tenant.Id, [other.Id], [other.Id], other.Id);
            Assert.Null(await Read());
            Assert.Null(await Replace(before.Profile.Version, png));
            current.InitializeSystem(actor.Id, true);
            Assert.Null(await Replace(before.Profile.Version, png));
            ResetScope();
            using (current.DisableFilter())
            {
                Assert.Null(await Read());
                Assert.Null(await Replace(before.Profile.Version, png));
            }
            Assert.Equal(0, writer.Calls);
            Assert.Empty(await mediaDb.Media.AsNoTracking().ToListAsync());

            using var limiter = new AvatarUploadLimiter();
            var admission = new IdentityAvatarUploadAdmission(owners, limiter);
            Assert.Equal(AvatarMediaLimits.MaxInputBytes, TenantAvatarUploadReader.MaxRawBodyBytes);
            var reader = new IdentityUserAvatarMediaReader(repository);
            DefaultHttpContext Upload(string version, byte[] bytes)
            {
                var ctx = new DefaultHttpContext();
                ctx.Request.ContentType = "image/png";
                ctx.Request.ContentLength = bytes.Length;
                ctx.Request.Body = new MemoryStream(bytes);
                ctx.Request.Headers["If-Match"] = "\"" + version + "\"";
                return ctx;
            }
            static int? Status(IResult result) => Assert.IsAssignableFrom<IStatusCodeHttpResult>(result).StatusCode;
            var missing = new DefaultHttpContext();
            Assert.Equal(404, Status(await TenantWorkspace.GetMyAvatar(current, db, reader, missing, default)));
            Assert.Equal("no-store", missing.Response.Headers.CacheControl.ToString());

            current.InitializeTenant(actor.Id, tenant.Id, [tenant.Id], [], tenant.Id);
            var denied = Upload(before.Profile.Version, png);
            Assert.Equal(403, Status(await TenantWorkspace.ReplaceMyAvatar(current, db, writer, admission, denied, default)));
            Assert.Equal(0, denied.Request.Body.Position);
            ResetScope();
            var invalid = Upload("invalid", png);
            Assert.Equal(400, Status(await TenantWorkspace.ReplaceMyAvatar(current, db, writer, admission, invalid, default)));
            Assert.Equal(0, invalid.Request.Body.Position);
            var staleVersion = Convert.ToBase64String(Enumerable.Repeat((byte)255, 8).ToArray());
            if (staleVersion == before.Profile.Version) staleVersion = "AAAAAAAAAAA=";
            var stale = Upload(staleVersion, png);
            Assert.Equal(409, Status(await TenantWorkspace.ReplaceMyAvatar(current, db, writer, admission, stale, default)));
            Assert.Equal(0, stale.Request.Body.Position);
            using (var busy1 = limiter.TryAcquire(new(Guid.NewGuid(), other.Id)))
            using (var busy2 = limiter.TryAcquire(new(Guid.NewGuid(), other.Id)))
            {
                var busy = Upload(before.Profile.Version, png);
                Assert.Equal(429, Status(await TenantWorkspace.ReplaceMyAvatar(current, db, writer, admission, busy, default)));
                Assert.Equal(0, busy.Request.Body.Position);
            }
            var accepted = Upload(before.Profile.Version, png);
            var profileResult = Assert.IsType<Ok<TenantSelfProfileWriter.Profile>>(
                await TenantWorkspace.ReplaceMyAvatar(current, db, writer, admission, accepted, default));
            var first = Assert.IsType<TenantSelfProfileWriter.AvatarBinding>(await Read());
            Assert.Equal(first.Profile, profileResult.Value);
            Assert.Equal("no-store", accepted.Response.Headers.CacheControl.ToString());
            var firstId = Assert.IsType<Guid>(first.MediaId);
            ISystemSelfAvatarReader systemReader = reader;
            Assert.Null(await systemReader.OpenSystemThumbnailAsync(firstId, actor.Id, default));
            Assert.Null(await reader.OpenThumbnailAsync(firstId, actor.Id, Guid.Empty, default));
            Assert.Equal(firstId, await Persisted());
            Assert.Equal(firstId, (await Read())!.MediaId);
            Assert.NotEqual(before.Profile.Version, first.Profile.Version);
            Assert.Equal(before.Profile.UserName, first.Profile.UserName);
            Assert.Equal(before.Profile.FirstName, first.Profile.FirstName);
            var avatarContext = new DefaultHttpContext();
            var avatarResult = Assert.IsType<FileStreamHttpResult>(await TenantWorkspace.GetMyAvatar(current, db, reader, avatarContext, default));
            Assert.Equal("nosniff", avatarContext.Response.Headers["X-Content-Type-Options"].ToString());
            Assert.Equal("no-store", avatarContext.Response.Headers.CacheControl.ToString());
            await avatarResult.FileStream.DisposeAsync();
            var preview = await reader.OpenThumbnailAsync(firstId, actor.Id, tenant.Id, default);
            Assert.NotNull(preview);
            await preview!.Content.DisposeAsync();
            Assert.Null(await reader.OpenThumbnailAsync(firstId, foreign.Id, other.Id, default));
            Assert.Equal(1, writer.Calls);
            Assert.False(await bridge.TryReleaseTerminalAsync(actor.Id, tenant.Id, firstId, default));
            Assert.False(await bridge.TryReleaseTerminalAsync(foreign.Id, other.Id, firstId, default));
            Assert.Null(await Released(firstId));

            await Assert.ThrowsAsync<TenantMemberProfileConflictException>(() => Replace(before.Profile.Version, png));
            Assert.Equal(1, writer.Calls);
            await Assert.ThrowsAsync<UserAvatarMediaRejectedException>(() => Replace(first.Profile.Version, [1, 2, 3]));
            Assert.Equal(firstId, await Persisted());
            Assert.Equal(1, await mediaDb.Media.CountAsync());

            // A concurrent names edit after the new image is durable invalidates
            // the version before any Identity write or audit, retaining old bytes.
            writer.AfterPrepare = () => ChangeAccount(u => u.FirstName = "Concurrent");
            await Assert.ThrowsAsync<TenantMemberProfileConflictException>(() => Replace(first.Profile.Version, png));
            Assert.Equal(firstId, await Persisted());
            Assert.Equal(2, await mediaDb.Media.CountAsync());
            Assert.NotNull(await Released(writer.LastPreparedId!.Value));
            Assert.Null(await Released(firstId));
            var latest = Assert.IsType<TenantSelfProfileWriter.AvatarBinding>(await Read());
            Assert.Equal("Concurrent", latest.Profile.FirstName);
            writer.AfterPrepare = null;
            var replacement = Assert.IsType<TenantSelfProfileWriter.AvatarBinding>(await Replace(latest.Profile.Version, png));
            var newId = Assert.IsType<Guid>(replacement.MediaId);
            Assert.NotEqual(firstId, newId);
            Assert.Equal(newId, await Persisted());
            Assert.Equal("Concurrent", replacement.Profile.FirstName);
            Assert.Equal(3, await mediaDb.Media.CountAsync());
            var firstRelease = Assert.IsType<DateTime>(await Released(firstId));
            Assert.False(await bridge.TryReleaseTerminalAsync(actor.Id, tenant.Id, firstId, default));
            Assert.Equal(firstRelease, await Released(firstId));
            Assert.Null(await Released(newId));

            // Historical cross-tenant references, even on an inactive user,
            // are sufficient to retain the superseded avatar.
            await ChangeAccount(u => { u.ImageId = newId; u.IsActive = false; }, foreign.Id);
            var third = Assert.IsType<TenantSelfProfileWriter.AvatarBinding>(
                await Replace(replacement.Profile.Version, png));
            var thirdId = Assert.IsType<Guid>(third.MediaId);
            Assert.Equal(thirdId, await Persisted());
            Assert.Null(await Released(newId));
            Assert.False(await bridge.TryReleaseTerminalAsync(actor.Id, tenant.Id, newId, default));
            await ChangeAccount(u => u.ImageId = null, foreign.Id);

            // Simulate a lost commit response after the real DB has committed.
            // Neither previous nor new ID may be released on this uncertain result.
            var ambiguousOptions = new DbContextOptionsBuilder<IdentityDbContext>(scopedOptions.Options)
                .AddInterceptors(new LoseAvatarCommitResponse());
            Guid ambiguousId;
            await using (var ambiguousDb = new IdentityDbContext(ambiguousOptions.Options, current))
            {
                var ambiguousWriter = new ObservedAvatarPreparation(Bridge(ambiguousDb));
                await Assert.ThrowsAsync<InvalidOperationException>(() =>
                    TenantSelfProfileWriter.ReplaceAvatarAsync(current, ambiguousDb, ambiguousWriter,
                        png, "image/png", third.Profile.Version, default));
                ambiguousId = Assert.IsType<Guid>(ambiguousWriter.LastPreparedId);
            }
            Assert.Equal(ambiguousId, await Persisted());
            Assert.Null(await Released(ambiguousId));
            Assert.Null(await Released(thirdId));
            var afterAmbiguous = Assert.IsType<TenantSelfProfileWriter.AvatarBinding>(await Read());
            Assert.Equal(ambiguousId, afterAmbiguous.MediaId);

            // A live disable during preparation cannot bind even when the
            // request's earlier writable scope is still present.
            writer.AfterPrepare = () => ChangeAccount(u => u.IsActive = false);
            Assert.Null(await Replace(afterAmbiguous.Profile.Version, png));
            Assert.Null(await Read());
            Assert.Equal(ambiguousId, await Persisted());
            Assert.NotNull(await Released(writer.LastPreparedId!.Value));
            Assert.Null(await Released(ambiguousId));
            Assert.Equal(6, await mediaDb.Media.CountAsync());
            Assert.Equal(18, await mediaDb.MediaBinaries.CountAsync());
            var audit = await TenantMemberAuditReader.ReadAsync(setup, tenant.Id, 1, actor.Id);
            Assert.Equal(4, audit.Items.Count(e => e.Action == "update" &&
                e.ActorUserId == actor.Id && e.TargetUserId == actor.Id));
            Assert.Null(await setup.Users.AsNoTracking().Where(u => u.Id == foreign.Id)
                .Select(u => u.ImageId).SingleAsync());
        }
        finally
        {
            await mediaDb.Database.EnsureDeletedAsync();
            await setup.Database.EnsureDeletedAsync();
        }
    }

    private sealed class LoseAvatarCommitResponse : DbTransactionInterceptor
    {
        public override Task TransactionCommittedAsync(DbTransaction transaction, TransactionEndEventData eventData,
            CancellationToken cancellationToken = default)
            => throw new InvalidOperationException("Synthetic lost avatar commit response.");
    }

    private sealed class ObservedAvatarPreparation(IUserAvatarMediaWriter inner) : IUserAvatarMediaWriter
    {
        public int Calls { get; private set; }
        public Guid? LastPreparedId { get; private set; }
        public Func<Task>? AfterPrepare { get; set; }
        public async Task<Guid> PrepareAsync(Guid userId, Guid tenantId, byte[] input, string? contentType,
            CancellationToken cancellationToken)
        {
            Calls++;
            var id = await inner.PrepareAsync(userId, tenantId, input, contentType, cancellationToken);
            LastPreparedId = id;
            if (AfterPrepare is not null) await AfterPrepare();
            return id;
        }

        public Task<bool> TryReleaseTerminalAsync(Guid userId, Guid tenantId, Guid mediaId, CancellationToken cancellationToken)
            => inner.TryReleaseTerminalAsync(userId, tenantId, mediaId, cancellationToken);
    }
}
