using Application.Shared.Abstractions.Messaging;
using Domain.Shared.Common.Events;
using Application.Shared.Exceptions;
using Hangfire;
using Hangfire.Common;
using Hangfire.States;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Metadata;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.AspNetCore.Http.HttpResults;
using Modules.System.FileStorage.Application.Abstraction.Interfaces;
using Modules.System.FileStorage.Application.Features.UploadMedia;
using Modules.System.FileStorage.Domain.Common;
using Modules.System.FileStorage.Domain.Entities;
using Modules.System.FileStorage.Web.Endpoints;
using Xunit;

namespace Foundation.Database.Tests;

public sealed class MediaHttpBoundaryTests
{
    [Fact]
    public async Task Mapped_upload_has_specific_request_and_form_limits()
    {
        var builder = WebApplication.CreateBuilder();
        builder.Services.AddAuthorization();
        builder.Services.AddSingleton<IDispatcher>(new RecordingDispatcher());
        builder.Services.AddSingleton<IMediaRepository>(new DownloadRepository());
        builder.Services.AddSingleton<IMediaOwnerContext>(new OwnerContext());
        await using var app = builder.Build();
        new MediaStorage { AppName = "api/System/MediaStorage" }.Map(app);
        var upload = ((IEndpointRouteBuilder)app).DataSources.SelectMany(s => s.Endpoints)
            .OfType<RouteEndpoint>().Single(e => e.RoutePattern.RawText!.EndsWith("/upload"));
        Assert.Equal(MediaUploadPolicy.MaxRequestBytes,
            upload.Metadata.GetMetadata<IRequestSizeLimitMetadata>()!.MaxRequestBodySize);
        Assert.Equal((long)MediaUploadPolicy.MaxFileBytes,
            upload.Metadata.GetMetadata<RequestFormLimitsAttribute>()!.MultipartBodyLengthLimit);
        Assert.All(((IEndpointRouteBuilder)app).DataSources.SelectMany(s => s.Endpoints),
            e => Assert.NotNull(e.Metadata.GetMetadata<IAuthorizeData>()));
    }

    [Fact]
    public async Task Upload_rejects_before_dispatch_and_preserves_valid_payload()
    {
        var endpoint = new MediaStorage();
        var dispatcher = new RecordingDispatcher();
        var scope = new OwnerContext();
        foreach (var file in new IFormFile?[]
        {
            null,
            Part([], 0),
            Part([], MediaUploadPolicy.MaxFileBytes + 1L),
            Part([1], 1, "../file.bin"),
            Part([1], 1, "file.bin", "not a media type"),
            Part([1], 2)
        })
        {
            var result = await endpoint.Create(dispatcher, scope, file);
            Assert.IsType<BadRequest<string>>(result.Result);
            Assert.Null(dispatcher.Upload);
        }

        var bytes = new byte[] { 1, 200, 255 };
        var accepted = await endpoint.Create(dispatcher, scope, Part(bytes, bytes.Length, "تصویر.png", "image/png"));
        Assert.IsType<Accepted<MediaStorage.UploadMediaResponse>>(accepted.Result);
        Assert.NotNull(dispatcher.Upload);
        Assert.Equal(bytes, dispatcher.Upload!.Data);
        Assert.Equal("تصویر.png", dispatcher.Upload.FileName);
    }

    [Fact]
    public void Dispatcher_validator_has_the_same_length_and_metadata_ceiling()
    {
        var validator = new UploadMediaCommandValidator();
        Assert.False(validator.Validate(new UploadMediaCommand("file.bin", "application/octet-stream", null!)).IsValid);
        Assert.False(validator.Validate(new UploadMediaCommand("file.bin", "application/octet-stream", [])).IsValid);
        Assert.False(validator.Validate(new UploadMediaCommand("file.bin", "application/octet-stream",
            new byte[MediaUploadPolicy.MaxFileBytes + 1])).IsValid);
        Assert.True(validator.Validate(new UploadMediaCommand("file.bin", "application/octet-stream",
            new byte[MediaUploadPolicy.MaxFileBytes])).IsValid);
        Assert.False(validator.Validate(new UploadMediaCommand("file.abcdefghijklmnopqrstuv", "image/png", [1])).IsValid);
        Assert.False(validator.Validate(new UploadMediaCommand("file\r\n.bin", "image/png", [1])).IsValid);
        Assert.False(validator.Validate(new UploadMediaCommand("file.bin", "text/*", [1])).IsValid);
    }

