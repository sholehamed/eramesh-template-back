using Modules.System.FileStorage.Application.Abstraction.Interfaces;
using Modules.System.FileStorage.Domain.Common;
using Modules.System.FileStorage.Domain.Entities;

namespace Modules.System.FileStorage.Infrastructure.Jobs
{
    public class MediaProcessingJob : IMediaProcessingJob
    {
        private readonly IMediaRepository _mediaRepository;
        private readonly IImageProcessor _imageProcessor;
        private readonly IVideoProcessor _videoProcessor;
        private readonly ITempFileWorkspace _tempFileWorkspace;
        private readonly GeneralImagePublicationQueue? _publication;

        public MediaProcessingJob(
            IMediaRepository mediaRepository,
            IImageProcessor imageProcessor,
            IVideoProcessor videoProcessor,
            ITempFileWorkspace tempFileWorkspace, GeneralImagePublicationQueue? publication = null)
        {
            _mediaRepository = mediaRepository;
            _imageProcessor = imageProcessor;
            _videoProcessor = videoProcessor;
            _tempFileWorkspace = tempFileWorkspace;
            _publication = publication;
        }

        public async Task ProcessAsync(Guid mediaId, CancellationToken cancellationToken = default)
        {
            var media = await _mediaRepository.GetByIdAsync(mediaId, cancellationToken);
            // Dedicated avatars are complete at insertion; a stale/generic
            // job must not alter their variants or bypass the storage ceiling.
            if (media == null || media.Purpose != MediaPurpose.General)
                return;

            var originalBinary = await _mediaRepository.GetBinaryAsync(mediaId, MediaVariantType.Original, cancellationToken);
            if (originalBinary == null)
            {
                media.MarkFailed("Original binary not found.");
                await _mediaRepository.SaveChangesAsync(cancellationToken);
                return;
            }

            string? workspace = null;

            try
            {
                media.MarkProcessing();
                await _mediaRepository.SaveChangesAsync(cancellationToken);

                if (media.MediaType == MediaType.Image)
                {
                    var imageResult = await _imageProcessor.ProcessAsync(originalBinary.Data, cancellationToken);

                    await _mediaRepository.DeleteVariantsAsync(mediaId, MediaVariantType.Optimized, MediaVariantType.Thumbnail);

                    await _mediaRepository.AddBinaryAsync(MediaBinary.Create(
                        Guid.NewGuid(),
                        mediaId,
                        MediaVariantType.Optimized,
                        imageResult.OptimizedFileName,
                        imageResult.OptimizedContentType,
                        imageResult.OptimizedExtension,
                        imageResult.OptimizedBytes), cancellationToken);

                    await _mediaRepository.AddBinaryAsync(MediaBinary.Create(
                        Guid.NewGuid(),
                        mediaId,
                        MediaVariantType.Thumbnail,
                        imageResult.ThumbnailFileName,
                        imageResult.ThumbnailContentType,
                        imageResult.ThumbnailExtension,
                        imageResult.ThumbnailBytes), cancellationToken);

                    media.MarkReady(imageResult.Width, imageResult.Height, null);
                }
                else if (media.MediaType == MediaType.Video)
                {
                    // Only video processing needs disk, and each attempt owns its own workspace.
                    workspace = _tempFileWorkspace.CreateWorkspace(mediaId);
                    var originalExt = Path.GetExtension(originalBinary.FileName);
                    var originalPath = _tempFileWorkspace.GetFilePath(workspace, $"original{originalExt}");

                    await _tempFileWorkspace.WriteAsync(originalPath, originalBinary.Data, cancellationToken);

                    var videoResult = await _videoProcessor.ProcessAsync(originalPath, workspace, cancellationToken);

                    await _mediaRepository.DeleteVariantsAsync(mediaId, MediaVariantType.Optimized, MediaVariantType.Thumbnail);

                    await _mediaRepository.AddBinaryAsync(MediaBinary.Create(
                        Guid.NewGuid(),
                        mediaId,
                        MediaVariantType.Optimized,
                        videoResult.OptimizedFileName,
                        videoResult.OptimizedContentType,
                        videoResult.OptimizedExtension,
                        videoResult.OptimizedBytes), cancellationToken);

                    await _mediaRepository.AddBinaryAsync(MediaBinary.Create(
                        Guid.NewGuid(),
                        mediaId,
                        MediaVariantType.Thumbnail,
                        videoResult.ThumbnailFileName,
                        videoResult.ThumbnailContentType,
                        videoResult.ThumbnailExtension,
                        videoResult.ThumbnailBytes), cancellationToken);

                    media.MarkReady(videoResult.Width, videoResult.Height, videoResult.DurationSeconds);
                }
                else
                {
                    media.MarkReady(null, null, null);
                }

                await _mediaRepository.SaveChangesAsync(cancellationToken);
            }
            catch (Exception ex)
            {
                media.MarkFailed(ex.Message);
                await _mediaRepository.SaveChangesAsync(cancellationToken);
                throw;
            }
            finally
            {
                if (workspace is not null)
                    _tempFileWorkspace.Cleanup(workspace);
            }

            // Queue only after the Ready state and variants are committed. A
            // queue failure cannot turn a successful upload into a failed one.
            if (media.MediaType == MediaType.Image)
                _publication?.TryQueue(mediaId);
        }
    }
}