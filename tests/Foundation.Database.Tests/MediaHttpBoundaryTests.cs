using Application.Shared.Abstractions.Messaging;
using Domain.Shared.Common.Events;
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
        await using var app = builder.Build();
        new MediaStorage { AppName = "api/System/MediaStorage" }.Map(app);
        var upload = ((IEndpointRouteBuilder)app).DataSources.SelectMany(s => s.Endpoints)
            .OfType<RouteEndpoint>().Single(e => e.RoutePattern.RawText!.EndsWith("/upload"));
        Assert.Equal(MediaUploadPolicy.MaxRequestBytes,
            upload.Metadata.GetMetadata<IRequestSizeLimitMetadata>()!.MaxRequestBodySize);
        Assert.Equal((long)MediaUploadPolicy.MaxFileBytes,
            upload.Metadata.GetMetadata<RequestFormLimitsAttribute>()!.MultipartBodyLengthLimit);
    }

    [Fact]
    public async Task Upload_rejects_before_dispatch_and_preserves_valid_payload()
    {
        var endpoint = new MediaStorage();
        var dispatcher = new RecordingDispatcher();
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
            var result = await endpoint.Create(dispatcher, file);
            Assert.IsType<BadRequest<string>>(result.Result);
            Assert.Null(dispatcher.Upload);
        }

        var bytes = new byte[] { 1, 200, 255 };
        var accepted = await endpoint.Create(dispatcher, Part(bytes, bytes.Length, "تصویر.png", "image/png"));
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
        var context = new DefaultHttpContext();
        var id = Guid.NewGuid();
        var raw = await endpoint.Preview(id, MediaVariantType.Original, repository, context, default);
        Assert.Equal(415, Assert.IsAssignableFrom<IStatusCodeHttpResult>(raw).StatusCode);
        Assert.Equal(0, repository.Opens);

        repository.Set("evil\r\nname.html", "text/html");
        var downloaded = Assert.IsType<FileStreamHttpResult>(
            await endpoint.Download(id, MediaVariantType.Original, repository, context, default));
        Assert.Equal("file.bin", downloaded.FileDownloadName);
        Assert.Equal("application/octet-stream", downloaded.ContentType);
        Assert.Equal("nosniff", context.Response.Headers["X-Content-Type-Options"].ToString());
        Assert.Equal("no-store", context.Response.Headers["Cache-Control"].ToString());
        await downloaded.FileStream.DisposeAsync(); // execution owns this stream in the actual host

        repository.Set("malicious.svg", "image/svg+xml");
        var rejected = await endpoint.Preview(id, MediaVariantType.Thumbnail, repository, new DefaultHttpContext(), default);
        Assert.Equal(415, Assert.IsAssignableFrom<IStatusCodeHttpResult>(rejected).StatusCode);
        Assert.False(repository.Result!.Content.CanRead);

        repository.Set("thumb.webp", "image/webp");
        var previewContext = new DefaultHttpContext();
        var preview = Assert.IsType<FileStreamHttpResult>(
            await endpoint.Preview(id, MediaVariantType.Thumbnail, repository, previewContext, default));
        Assert.Equal("image/webp", preview.ContentType);
        Assert.Equal("no-store", previewContext.Response.Headers["Cache-Control"].ToString());
        await preview.FileStream.DisposeAsync();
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
        public MediaDownloadResult? Result { get; private set; }

        public void Set(string name, string contentType) => Result = new MediaDownloadResult
        {
            FileName = name, ContentType = contentType, ContentLength = 1,
            Content = new MemoryStream(new byte[] { 1 })
        };

        public Task<MediaDownloadResult?> OpenDownloadStreamAsync(Guid mediaId, MediaVariantType variantType,
            CancellationToken cancellationToken = default)
        {
            Opens++;
            return Task.FromResult(Result);
        }

        public Task AddAsync(Media media, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<Media?> GetByIdAsync(Guid id, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<bool> IsOwnedByAsync(Guid id, MediaOwnerScope owner, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<MediaBinary?> GetBinaryAsync(Guid mediaId, MediaVariantType variantType, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task AddBinaryAsync(MediaBinary binary, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task DeleteVariantsAsync(Guid mediaId, params MediaVariantType[] variants) => throw new NotSupportedException();
        public Task SaveChangesAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }
}