    [Fact]
    public async Task Download_forces_attachment_and_preview_rejects_raw_or_active_content()
    {
        var endpoint = new MediaStorage();
        var repository = new DownloadRepository();
        var scope = new OwnerContext();
        repository.Owner = scope.Read;
        var context = new DefaultHttpContext();
        var id = Guid.NewGuid();
        var raw = await endpoint.Preview(id, MediaVariantType.Original, repository, scope, context, default);
        Assert.Equal(415, Assert.IsAssignableFrom<IStatusCodeHttpResult>(raw).StatusCode);
        Assert.Equal(0, repository.Opens);

        repository.Set("evil\r\nname.html", "text/html");
        var downloaded = Assert.IsType<FileStreamHttpResult>(
            await endpoint.Download(id, MediaVariantType.Original, repository, scope, context, default));
        Assert.Equal("file.bin", downloaded.FileDownloadName);
        Assert.Equal("application/octet-stream", downloaded.ContentType);
        Assert.Equal("nosniff", context.Response.Headers["X-Content-Type-Options"].ToString());
        Assert.Equal("no-store", context.Response.Headers["Cache-Control"].ToString());
        await downloaded.FileStream.DisposeAsync(); // execution owns this stream in the actual host

        repository.Set("malicious.svg", "image/svg+xml");
        var rejected = await endpoint.Preview(id, MediaVariantType.Thumbnail, repository, scope, new DefaultHttpContext(), default);
        Assert.Equal(415, Assert.IsAssignableFrom<IStatusCodeHttpResult>(rejected).StatusCode);
        Assert.False(repository.Result!.Content.CanRead);

        repository.Set("thumb.webp", "image/webp");
        var previewContext = new DefaultHttpContext();
        var preview = Assert.IsType<FileStreamHttpResult>(
            await endpoint.Preview(id, MediaVariantType.Thumbnail, repository, scope, previewContext, default));
        Assert.Equal("image/webp", preview.ContentType);
        Assert.Equal("no-store", previewContext.Response.Headers["Cache-Control"].ToString());
        await preview.FileStream.DisposeAsync();
    }

    [Fact]
    public async Task Denied_upload_never_dispatches_and_handler_cannot_bypass_owner()
    {
        var scope = new OwnerContext { Write = null };
        var dispatcher = new RecordingDispatcher();
        var endpoint = new MediaStorage();
        var denied = await endpoint.Create(dispatcher, scope, Part([1], 1));
        Assert.Equal(403, Assert.IsAssignableFrom<IStatusCodeHttpResult>(denied.Result).StatusCode);
        Assert.Null(dispatcher.Upload);

        var repository = new DownloadRepository();
        var jobs = new RecordingJobs();
        var handler = new UploadMediaCommandHandler(repository, jobs, scope);
        var command = new UploadMediaCommand("file.bin", "application/octet-stream", [1]);
        await Assert.ThrowsAsync<ForbiddenAccessException>(() => handler.Handle(command, default));
        Assert.Null(repository.Added);
        Assert.Equal(0, jobs.Created);

        var user = Guid.NewGuid();
        foreach (Guid? tenant in new Guid?[] { null, Guid.NewGuid() })
        {
            scope.Write = new MediaOwnerScope(user, tenant);
            var id = await handler.Handle(command, default);
            Assert.Equal(id, repository.Added!.Id);
            Assert.True(repository.Added.IsOwnedBy(user, tenant));
            Assert.Equal(new byte[] { 1 }, Assert.Single(repository.Added.Binaries).Data);
        }
        Assert.Equal(2, repository.Saves);
        Assert.Equal(2, jobs.Created);
    }

    [Fact]
    public async Task Wrong_or_missing_owner_is_not_found_before_any_byte_read()
    {
        var endpoint = new MediaStorage();
        var repository = new DownloadRepository();
        var scope = new OwnerContext();
        var user = Guid.NewGuid();
        var tenant = Guid.NewGuid();
        repository.Owner = new MediaOwnerScope(user, tenant);
        foreach (var owner in new MediaOwnerScope?[]
        {
            null, new(Guid.NewGuid(), tenant), new(user, Guid.NewGuid()), new(user, null)
        })
        {
            scope.Read = owner;
            var context = new DefaultHttpContext();
            var download = await endpoint.Download(Guid.NewGuid(), MediaVariantType.Original, repository, scope, context, default);
            var preview = await endpoint.Preview(Guid.NewGuid(), MediaVariantType.Thumbnail, repository, scope, context, default);
            Assert.IsType<NotFound>(download);
            Assert.IsType<NotFound>(preview);
            Assert.Equal("no-store", context.Response.Headers["Cache-Control"].ToString());
        }
        Assert.Equal(0, repository.Opens);
    }

    private sealed class OwnerContext : IMediaOwnerContext
    {
        public MediaOwnerScope? Read { get; set; } = new(Guid.NewGuid(), null);
        public MediaOwnerScope? Write { get; set; } = new(Guid.NewGuid(), null);
        public MediaOwnerScope? GetReadOwner() => Read;
        public MediaOwnerScope? GetWriteOwner() => Write;
    }

    private sealed class RecordingJobs : IBackgroundJobClient
    {
        public int Created { get; private set; }
        public string Create(Job job, IState state) => (++Created).ToString();
        public bool ChangeState(string jobId, IState state, string expectedState) => throw new NotSupportedException();
    }

    private static FormFile Part(byte[] bytes, long length, string name = "fixture.bin",
        string contentType = "application/octet-stream") =>
        new(new MemoryStream(bytes), 0, length, "file", name)
        {
            Headers = new HeaderDictionary(),
            ContentType = contentType
        };

    private sealed class RecordingDispatcher : IDispatcher
    {
        public UploadMediaCommand? Upload { get; private set; }

        public Task<TResult> Send<TResult>(ICommand<TResult> command, CancellationToken cancellationToken = default)
        {
            Upload = Assert.IsType<UploadMediaCommand>(command);
            return Task.FromResult((TResult)(object)Guid.NewGuid());
        }

        public Task Send(ICommand command, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<TResult> Query<TResult>(IQuery<TResult> query, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task Publish<TNotification>(TNotification notification, CancellationToken cancellationToken = default)
            where TNotification : INotification => throw new NotSupportedException();
    }

    private sealed class DownloadRepository : IMediaRepository
    {
        public int Opens { get; private set; }
        public MediaOwnerScope? Owner { get; set; }
        public Media? Added { get; private set; }
        public int Saves { get; private set; }
        public MediaDownloadResult? Result { get; private set; }

        public void Set(string name, string contentType) => Result = new MediaDownloadResult
        {
            FileName = name, ContentType = contentType, ContentLength = 1,
            Content = new MemoryStream(new byte[] { 1 })
        };

        public Task<MediaDownloadResult?> OpenDownloadStreamAsync(Guid mediaId, MediaVariantType variantType,
            MediaOwnerScope owner, CancellationToken cancellationToken = default)
        {
            Assert.Equal(Owner, owner);
            Opens++;
            return Task.FromResult(Result);
        }

        public Task AddAsync(Media media, CancellationToken cancellationToken = default) { Added = media; return Task.CompletedTask; }
        public Task<Media?> GetByIdAsync(Guid id, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<bool> IsOwnedByAsync(Guid id, MediaOwnerScope owner, CancellationToken cancellationToken = default) => Task.FromResult(Owner == owner);
        public Task<MediaBinary?> GetBinaryAsync(Guid mediaId, MediaVariantType variantType, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task AddBinaryAsync(MediaBinary binary, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task DeleteVariantsAsync(Guid mediaId, params MediaVariantType[] variants) => throw new NotSupportedException();
        public Task SaveChangesAsync(CancellationToken cancellationToken = default) { Saves++; return Task.CompletedTask; }
    }
}
